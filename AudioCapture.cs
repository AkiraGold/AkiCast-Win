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

    public static float[] ToFloats(ReadOnlySpan<byte> data, WaveFormat fmt)
    {
        if (IsFloatFormat(fmt))
        {
            return MemoryMarshal.Cast<byte, float>(data).ToArray();
        }
        int bits = fmt.Channels > 0 ? fmt.BlockAlign * 8 / fmt.Channels : 0;
        if (bits == 32)
        {
            int n = data.Length / 4;
            var floats = new float[n];
            var ints = MemoryMarshal.Cast<byte, int>(data.Slice(0, n * 4));
            for (int i = 0; i < n; i++) floats[i] = ints[i] / 2147483648f;
            return floats;
        }
        {
            int n = data.Length / 2;
            var floats = new float[n];
            var shorts = MemoryMarshal.Cast<byte, short>(data.Slice(0, n * 2));
            for (int i = 0; i < n; i++) floats[i] = shorts[i] / 32768f;
            return floats;
        }
    }

    public static bool IsSupported(WaveFormat fmt)
    {
        if (IsFloatFormat(fmt)) return true;
        int bits = fmt.Channels > 0 ? fmt.BlockAlign * 8 / fmt.Channels : 0;
        return bits == 16 || bits == 32;
    }

    public static float[] ToStereo(float[] interleaved, int channels)
    {
        if (channels == 2) return interleaved;
        if (channels <= 0) return Array.Empty<float>();
        int frames = interleaved.Length / channels;
        var stereo = new float[frames * 2];
        if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
            {
                stereo[2 * i] = interleaved[i];
                stereo[2 * i + 1] = interleaved[i];
            }
        }
        else
        {
            for (int i = 0; i < frames; i++)
            {
                stereo[2 * i] = interleaved[i * channels];
                stereo[2 * i + 1] = interleaved[i * channels + 1];
            }
        }
        return stereo;
    }
}

internal sealed class ResamplePump
{
    private readonly QueueSampleProvider _queue;
    private readonly WdlResamplingSampleProvider _resampler;
    private readonly int _channels;
    private readonly Action<float[]> _onFloats;

    public ResamplePump(WaveFormat sourceFormat, Action<float[]> onFloats)
    {
        _queue = new QueueSampleProvider(sourceFormat);
        _resampler = new WdlResamplingSampleProvider(_queue, 44100);
        _channels = sourceFormat.Channels;
        _onFloats = onFloats;
    }

    public void Push(float[] sourceSamples)
    {
        _queue.Enqueue(sourceSamples);
        var buf = new float[8192];
        int read;
        while ((read = _resampler.Read(buf, 0, buf.Length)) > 0)
        {
            var slice = buf.AsSpan(0, read).ToArray();
            _onFloats(PcmConvert.ToStereo(slice, _channels));
            if (read < buf.Length) break;
        }
    }
}

internal sealed class WasapiDeviceCapture : ISourceWorker
{
    private readonly IWaveIn _capture;
    private readonly Action<float[]> _onFloats;
    private readonly Action<string> _onError;
    private ResamplePump? _pump;
    private bool _stopped;

    public WasapiDeviceCapture(IWaveIn capture, Action<float[]> onFloats, Action<string> onError)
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
        _pump.Push(PcmConvert.ToFloats(e.Buffer.AsSpan(0, e.BytesRecorded), _capture.WaveFormat));
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null) _onError(e.Exception.Message);
    }
}

internal sealed class ProcessLoopbackCapture : ISourceWorker
{
    private readonly uint _pid;
    private readonly Action<float[]> _onFloats;
    private readonly Action<string> _onError;
    private Thread? _thread;
    private volatile bool _stop;
    private AudioClient? _client;

    public ProcessLoopbackCapture(uint pid, Action<float[]> onFloats, Action<string> onError)
    {
        _pid = pid;
        _onFloats = onFloats;
        _onError = onError;
    }

    public void Start()
    {
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "AkiCastAppCapture" };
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

            _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 50000, 0, mixFmt, Guid.Empty);
            var pump = new ResamplePump(mixFmt, _onFloats);
            var captureClient = _client.AudioCaptureClient;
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
                        int channels = mixFmt.Channels;
                        int bytesPerFrame = mixFmt.BlockAlign;
                        var raw = new byte[frames * bytesPerFrame];
                        Marshal.Copy(dataPtr, raw, 0, raw.Length);
                        pump.Push(PcmConvert.ToFloats(raw, mixFmt));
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

internal sealed class QueueSampleProvider : ISampleProvider
{
    private readonly Queue<float> _queue = new();
    private readonly object _lock = new();

    public WaveFormat WaveFormat { get; }

    public QueueSampleProvider(WaveFormat waveFormat)
    {
        WaveFormat = waveFormat;
    }

    public void Enqueue(float[] samples)
    {
        lock (_lock)
        {
            foreach (var s in samples) _queue.Enqueue(s);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int n = 0;
        lock (_lock)
        {
            while (n < count && _queue.Count > 0)
            {
                buffer[offset + n++] = _queue.Dequeue();
            }
        }
        return n;
    }
}
