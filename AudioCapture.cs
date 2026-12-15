using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AkiCastWin;

internal sealed class SystemAudioCapture
{
    private readonly Action<short[]> _onPcm;
    private readonly Action<string> _onError;
    private WasapiLoopbackCapture? _capture;
    private QueueSampleProvider? _queue;
    private WdlResamplingSampleProvider? _resampler;
    private long _events;
    private long _totalBytes;
    private long _totalOutSamples;
    private float _peak;

    public SystemAudioCapture(Action<short[]> onPcm, Action<string> onError)
    {
        _onPcm = onPcm;
        _onError = onError;
    }

    public void Start()
    {
        var capture = new WasapiLoopbackCapture();
        var fmt = capture.WaveFormat;
        int bitsPerSample = fmt.Channels > 0 ? fmt.BlockAlign * 8 / fmt.Channels : 0;
        bool supported = fmt.Encoding == WaveFormatEncoding.IeeeFloat
            || (fmt.Encoding == WaveFormatEncoding.Pcm && (bitsPerSample == 16 || bitsPerSample == 32));
        if (!supported)
        {
            capture.Dispose();
            throw new NotSupportedException($"Unsupported capture format {fmt}");
        }
        _queue = new QueueSampleProvider(fmt);
        _resampler = new WdlResamplingSampleProvider(_queue, 44100);
        _capture = capture;
        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += OnRecordingStopped;
        capture.StartRecording();
        AppLog.Write($"capture started format={fmt}");
    }

    public void Stop()
    {
        var capture = _capture;
        _capture = null;
        _queue = null;
        _resampler = null;
        if (capture is null) return;
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try { capture.StopRecording(); } catch { }
        capture.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_queue is null || _resampler is null || _capture is null) return;
        var fmt = _capture.WaveFormat;
        int bits = fmt.Channels > 0 ? fmt.BlockAlign * 8 / fmt.Channels : 0;
        float[] samples;
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            samples = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded)).ToArray();
        }
        else if (bits == 32)
        {
            int n = e.BytesRecorded / 4;
            samples = new float[n];
            var ints = MemoryMarshal.Cast<byte, int>(e.Buffer.AsSpan(0, n * 4));
            for (int i = 0; i < n; i++) samples[i] = ints[i] / 2147483648f;
        }
        else
        {
            int n = e.BytesRecorded / 2;
            samples = new float[n];
            var shorts = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, n * 2));
            for (int i = 0; i < n; i++) samples[i] = shorts[i] / 32768f;
        }
        foreach (var s in samples)
        {
            float a = Math.Abs(s);
            if (a > _peak) _peak = a;
        }
        _events++;
        _totalBytes += e.BytesRecorded;
        _queue.Enqueue(samples);

        var buf = new float[8192];
        int read;
        while ((read = _resampler.Read(buf, 0, buf.Length)) > 0)
        {
            var shortsOut = new short[read];
            for (int i = 0; i < read; i++)
            {
                double v = Math.Clamp(buf[i], -1.0, 1.0);
                shortsOut[i] = (short)(v * 32767);
            }
            _onPcm(shortsOut);
            _totalOutSamples += read;
            if (read < buf.Length) break;
        }
        if (_events % 100 == 1)
        {
            AppLog.Write($"capture events={_events} bytes={_totalBytes} peak={_peak:F4} outSamples={_totalOutSamples}");
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null) _onError(e.Exception.Message);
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
