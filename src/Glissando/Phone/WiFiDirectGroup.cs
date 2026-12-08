using System.Security.Cryptography;
using System.Text;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

namespace Glissando.Phone;

/// <summary>
/// A Wi-Fi network of this PC's own for the phone's screen: Windows' Wi-Fi Direct group owner in "legacy" mode,
/// which an ordinary Wi-Fi client (the phone, through Android's network-request API) joins with a name and a
/// password, while this PC stays on its office or home Wi-Fi beside it. Nothing passes between the group and any
/// other network (Windows does not route a legacy group), so the office network never sees the picture. Needs no
/// administrator, only a Wi-Fi card and driver that do Wi-Fi Direct (most do: it is what Miracast uses).
///
/// The name and password are derived from the passphrase, so they stay the same from one time to the next and
/// Android remembers that the user once let Glissando join it. They go to the phone sealed, over Bluetooth.
/// </summary>
internal sealed class WiFiDirectGroup : IDisposable
{
    private WiFiDirectAdvertisementPublisher? _publisher;

    public string Ssid { get; }
    public string Password { get; }
    /// <summary>"starting", "on", or why it is not on.</summary>
    public string State { get; private set; } = "off";
    public event Action? StateChanged;

    public WiFiDirectGroup(string passphrase)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("Glissando Wi-Fi Direct\n" + passphrase + "\n" + Environment.MachineName));
        // Wi-Fi Direct names begin DIRECT-xy-; the rest is ours. 16 hex characters of password: 64 bits, WPA2.
        Ssid = "DIRECT-" + Convert.ToHexString(h, 0, 1) + "-Glissando-" + Convert.ToHexString(h, 1, 2);
        Password = Convert.ToHexString(h, 8, 8).ToLowerInvariant();
    }

    public void Start()
    {
        if (_publisher != null) return;
        try
        {
            var p = new WiFiDirectAdvertisementPublisher();
            p.Advertisement.IsAutonomousGroupOwnerEnabled = true;
            p.Advertisement.LegacySettings.IsEnabled = true;
            p.Advertisement.LegacySettings.Ssid = Ssid;
            p.Advertisement.LegacySettings.Passphrase = new PasswordCredential { Password = Password };
            p.StatusChanged += (s, e) =>
            {
                Log.Info($"wifi-direct: {e.Status}{(e.Error != WiFiDirectError.Success ? " (" + e.Error + ")" : "")}");
                SetState(e.Status switch
                {
                    WiFiDirectAdvertisementPublisherStatus.Started => "on",
                    WiFiDirectAdvertisementPublisherStatus.Created => "starting",
                    WiFiDirectAdvertisementPublisherStatus.Aborted => e.Error switch
                    {
                        WiFiDirectError.RadioNotAvailable => "Wi-Fi is off",
                        WiFiDirectError.ResourceInUse => "the Wi-Fi card is busy (another Wi-Fi Direct or hotspot?)",
                        _ => "this Wi-Fi card cannot do Wi-Fi Direct here",
                    },
                    _ => "off",
                });
            };
            _publisher = p;
            SetState("starting");
            p.Start();
            Log.Info($"wifi-direct: group {Ssid} starting");
        }
        catch (Exception ex)
        {
            Log.Warn("wifi-direct: " + ex.Message);
            _publisher = null;
            SetState("Wi-Fi Direct is not available on this PC");
        }
    }

    private void SetState(string s)
    {
        State = s;
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        var p = _publisher;
        _publisher = null;
        if (p == null) return;
        try { p.Stop(); } catch { }
        Log.Info("wifi-direct: group stopped");
    }
}
