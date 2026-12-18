using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using NAudio.CoreAudioApi;

namespace AkiCastWin;

public enum SourceKind
{
    System,
    App,
    Input
}

public sealed class SourceOption
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed partial class AudioSourceEntry : ObservableObject
{
    private SourceKind _kind = SourceKind.System;
    public SourceKind Kind
    {
        get => _kind;
        set
        {
            if (SetProperty(ref _kind, value))
            {
                OnPropertyChanged(nameof(KindIndex));
                OnPropertyChanged(nameof(PickerVisible));
            }
        }
    }

    public int KindIndex
    {
        get => (int)_kind;
        set => Kind = (SourceKind)Math.Clamp(value, 0, 2);
    }

    public bool PickerVisible => Kind != SourceKind.System;

    private string _targetId = "";
    public string TargetId
    {
        get => _targetId;
        set => SetProperty(ref _targetId, value);
    }

    private double _gainPercent = 100;
    public double GainPercent
    {
        get => _gainPercent;
        set
        {
            // 100% is unity; older saved values above that are clamped.
            if (SetProperty(ref _gainPercent, Math.Clamp(value, 0, 100)))
                OnPropertyChanged(nameof(GainText));
        }
    }

    public string GainText => $"{(int)Math.Round(_gainPercent)}%";

    private bool _enabled = true;
    public bool Enabled
    {
        get => _enabled;
        set => SetProperty(ref _enabled, value);
    }

    private SourceOption? _selectedOption;
    public SourceOption? SelectedOption
    {
        get => _selectedOption;
        set
        {
            if (SetProperty(ref _selectedOption, value) && value is not null && value.Id != _targetId)
            {
                _targetId = value.Id;
                OnPropertyChanged(nameof(TargetId));
            }
        }
    }

    public ObservableCollection<SourceOption> PickerItems { get; } = new();

    /* ~200 ms of 44.1 kHz stereo: enough to absorb capture jitter and clock drift, never a latency sink. */
    private readonly FloatRing _ring = new(44100 * 2 / 5, 2);
    private const int PrimeFloats = 44100 * 2 / 50; /* 20 ms before a source joins a multi-source mix */
    private bool _primed;

    internal string Fingerprint => $"{Kind}|{TargetId}";

    internal void Enqueue(ReadOnlySpan<float> samples) => _ring.Write(samples);

    /// <summary>Single-source path: take everything that is there.</summary>
    internal int DequeueInto(Span<float> dst) => _ring.Read(dst);

    /// <summary>Multi-source path: the mixer clock asks for a fixed amount; a source that runs dry re-buffers
    /// instead of padding zeros into the middle of the music.</summary>
    internal int PullClocked(Span<float> dst)
    {
        if (!_primed)
        {
            if (_ring.Count < PrimeFloats) return 0;
            _primed = true;
        }
        int n = _ring.Read(dst);
        if (n < dst.Length) _primed = false;
        return n;
    }

    internal void ClearQueue()
    {
        _ring.Clear();
        _primed = false;
    }
}

internal static class AudioDeviceLister
{
    private static readonly MMDeviceEnumerator SharedEnumerator = new();

    public static (List<SourceOption> Options, Dictionary<string, MMDevice> Devices) ListInputs()
    {
        var options = new List<SourceOption>();
        var devices = new Dictionary<string, MMDevice>();
        try
        {
            foreach (var device in SharedEnumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                devices[device.ID] = device;
                string label;
                try { label = device.FriendlyName; }
                catch { label = device.ID; }
                options.Add(new SourceOption { Id = device.ID, Label = label });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"list inputs failed: {ex.Message}");
        }
        return (options, devices);
    }

    public static List<SourceOption> ListApps()
    {
        var options = new List<SourceOption>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var render = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            var sessions = render.AudioSessionManager.Sessions;
            var seen = new HashSet<uint>();
            for (int i = 0; i < sessions.Count; i++)
            {
                uint pid;
                try { pid = sessions[i].GetProcessID; }
                catch { continue; }
                if (pid == 0 || !seen.Add(pid)) continue;
                string name;
                try { name = Process.GetProcessById((int)pid).ProcessName + ".exe"; }
                catch { name = "PID " + pid; }
                options.Add(new SourceOption { Id = pid.ToString(), Label = $"{name} ({pid})" });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"list apps failed: {ex.Message}");
        }
        return options;
    }
}
