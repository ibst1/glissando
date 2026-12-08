using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Glissando.Phone;

/// <summary>
/// H.264 to pictures with Windows' own decoder (Media Foundation's Microsoft H.264 Video Decoder MFT, in every
/// Windows 10/11; no codec to install). Fed Annex B access units (start codes, SPS/PPS in front of each key frame,
/// as the phone sends them), in low-latency mode so a frame comes out as soon as it went in. Output is NV12,
/// turned into a 32-bit bitmap here. One decoder per picture size: the phone re-encodes when the window resizes,
/// starting with a key frame at the new size, and the caller then makes a new decoder.
/// </summary>
internal sealed unsafe class H264Decoder : IDisposable
{
    private static readonly Guid ClsidMsH264Decoder = new("62CE7E72-4C71-4d20-B15D-452831A87D9D");
    private static readonly Guid IidIMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid MfLowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");   // MF_LOW_LATENCY
    private static readonly Result NotAccepting = new(unchecked((int)0xC00D36B5));             // MF_E_NOTACCEPTING
    private static int _started;

    private readonly IMFTransform _mft;
    private int _outW, _outH, _stride;
    private bool _providesSamples;
    private int _outSize;
    private long _time;

    public int Width { get; }
    public int Height { get; }

    public H264Decoder(int width, int height)
    {
        Width = width;
        Height = height;
        if (Interlocked.Exchange(ref _started, 1) == 0) MediaFactory.MFStartup(true).CheckError();
        var clsid = ClsidMsH264Decoder;
        var iid = IidIMFTransform;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out var ptr);
        Marshal.ThrowExceptionForHR(hr);
        _mft = new IMFTransform(ptr);
        try { using var a = _mft.Attributes; a.Set(MfLowLatency, 1u); }
        catch (Exception ex) { Log.Warn("h264: low-latency mode refused: " + ex.Message); }

