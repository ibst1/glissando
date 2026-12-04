using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Glissando.Transport;

/// <summary>
/// A second, fast path beside BLE for the bulk of window mirroring: UDP over whatever IP network both PCs
/// happen to share (the home Wi-Fi). BLE stays the control plane -- handshake, input, and the pixels when
/// this path is not there -- so nothing depends on it.
///
/// Neither PC may open a firewall port (no administrator), and Windows Firewall drops unsolicited inbound
/// datagrams. But it lets in UDP that answers a flow this PC opened itself, so if BOTH sides start sending
/// to the other's address:port, each firewall sees only replies and both directions open -- the hole
/// punching VoIP and games use, verified between these two PCs on 2026-09-12 (tools\udp-punch-test.ps1).
/// The addresses and port travel in Hello over BLE, so there is nothing to configure. Everything sent here
/// is sealed with the session key like a BLE packet, in a nonce space of its own.
///
/// Up means: a datagram from the peer decrypted within the last few seconds. Probes go once a second to
/// every candidate until one answers; the endpoint that answers is the peer from then on. At work the two
/// networks may not route to each other at all; then this never comes up and BLE carries the pixels as before.
///
/// A network cable straight between the two PCs (a free dock port to the other dock, the office networks on
/// Wi-Fi) is the best path there is: a network of their own, gigabit, that no office network ever sees. Such a
/// "direct" peer is one on an Ethernet card without a default gateway, or on a link-local 169.254 address
/// (what Windows gives a cable with no DHCP server on it). When the peer answers on a direct address the path
/// moves there and stays there while it answers; probes keep knocking on direct candidates while the path runs
/// over anything else, so plugging the cable in moves the path within a second or two. The session then sends
/// everything but the control plane over it, ahead of Bluetooth (see Session.Enqueue).
///
/// At work the shared network is the employer's (Region, university), and their monitoring should not see two
/// PCs trading encrypted UDP. So a network Windows reports as domain-authenticated is not used at all unless the
/// user allows it (Settings, <see cref="AllowDomainNetworks"/>): this PC neither offers its addresses there nor
/// knocks on the other PC's. Home networks and a cable are used as before.
/// </summary>
internal sealed class UdpPixelLink : IDisposable
{
    private const int SilenceDownMs = 3500;

    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private IPEndPoint[] _candidates = [];
    private IPEndPoint? _peer;
    private long _lastRx, _lastDirectRx;
    private long _sentBytes, _recvBytes;

    /// <summary>Raised on the receive thread with a datagram and where it came from.</summary>
    public event Action<byte[], IPEndPoint>? Received;
    /// <summary>Raised when the path comes up or goes down.</summary>
    public event Action<bool>? UpChanged;

    public bool Up { get; private set; }
    /// <summary>True while the path runs over a cable straight between the two PCs.</summary>
    public bool Direct { get; private set; }
    /// <summary>Raised when the path moves onto or off a direct cable.</summary>
    public event Action<bool>? DirectChanged;
    /// <summary>Raised when this PC's network addresses change (a cable plugged in or pulled): the peer needs
    /// to hear the new candidates.</summary>
    public event Action? AddressesChanged;
    public int LocalPort { get; }
    public IPEndPoint? Peer { get { lock (_gate) return _peer; } }
    public long SentBytes => Interlocked.Read(ref _sentBytes);
    public long ReceivedBytes => Interlocked.Read(ref _recvBytes);

