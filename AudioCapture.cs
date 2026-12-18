using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.Wasapi.CoreAudioApi.Interfaces;

namespace AkiCastWin;

internal interface ISourceWorker
{
    void Start();
    void Stop();
}

internal static class PcmConvert
{
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00AA00389B71");

    private static bool IsFloatFormat(WaveFormat fmt)
    {
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        return fmt is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat;
    }

    public static ReadOnlySpan<float> ToFloats(ReadOnlySpan<byte> data, WaveFormat fmt, ref float[] scratch)
    {
        if (IsFloatFormat(fmt)) return MemoryMarshal.Cast<byte, float>(data);
        int bits = fmt.Channels > 0 ? fmt.BlockAlign * 8 / fmt.Channels : 0;
        if (bits == 32)
        {
            int n = data.Length / 4;
            if (scratch.Length < n) scratch = new float[n + 4096];
            var ints = MemoryMarshal.Cast<byte, int>(data.Slice(0, n * 4));
            for (int i = 0; i < n; i++) scratch[i] = ints[i] / 2147483648f;
            return scratch.AsSpan(0, n);
        }
        {
            int n = data.Length / 2;
            if (scratch.Length < n) scratch = new float[n + 4096];
            var shorts = MemoryMarshal.Cast<byte, short>(data.Slice(0, n * 2));
            for (int i = 0; i < n; i++) scratch[i] = shorts[i] / 32768f;
            return scratch.AsSpan(0, n);
        }
    }

    public static bool IsSupported(WaveFormat fmt)
    {
        if (IsFloatFormat(fmt)) return true;
        int bits = fmt.Channels > 0 ? fmt.BlockAlign * 8 / fmt.Channels : 0;
        return bits == 16 || bits == 32;
    }

    public static ReadOnlySpan<float> ToStereo(ReadOnlySpan<float> src, int channels, ref float[] scratch)
    {
        if (channels == 2) return src;
        if (channels <= 0) return ReadOnlySpan<float>.Empty;
        int frames = src.Length / channels;
        if (scratch.Length < frames * 2) scratch = new float[frames * 2 + 4096];
        if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
            {
                scratch[2 * i] = src[i];
                scratch[2 * i + 1] = src[i];
            }
        }
        else
        {
            for (int i = 0; i < frames; i++)
            {
                scratch[2 * i] = src[i * channels];
                scratch[2 * i + 1] = src[i * channels + 1];
            }
        }
        return scratch.AsSpan(0, frames * 2);
    }
}

internal sealed class ResamplePump
{
    private readonly RingSampleProvider? _queue;
    private readonly WdlResamplingSampleProvider? _resampler;
    private readonly int _channels;
    private readonly SamplesSink _sink;
    private readonly float[] _buf = new float[8192];
    private float[] _stereo = new float[8192];

    public ResamplePump(WaveFormat sourceFormat, SamplesSink sink)
    {
        _channels = sourceFormat.Channels;
        _sink = sink;
        if (sourceFormat.SampleRate != 44100)
        {
            _queue = new RingSampleProvider(sourceFormat);
            _resampler = new WdlResamplingSampleProvider(_queue, 44100);
        }
    }

    public void Push(ReadOnlySpan<float> source)
    {
        if (_resampler is null || _queue is null)
        {
            Emit(source);
            return;
        }
        _queue.Enqueue(source);
        int read;
        while ((read = _resampler.Read(_buf, 0, _buf.Length)) > 0)
        {
            Emit(_buf.AsSpan(0, read));
            if (read < _buf.Length) break;
        }
    }

    private void Emit(ReadOnlySpan<float> interleaved)
    {
        var stereo = PcmConvert.ToStereo(interleaved, _channels, ref _stereo);
        if (stereo.Length > 0) _sink(stereo);
    }
}

/* Event-driven system loopback. NAudio's WasapiLoopbackCapture polls at half its 100 ms buffer, so audio
   arrives in ~60 ms lumps that drain the library's sender queue; events deliver every ~10 ms. */
internal sealed class EventLoopbackCapture : WasapiCapture
{
    public EventLoopbackCapture() : base(WasapiLoopbackCapture.GetDefaultLoopbackCaptureDevice(), true) { }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

internal sealed class WasapiDeviceCapture : ISourceWorker
{
    private readonly IWaveIn _capture;
    private readonly SamplesSink _onFloats;
    private readonly Action<string> _onError;
    private ResamplePump? _pump;
    private float[] _scratch = new float[8192];
    private bool _stopped;
    private IDisposable? _boost;

    public WasapiDeviceCapture(IWaveIn capture, SamplesSink onFloats, Action<string> onError)
    {
        _capture = capture;
        _onFloats = onFloats;
        _onError = onError;
    }