        using (var t = MediaFactory.MFCreateMediaType())
        {
            t.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            t.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            t.Set(MediaTypeAttributeKeys.FrameSize, MediaFactory.PackSize((uint)width, (uint)height));
            t.Set(MediaTypeAttributeKeys.FrameRate, MediaFactory.PackSize(60, 1));
            t.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);   // MFVideoInterlace_Progressive
            _mft.SetInputType(0, t, 0);
        }
        ChooseOutput();
        _mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    /// <summary>NV12 out, whatever size the decoder says (it may round up to whole macroblocks).</summary>
    private void ChooseOutput()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType t;
            try { t = _mft.GetOutputAvailableType(0, i); }
            catch (SharpGenException) { throw new InvalidOperationException("the H.264 decoder offers no NV12 output"); }
            using (t)
            {
                if (t.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
                _mft.SetOutputType(0, t, 0);
                MediaFactory.UnpackSize(t.GetUInt64(MediaTypeAttributeKeys.FrameSize), out uint w, out uint h);
                _outW = (int)w;
                _outH = (int)h;
                _stride = t.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out uint s).Success ? Math.Abs((int)s) : _outW;
                break;
            }
        }
        var info = _mft.GetOutputStreamInfo(0);
        _providesSamples = (info.Flags & (int)(OutputStreamInfoFlags.OutputStreamProvidesSamples | OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
        _outSize = Math.Max(info.Size, _stride * _outH * 3 / 2);
    }

    /// <summary>Decode one access unit; <paramref name="onPicture"/> gets each finished picture (the bitmap is the
    /// callee's to keep). Throws when the stream is broken; the caller then asks the phone for a key frame.</summary>
    public void Decode(ReadOnlySpan<byte> annexB, Action<Bitmap> onPicture)
    {
        using var sample = MediaFactory.MFCreateSample();
        using (var buf = MediaFactory.MFCreateMemoryBuffer(annexB.Length))
        {
            buf.Lock(out var p, out _, out _);
            annexB.CopyTo(new Span<byte>((void*)p, annexB.Length));
            buf.Unlock();
            buf.CurrentLength = annexB.Length;
            sample.AddBuffer(buf);
        }
        sample.SampleTime = _time;
        sample.SampleDuration = 166_667;   // 1/60 s in 100 ns units; only for the decoder's bookkeeping
        _time += 166_667;
        try { _mft.ProcessInput(0, sample, 0); }
        catch (SharpGenException ex) when (ex.ResultCode == NotAccepting)
        {
            Drain(onPicture);
            _mft.ProcessInput(0, sample, 0);
        }
        Drain(onPicture);
    }

    private void Drain(Action<Bitmap> onPicture)
    {
        while (true)
        {
            IMFSample? mine = null;
            if (!_providesSamples)
            {
                mine = MediaFactory.MFCreateSample();
                using var b = MediaFactory.MFCreateMemoryBuffer(_outSize);
                mine.AddBuffer(b);
            }
            var db = new OutputDataBuffer { StreamID = 0, Sample = mine! };
            Result r;
            try { r = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref db, out _); }
            catch (SharpGenException ex) { r = ex.ResultCode; }
            var got = db.Sample;
            try
            {
                if (r == ResultCode.TransformNeedMoreInput) return;
                if (r == ResultCode.TransformStreamChange) { ChooseOutput(); continue; }
                r.CheckError();
                if (got != null) onPicture(ToBitmap(got));
            }
            finally
            {
                db.Events?.Dispose();
                if (got != null && !ReferenceEquals(got, mine)) got.Dispose();
                mine?.Dispose();
            }
        }
    }

    private Bitmap ToBitmap(IMFSample s)
    {
        using var buf = s.ConvertToContiguousBuffer();
        buf.Lock(out var p, out _, out int len);
        try
        {
            int w = Math.Min(Width, _outW), h = Math.Min(Height, _outH);
            if (len < _stride * _outH * 3 / 2) throw new InvalidOperationException($"short NV12 picture ({len} bytes)");
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try { Nv12ToBgra((byte*)p, _stride, _outH, (byte*)d.Scan0, d.Stride, w, h); }
            finally { bmp.UnlockBits(d); }
            return bmp;
        }
        finally { buf.Unlock(); }
    }

    /// <summary>NV12 (a Y plane, then interleaved U/V at half resolution) to BGRX, BT.709 limited range, which is
    /// what the phone is told to encode.</summary>
    internal static void Nv12ToBgra(byte* src, int srcStride, int srcRows, byte* dst, int dstStride, int w, int h)
    {
        byte* uvPlane = src + (long)srcStride * srcRows;
        Parallel.For(0, (h + 1) / 2, pair =>
        {
            byte* uv = uvPlane + (long)pair * srcStride;
            for (int dy = 0; dy < 2; dy++)
            {
                int y = pair * 2 + dy;
                if (y >= h) break;
                byte* yr = src + (long)y * srcStride;
                uint* o = (uint*)(dst + (long)y * dstStride);
                for (int x = 0; x < w; x++)
                {
                    int c = 298 * (yr[x] - 16);
                    int u = uv[x & ~1] - 128, v = uv[x | 1] - 128;
                    int r = (c + 459 * v + 128) >> 8;
                    int g = (c - 55 * u - 136 * v + 128) >> 8;
                    int b = (c + 541 * u + 128) >> 8;
                    o[x] = 0xFF000000u | ((uint)Clamp(r) << 16) | ((uint)Clamp(g) << 8) | (uint)Clamp(b);
                }
            }
        });
    }

    /// <summary>The same, array to array (for the tests).</summary>
    internal static uint[] Nv12ToBgra(byte[] nv12, int stride, int rows, int w, int h)
    {
        var o = new uint[w * h];
        fixed (byte* s = nv12)
        fixed (uint* d = o)
            Nv12ToBgra(s, stride, rows, (byte*)d, w * 4, w, h);
        return o;
    }

    private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    public void Dispose()
    {
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        _mft.Dispose();
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr ptr);
}