    public UdpPixelLink()
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        // Windows reports an ICMP port-unreachable for an earlier send as a ConnectionReset on the next
        // receive; while probing candidates that will happen constantly. Turn it off (SIO_UDP_CONNRESET).
        try { _udp.Client.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null); } catch { }
        // A whole-window change over a cable is hundreds of datagrams in one burst; Windows' default receive
        // buffer (64 kB) overflows long before the receive loop drains it, and every datagram past that is lost.
        try { _udp.Client.ReceiveBufferSize = 8 << 20; _udp.Client.SendBufferSize = 4 << 20; } catch { }
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        RefreshDirectSubnets();
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        Task.Run(ReceiveLoop);
    }

    private void OnAddressChanged(object? sender, EventArgs e)
    {
        RefreshDirectSubnets();
        AddressesChanged?.Invoke();
    }

    /// <summary>Use the shared network also when it is a domain (work) network. Off by default.</summary>
    public static volatile bool AllowDomainNetworks;

    // Ids of network cards on a domain-authenticated (work) network, and whether any card is on a network this
    // PC may use for the path (not a cable, not a work network). Refreshed with the direct subnets.
    private static volatile HashSet<string> _domainNics = [];
    private static volatile bool _networkAllowed;

    /// <summary>Whether this PC may use a shared network (not a cable) for the path right now.</summary>
    public static bool NetworkAllowed => _networkAllowed;

    private static HashSet<string> DomainNics()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles())
            {
                try
                {
                    if (p.GetDomainConnectivityLevel() == Windows.Networking.Connectivity.DomainConnectivityLevel.Authenticated
                        && p.NetworkAdapter is { } a)
                        set.Add(a.NetworkAdapterId.ToString("B"));
                }
                catch { }
            }
        }
        catch (Exception ex) { Log.Warn("udp: reading network profiles: " + ex.Message); }
        return set;
    }

    private static bool OnDomain(NetworkInterface nic) => AllowDomainNetworks ? false : _domainNics.Contains(nic.Id);

    // The subnets of this PC's direct cables, as (network, mask); refreshed when the addresses change, since
    // Confirm runs for every datagram and must not list the network cards each time.
    private static volatile (uint net, uint mask)[] _directSubnets = [];

    private static bool IsLinkLocal(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }

    private static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static bool IsVirtual(NetworkInterface nic)
    {
        string d = nic.Description + " " + nic.Name;
        return d.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) || d.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || d.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || d.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
            || d.Contains("VPN", StringComparison.OrdinalIgnoreCase) || d.Contains("TAP-", StringComparison.OrdinalIgnoreCase)
            || d.Contains("VMware", StringComparison.OrdinalIgnoreCase) || d.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || d.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) || d.Contains("Npcap", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWired(NetworkInterface nic) => nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
        or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx
        or NetworkInterfaceType.GigabitEthernet;

    /// <summary>A network card that is a cable straight to another PC: wired and without a default gateway (an
    /// office or home network always has one). Virtual cards report themselves as Ethernet too and have no
    /// gateway either -- WSL's Hyper-V switch (vEthernet, 172.x on RS), Bluetooth networking, VPN taps -- and are
    /// not a cable to anywhere, so they are left out by name.</summary>
    private static bool IsDirectNic(NetworkInterface nic)
    {
        if (!IsWired(nic)) return false;
        if (IsVirtual(nic)) return false;
        try
        {
            return !nic.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                && !g.Address.Equals(IPAddress.Any));
        }
        catch { return false; }
    }

    /// <summary>Re-read the cables, the work networks and whether a usable shared network is up; true when any
    /// of it changed (the other PC then needs a fresh Hello).</summary>
    private static bool RefreshDirectSubnets()
    {
        var list = new List<(uint, uint)>();
        _domainNics = AllowDomainNetworks ? [] : DomainNics();
        bool allowed = false;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                bool direct = IsDirectNic(nic);
                if (!direct && !IsVirtual(nic) && !OnDomain(nic)
                    && nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IsLinkLocal(u.Address)))
                    allowed = true;
                if (!direct) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    uint mask = ToUInt(ua.IPv4Mask);
                    if (mask == 0) continue;
                    list.Add((ToUInt(ua.Address) & mask, mask));
                }
            }
        }
        catch (Exception ex) { Log.Warn("udp: listing direct cables: " + ex.Message); }
        var subnets = list.ToArray();
        bool changed = allowed != _networkAllowed || !subnets.SequenceEqual(_directSubnets);
        if (allowed != _networkAllowed)
            Log.Info(allowed ? "udp: a home network is up; the network path may be used" : "udp: only work (domain) networks here; the network path is not used, only a cable");
        _directSubnets = subnets;
        _networkAllowed = allowed;
        return changed;
    }

    /// <summary>Whether the peer at this address is reached over a cable straight between the PCs.</summary>
    public static bool IsDirect(IPAddress a)
    {
        if (a.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IsLinkLocal(a)) return true;
        uint v = ToUInt(a);
        foreach (var (net, mask) in _directSubnets) if ((v & mask) == net) return true;
        return false;
    }

    /// <summary>This PC's IPv4 addresses the peer could try: up interfaces, unicast, not loopback. A direct
    /// cable's addresses come first, link-local 169.254 ones included (a cable with no DHCP server gets one of
    /// those); elsewhere a 169.254 address only means DHCP failed, and is left out.</summary>
    public static IPAddress[] LocalAddresses()
    {
        var direct = new List<IPAddress>();
        var other = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                bool cable = IsDirectNic(nic);
                if (!cable && (IsVirtual(nic) || OnDomain(nic))) continue;   // a work network is not offered
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    var a = ua.Address;
                    if (a.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = a.GetAddressBytes();
                    if (b[0] == 127) continue;
                    if (cable) direct.Add(a);
                    else if (!IsLinkLocal(a)) other.Add(a);
                }
            }
        }
        catch (Exception ex) { Log.Warn("udp: listing addresses: " + ex.Message); }
        return direct.Concat(other).Take(8).ToArray();
    }

    /// <summary>The peer's Hello told us where it listens.</summary>
    public void SetCandidates(IPAddress[] addresses, int port)
    {
        if (port <= 0 || addresses.Length == 0) return;
        // Direct cables first: they are probed first and win when both answer.
        var c = addresses.Select(a => new IPEndPoint(a, port)).OrderBy(e => IsDirect(e.Address) ? 0 : 1).ToArray();
        lock (_gate)
        {
            if (_candidates.Length == c.Length && _candidates.Zip(c).All(p => p.First.Equals(p.Second))) return;
            _candidates = c;
            if (_peer != null && !c.Any(e => e.Equals(_peer))) { _peer = null; SetUp(false); SetDirect(false); }
        }
        Log.Info($"udp: peer candidates {string.Join(", ", c.Select(e => IsDirect(e.Address) ? e + " (cable)" : e.ToString()))} (we listen on {LocalPort})");
    }

    /// <summary>A datagram from this endpoint decrypted with the session key: it is the peer, and the path is up.
    /// A direct cable wins over any other path and keeps the peer while it answers; another endpoint takes over
    /// only once the cable has gone quiet.</summary>
    public void Confirm(IPEndPoint from)
    {
        long now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastRx, now);
        bool fromDirect = IsDirect(from.Address);
        if (!fromDirect && !_networkAllowed) return;   // a work network: not used, even if the other PC knocks
        bool announce = false;
        lock (_gate)
        {
            bool directAlive = Direct && now - _lastDirectRx < Stopwatch.Frequency * SilenceDownMs / 1000;
            if (fromDirect) _lastDirectRx = now;
            if (_peer == null || (!_peer.Equals(from) && (fromDirect || !directAlive)))
            {
                announce = _peer != null;
                _peer = from;
                SetDirect(fromDirect);
            }
            if (!Up) { SetUp(true); announce = false; Log.Info($"udp: path up via {from}{(fromDirect ? " (cable)" : "")}"); }
        }
        if (announce) Log.Info($"udp: peer now answers from {from}{(fromDirect ? " (cable)" : "")}");
    }

    /// <summary>Send to the confirmed peer; false when the path is down.</summary>
    public bool Send(byte[] packet)
    {
        IPEndPoint? p; lock (_gate) p = Up ? _peer : null;
        if (p == null) return false;
        try { _udp.Send(packet, packet.Length, p); Interlocked.Add(ref _sentBytes, packet.Length); return true; }
        catch (Exception ex) { Log.Warn("udp send: " + ex.Message); return false; }
    }

    /// <summary>Once a second: keep the hole open toward the peer, or knock on every candidate until one answers;
    /// and drop the path after a few seconds of silence.</summary>
    public void Tick(byte[] probe)
    {
        // Every ten seconds: a work network's domain check finishes some seconds after the address arrives, and
        // a cable plugged in or out does not always raise an address change.
        if (++_ticks % 10 == 0 && RefreshDirectSubnets()) AddressesChanged?.Invoke();
        IPEndPoint[] targets;
        lock (_gate)
        {
            if (Up && !Direct && !_networkAllowed)
            {
                SetUp(false);
                Log.Info("udp: path down (now on a work network)");
            }
            if (Up && Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastRx) > Stopwatch.Frequency * SilenceDownMs / 1000)
            {
                SetUp(false);
                SetDirect(false);
                Log.Info("udp: path down (silence)");
            }
            // Up over something other than a cable: keep knocking on the cable candidates too, so a cable
            // plugged in now takes over.
            var usable = _networkAllowed ? _candidates : _candidates.Where(e => IsDirect(e.Address)).ToArray();
            targets = !Up || _peer == null ? usable
                : Direct ? [_peer]
                : [_peer, .. _candidates.Where(e => IsDirect(e.Address) && !e.Equals(_peer))];
        }
        foreach (var t in targets)
        {
            try { _udp.Send(probe, probe.Length, t); } catch { }
        }
    }

    private int _ticks;

    private void SetDirect(bool v)
    {
        if (Direct == v) return;
        Direct = v;
        ThreadPool.QueueUserWorkItem(_ => DirectChanged?.Invoke(v));
    }

    private void SetUp(bool v)
    {
        if (Up == v) return;
        Up = v;
        ThreadPool.QueueUserWorkItem(_ => UpChanged?.Invoke(v));
    }

    private async Task ReceiveLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var r = await _udp.ReceiveAsync(_cts.Token);
                Interlocked.Add(ref _recvBytes, r.Buffer.Length);
                Received?.Invoke(r.Buffer, r.RemoteEndPoint);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (Exception ex) { Log.Warn("udp receive: " + ex.Message); await Task.Delay(50); }
        }
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        _cts.Cancel();
        try { _udp.Dispose(); } catch { }
    }
}
