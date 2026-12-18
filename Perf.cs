using System.Runtime.InteropServices;

namespace AkiCastWin;

/// <summary>Real-time scheduling helpers for the capture/mix threads.</summary>
internal static class Perf
{
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);

    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint ms);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint ms);

    private static int _timerRefs;

    /// <summary>1 ms timer while streaming (default is ~15.6 ms, which wrecks short sleeps).</summary>
    public static void BeginFineTimer()
    {
        if (Interlocked.Increment(ref _timerRefs) == 1) timeBeginPeriod(1);
    }

    public static void EndFineTimer()
    {
        if (Interlocked.Decrement(ref _timerRefs) == 0) timeEndPeriod(1);
    }

    /// <summary>Puts the calling thread in the MMCSS "Pro Audio" class until disposed.</summary>
    public static IDisposable BoostAudioThread()
    {
        uint index = 0;
        IntPtr h = AvSetMmThreadCharacteristicsW("Pro Audio", ref index);
        if (h == IntPtr.Zero)
        {
            index = 0;
            h = AvSetMmThreadCharacteristicsW("Audio", ref index);
        }
        return new Boost(h);
    }

    private sealed class Boost : IDisposable
    {
        private IntPtr _h;
        public Boost(IntPtr h) => _h = h;

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _h, IntPtr.Zero);
            if (h != IntPtr.Zero) AvRevertMmThreadCharacteristics(h);
        }
    }
}

internal delegate void SamplesSink(ReadOnlySpan<float> samples);

/// <summary>Fixed-size float FIFO. Writers drop the oldest samples on overflow; frame-aligned.</summary>
internal sealed class FloatRing
{
    private readonly float[] _buf;
    private readonly int _align;
    private readonly object _lock = new();
    private int _read;
    private int _count;

    public FloatRing(int capacity, int align = 2)
    {
        _align = Math.Max(1, align);
        _buf = new float[Math.Max(_align, capacity / _align * _align)];
    }

    public int Count
    {
        get { lock (_lock) return _count; }
    }

    public void Write(ReadOnlySpan<float> src)
    {
        src = src.Slice(0, src.Length / _align * _align);
        if (src.Length == 0) return;
        lock (_lock)
        {
            if (src.Length >= _buf.Length)
            {
                src = src.Slice(src.Length - _buf.Length);
                _read = 0;
                _count = 0;
            }
            int overflow = _count + src.Length - _buf.Length;
            if (overflow > 0)
            {
                overflow = (overflow + _align - 1) / _align * _align;
                _read = (_read + overflow) % _buf.Length;
                _count -= overflow;
            }
            int w = (_read + _count) % _buf.Length;
            int first = Math.Min(src.Length, _buf.Length - w);
            src.Slice(0, first).CopyTo(_buf.AsSpan(w));
            if (first < src.Length) src.Slice(first).CopyTo(_buf);
            _count += src.Length;
        }
    }

    public int Read(Span<float> dst)
    {
        lock (_lock)
        {
            int n = Math.Min(dst.Length, _count);
            n -= n % _align;
            if (n <= 0) return 0;
            int first = Math.Min(n, _buf.Length - _read);
            _buf.AsSpan(_read, first).CopyTo(dst);
            if (first < n) _buf.AsSpan(0, n - first).CopyTo(dst.Slice(first));
            _read = (_read + n) % _buf.Length;
            _count -= n;
            return n;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _read = 0;
            _count = 0;
        }
    }
}