    public void Start()
    {
        var fmt = _capture.WaveFormat;
        if (!PcmConvert.IsSupported(fmt))
        {
            _capture.Dispose();
            throw new NotSupportedException($"Unsupported capture format {fmt}");
        }
        _pump = new ResamplePump(fmt, _onFloats);
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        try { _capture.StopRecording(); } catch { }
        _capture.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_pump is null) return;
        _boost ??= Perf.BoostAudioThread();
        _pump.Push(PcmConvert.ToFloats(e.Buffer.AsSpan(0, e.BytesRecorded), _capture.WaveFormat, ref _scratch));
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        _boost?.Dispose();
        _boost = null;
        if (e.Exception is not null) _onError(e.Exception.Message);
    }
}

internal sealed class ProcessLoopbackCapture : ISourceWorker
{
    private readonly uint _pid;
    private readonly SamplesSink _onFloats;
    private readonly Action<string> _onError;
    private Thread? _thread;
    private volatile bool _stop;
    private AudioClient? _client;

    public ProcessLoopbackCapture(uint pid, SamplesSink onFloats, Action<string> onError)
    {
        _pid = pid;
        _onFloats = onFloats;
        _onError = onError;
    }

    public void Start()
    {
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "AkiCastAppCapture", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(3000);
        _thread = null;
    }

    private void Run()
    {
        IntPtr blobPtr = IntPtr.Zero;
        using var boost = Perf.BoostAudioThread();
        try
        {
            var handler = new ActivationHandler();
            var ap = new ActivationParams
            {
                ActivationType = 1,
                TargetProcessId = _pid,
                ProcessLoopbackMode = 0
            };
            int apSize = Marshal.SizeOf<ActivationParams>();
            blobPtr = Marshal.AllocHGlobal(apSize);
            Marshal.StructureToPtr(ap, blobPtr, false);
            var pv = new PropVariant
            {
                vt = 65,
                blob = new PropVariantBlob { cbSize = (uint)apSize, pBlobData = blobPtr }
            };
            var iid = typeof(IAudioClient).GUID;
            int hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, ref pv, handler, out var op);
            if (hr != 0) throw new InvalidOperationException($"ActivateAudioInterfaceAsync hr=0x{hr:X8}");
            if (!handler.Done.Wait(5000)) throw new TimeoutException("process loopback activation timed out");
            handler.Operation!.GetActivateResult(out int hrAct, out object? ifaceObj);
            if (hrAct != 0 || ifaceObj is null) throw new InvalidOperationException($"GetActivateResult hr=0x{hrAct:X8}");
            var iface = (IAudioClient)ifaceObj;
            _client = new AudioClient(iface);

            WaveFormat mixFmt;
            using (var enumerator = new MMDeviceEnumerator())
            using (var render = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console))
            {
                mixFmt = render.AudioClient.MixFormat;
            }
            if (!PcmConvert.IsSupported(mixFmt))
                throw new NotSupportedException($"Unsupported mix format {mixFmt}");

            _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 1000000, 0, mixFmt, Guid.Empty);
            var pump = new ResamplePump(mixFmt, _onFloats);
            var captureClient = _client.AudioCaptureClient;
            var raw = new byte[mixFmt.AverageBytesPerSecond / 20];
            float[] scratch = new float[raw.Length / 2];
            _client.Start();

            while (!_stop)
            {
                Thread.Sleep(1);
                int packetFrames;
                try { packetFrames = captureClient.GetNextPacketSize(); }
                catch { break; }
                while (packetFrames > 0 && !_stop)
                {
                    var dataPtr = captureClient.GetBuffer(out int frames, out var flags);
                    if (frames > 0 && (flags & AudioClientBufferFlags.Silent) == 0)
                    {
                        int bytesPerFrame = mixFmt.BlockAlign;
                        int bytes = frames * bytesPerFrame;
                        if (raw.Length < bytes) raw = new byte[bytes];
                        Marshal.Copy(dataPtr, raw, 0, bytes);
                        pump.Push(PcmConvert.ToFloats(raw.AsSpan(0, bytes), mixFmt, ref scratch));
                    }
                    captureClient.ReleaseBuffer(frames);
                    packetFrames = captureClient.GetNextPacketSize();
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stop) _onError(ex.Message);
        }
        finally
        {
            try { _client?.Stop(); } catch { }
            _client?.Dispose();
            _client = null;
            if (blobPtr != IntPtr.Zero) Marshal.FreeHGlobal(blobPtr);
        }
    }

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(
        string deviceId, ref Guid iid, ref PropVariant activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public uint cbSize;
        public IntPtr pBlobData;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public PropVariantBlob blob;
    }

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C056-75B7F1DC4706")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject
    {
    }

    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);
        public IActivateAudioInterfaceAsyncOperation? Operation;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            Operation = activateOperation;
            Done.Set();
        }
    }
}

internal sealed class RingSampleProvider : ISampleProvider
{
    private readonly FloatRing _ring;

    public WaveFormat WaveFormat { get; }

    public RingSampleProvider(WaveFormat waveFormat)
    {
        WaveFormat = waveFormat;
        _ring = new FloatRing(waveFormat.SampleRate * waveFormat.Channels, waveFormat.Channels);
    }

    public void Enqueue(ReadOnlySpan<float> samples) => _ring.Write(samples);

    public int Read(float[] buffer, int offset, int count) => _ring.Read(buffer.AsSpan(offset, count));
}
