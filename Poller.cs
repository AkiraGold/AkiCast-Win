using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AkiCastWin;

public sealed class DeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public ushort Port { get; set; }
    public string Model { get; set; } = "";

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Host : Name;

    [JsonIgnore]
    public string Detail => string.IsNullOrEmpty(Model) ? $"{Host}:{Port}" : $"{Host}:{Port} · {Model}";
}

public enum PhaseKind
{
    Idle,
    Connecting,
    Streaming,
    Error
}

/// <summary>Persists state; native calls off UI thread, marshaled via captured sync context.</summary>
public sealed partial class Poller : ObservableObject
{
    private readonly SynchronizationContext? _ui;
    private readonly GCHandle _selfHandle;
    private IntPtr _ctx = IntPtr.Zero;
    private int _connectGen;
    private int _connectInFlightGen;
    private sealed class WorkerHandle
    {
        public required ISourceWorker Worker { get; init; }
        public required string Fingerprint { get; init; }
    }

    private readonly Dictionary<AudioSourceEntry, WorkerHandle> _workers = new();
    private MixerFeeder? _mixer;
    private Dictionary<string, NAudio.CoreAudioApi.MMDevice> _inputDevices = new();
    private volatile IReadOnlyList<AudioSourceEntry> _mixerSnapshot = Array.Empty<AudioSourceEntry>();
    private CancellationTokenSource? _statsCts;
    private Lib.DiscoverFn? _discoverFn;

    private static readonly Lib.EventFn EventFn = (ctx, eventCode, code, message, user) =>
    {
        if (user == IntPtr.Zero) return;
        var handle = GCHandle.FromIntPtr(user);
        if (handle.Target is Poller poller)
        {
            poller.OnNativeEvent(ctx, eventCode, code, message ?? "");
        }
    };

    public ObservableCollection<DeviceInfo> Devices { get; } = new();

    private string? _selectedId;
    public string? SelectedId { get => _selectedId; set => SetProperty(ref _selectedId, value); }

    private string _manualHost = "";
    public string ManualHost { get => _manualHost; set => SetProperty(ref _manualHost, value); }

    private string _manualPort = "7000";
    public string ManualPort { get => _manualPort; set => SetProperty(ref _manualPort, value); }

    private bool _discovering;
    public bool Discovering { get => _discovering; private set => SetProperty(ref _discovering, value); }

    private PhaseKind _phase = PhaseKind.Idle;
    public PhaseKind Phase
    {
        get => _phase;
        set
        {
            if (SetProperty(ref _phase, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(IsStreaming));
                OnPropertyChanged(nameof(IsConnecting));
            }
        }
    }

    public string StatusText => Phase switch
    {
        PhaseKind.Connecting => "Connecting",
        PhaseKind.Streaming => "Streaming",
        PhaseKind.Error => "Error",
        _ => "Idle"
    };

    public bool IsStreaming => Phase == PhaseKind.Streaming;
    public bool IsConnecting => Phase == PhaseKind.Connecting;

    private string _errorMessage = "";
    public string ErrorMessage { get => _errorMessage; set => SetProperty(ref _errorMessage, value); }

    public ObservableCollection<AudioSourceEntry> Sources { get; } = new();

    public ObservableCollection<SourceOption> AvailableApps { get; } = new();

    public ObservableCollection<SourceOption> AvailableInputs { get; } = new();

    private string _connectedDeviceName = "";
    public string ConnectedDeviceName { get => _connectedDeviceName; set => SetProperty(ref _connectedDeviceName, value); }

    private double _volumeValue = 34;
    public double VolumeValue { get => _volumeValue; set => SetProperty(ref _volumeValue, value); }

    private bool _latencyAuto = true;
    public bool LatencyAuto { get => _latencyAuto; set => SetProperty(ref _latencyAuto, value); }

    private double _latencyMs = 100;
    public double LatencyMs { get => _latencyMs; set => SetProperty(ref _latencyMs, value); }

    private ulong _statUnderruns;
    public ulong StatUnderruns { get => _statUnderruns; set => SetProperty(ref _statUnderruns, value); }

    private ulong _statDropped;
    public ulong StatDropped { get => _statDropped; set => SetProperty(ref _statDropped, value); }

    private uint _statQueued;
    public uint StatQueued { get => _statQueued; set => SetProperty(ref _statQueued, value); }

    private uint _latencyNowMs;
    public uint LatencyNowMs { get => _latencyNowMs; set { if (SetProperty(ref _latencyNowMs, value)) OnPropertyChanged(nameof(LatencyEstimateMs)); } }

    private uint _latencyOwnMs;
    public uint LatencyOwnMs { get => _latencyOwnMs; set { if (SetProperty(ref _latencyOwnMs, value)) OnPropertyChanged(nameof(LatencyEstimateMs)); } }

    public uint LatencyEstimateMs => LatencyNowMs + LatencyOwnMs;

    private int _volumeReported = -1;
    public int VolumeReported { get => _volumeReported; set => SetProperty(ref _volumeReported, value); }

    public string LibVersion => Lib.Version;

    public Poller()
    {
        _ui = SynchronizationContext.Current;
        _selfHandle = GCHandle.Alloc(this);
        Sources.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
            {
                foreach (AudioSourceEntry entry in e.OldItems)
                {
                    entry.PropertyChanged -= OnEntryChanged;
                    StopWorker(entry);
                }
            }
            if (e.NewItems is not null)
            {
                foreach (AudioSourceEntry entry in e.NewItems)
                {
                    entry.PropertyChanged += OnEntryChanged;
                }
            }
            ReconcileWorkers();
            SaveState();
            OnPropertyChanged(nameof(Sources));
        };
        LoadState();
    }

    private void Post(Action action)
    {
        if (_ui is not null) _ui.Post(_ => action(), null);
        else action();
    }

    private static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AkiCast", "state.json");

    private sealed class PersistedSource
    {
        public string Kind { get; set; } = "System";
        public string TargetId { get; set; } = "";
        public double GainPercent { get; set; } = 100;
        public bool Enabled { get; set; } = true;
    }

    private sealed class PersistedState
    {
        public List<DeviceInfo> Devices { get; set; } = new();
        public string? SelectedId { get; set; }
        public List<PersistedSource> Sources { get; set; } = new();
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var text = File.ReadAllText(StatePath);
            bool legacySystemAudio = false;
            try
            {
                using var doc = JsonDocument.Parse(text);
                legacySystemAudio = doc.RootElement.TryGetProperty("SystemAudio", out var v)
                    && v.ValueKind == JsonValueKind.True;
            }
            catch { }
            var state = JsonSerializer.Deserialize<PersistedState>(text);
            if (state is null) return;
            foreach (var device in state.Devices) Devices.Add(device);
            foreach (var src in state.Sources)
            {
                Sources.Add(new AudioSourceEntry
                {
                    Kind = Enum.TryParse<SourceKind>(src.Kind, out var kind) ? kind : SourceKind.System,
                    TargetId = src.TargetId,
                    GainPercent = src.GainPercent,
                    Enabled = src.Enabled
                });
            }
            if (Sources.Count == 0 && legacySystemAudio)
            {
                Sources.Add(new AudioSourceEntry { Kind = SourceKind.System, Enabled = true });
            }
            if (state.SelectedId is not null)
            {
                var dev = Devices.FirstOrDefault(d => d.Id == state.SelectedId);
                if (dev is not null)
                {
                    SelectedId = dev.Id;
                    ManualHost = dev.Host;
                    ManualPort = dev.Port.ToString();
                }
            }
        }
        catch
        {
            // Corrupt or unreadable state: start clean rather than crash.
        }
    }

    private void SaveState()
    {
        try
        {
            var state = new PersistedState
            {
                Devices = Devices.ToList(),
                SelectedId = SelectedId,
                Sources = Sources.Select(e => new PersistedSource
                {
                    Kind = e.Kind.ToString(),
                    TargetId = e.TargetId,
                    GainPercent = e.GainPercent,
                    Enabled = e.Enabled
                }).ToList()
            };
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // Persistence is best-effort.
        }
    }

    public async Task DiscoverAsync()
    {
        if (Discovering) return;
        Discovering = true;
        var results = new List<DeviceInfo>();
        var gc = GCHandle.Alloc(results);
        Lib.DiscoverFn fn = (device, _) =>
        {
            if (device == IntPtr.Zero) return;
            var nd = Marshal.PtrToStructure<Lib.NativeDevice>(device);
            results.Add(new DeviceInfo
            {
                Id = Lib.Utf8(nd.Id),
                Name = Lib.Utf8(nd.Name),
                Host = Lib.Utf8(nd.Host),
                Port = nd.Port,
                Model = Lib.Utf8(nd.Model)
            });
        };
        _discoverFn = fn;
        try
        {
            await Task.Run(() => Lib.akicast_discover(3000, fn, GCHandle.ToIntPtr(gc)));
        }
        catch
        {
            // Discovery failure leaves the remembered list untouched.
        }
        finally
        {
            gc.Free();
            _discoverFn = null;
        }

        Post(() =>
        {
            Devices.Clear();
            foreach (var device in results) Devices.Add(device);
            if (SelectedId is not null && !results.Any(d => d.Id == SelectedId))
            {
                SelectedId = null;
            }
            SaveState();
            Discovering = false;
        });
    }

    public void Select(DeviceInfo device)
    {
        SelectedId = device.Id;
        ManualHost = device.Host;
        ManualPort = device.Port.ToString();
        SaveState();
    }

    public void SelectById(string? id)
    {
        if (id is null) return;
        var device = Devices.FirstOrDefault(d => d.Id == id);
        if (device is not null && SelectedId != id) Select(device);
    }

    public void Connect()
    {
        var host = ManualHost.Trim();
        if (host.Length == 0 || _ctx != IntPtr.Zero) return;
        if (SelectedId is not null)
        {
            var dev = Devices.FirstOrDefault(d => d.Id == SelectedId);
            if (dev is not null && dev.Host != host) SelectedId = null;
        }
        ushort port = ushort.TryParse(ManualPort, out var parsed) ? parsed : (ushort)7000;
        Phase = PhaseKind.Connecting;
        ErrorMessage = "";
        bool useAuto = LatencyAuto;
        uint fixedMs = (uint)LatencyMs;
        int gen = ++_connectGen;
        _connectInFlightGen = gen;

        Task.Run(() =>
        {
            Lib.akicast_config_init(out var cfg);
            cfg.SampleRate = 44100;
            cfg.Channels = 2;
            cfg.User = GCHandle.ToIntPtr(_selfHandle);
            cfg.OnEvent = EventFn;
            cfg.ConnectTimeoutMs = 15000;
            var c = Lib.akicast_create(ref cfg);
            if (c == IntPtr.Zero)
            {
                Post(() =>
                {
                    if (_connectInFlightGen == gen) _connectInFlightGen = 0;
                    if (gen != _connectGen) return;
                    ErrorMessage = "Could not create context";
                    Phase = PhaseKind.Error;
                });
                return;
            }
            _ctx = c;
            if (useAuto) Lib.akicast_set_latency_auto(c);
            else Lib.akicast_set_latency_ms(c, fixedMs);
            int rc = Lib.akicast_connect(c, host, port);
            AppLog.Write($"connect finished gen={gen} rc={rc}");
            Post(() =>
            {
                if (_connectInFlightGen == gen) _connectInFlightGen = 0;
                if (gen != _connectGen)
                {
                    Lib.akicast_destroy(c);
                    return;
                }
                if (rc == 0)
                {
                    Phase = PhaseKind.Streaming;
                    ConnectedDeviceName = SelectedId is not null
                        ? Devices.FirstOrDefault(d => d.Id == SelectedId)?.DisplayName ?? host
                        : host;
                    int v = Lib.akicast_get_volume(c);
                    if (v >= 0) VolumeValue = v;
                    StartStatsLoop();
                    StartMixer();
                    ReconcileWorkers();
                }
                else
                {
                    bool ours = _ctx == c;
                    CleanupConnection();
                    if (!ours) Lib.akicast_destroy(c);
                    if (string.IsNullOrEmpty(ErrorMessage))
                        ErrorMessage = $"Connection failed ({rc})";
                    Phase = PhaseKind.Error;
                }
            });
        });
    }

    public void Disconnect()
    {
        ++_connectGen;
        CleanupConnection();
        Phase = PhaseKind.Idle;
    }

    private void CleanupConnection()
    {
        StopMixerAndWorkers();
        _statsCts?.Cancel();
        _statsCts?.Dispose();
        _statsCts = null;
        if (_ctx != IntPtr.Zero)
        {
            var c = _ctx;
            _ctx = IntPtr.Zero;
            Lib.akicast_disconnect(c);
            if (_connectInFlightGen != 0)
            {
                AppLog.Write("cleanup: connect in flight, destroy deferred");
                return;
            }
            Lib.akicast_destroy(c);
        }
    }

    private void OnNativeEvent(IntPtr ctx, int eventCode, int code, string message)
    {
        Post(() =>
        {
            if (ctx != _ctx) return;
            if (eventCode == 2) // AKICAST_EVENT_DISCONNECTED
            {
                bool wasActive = _ctx != IntPtr.Zero;
                CleanupConnection();
                if (wasActive)
                {
                    if (string.IsNullOrEmpty(message)) Phase = PhaseKind.Idle;
                    else { ErrorMessage = message; Phase = PhaseKind.Error; }
                }
            }
            else if (eventCode == 4) // AKICAST_EVENT_ERROR
            {
                CleanupConnection();
                ErrorMessage = string.IsNullOrEmpty(message) ? $"Error {code}" : message;
                Phase = PhaseKind.Error;
            }
        });
    }

    public void PersistState() => SaveState();

    public void AddSource()
    {
        Sources.Add(new AudioSourceEntry { Kind = SourceKind.System, Enabled = true });
    }

    public void RemoveSource(AudioSourceEntry entry)
    {
        Sources.Remove(entry);
    }

    public async Task RefreshPickersAsync()
    {
        var (inputs, devices) = await Task.Run(AudioDeviceLister.ListInputs);
        var apps = await Task.Run(AudioDeviceLister.ListApps);
        Post(() =>
        {
            _inputDevices = devices;
            AvailableInputs.Clear();
            foreach (var option in inputs) AvailableInputs.Add(option);
            AvailableApps.Clear();
            foreach (var option in apps) AvailableApps.Add(option);
            foreach (var entry in Sources) RefreshEntryPicker(entry);
        });
    }

    private void RefreshEntryPicker(AudioSourceEntry entry)
    {
        var source = entry.Kind switch
        {
            SourceKind.App => AvailableApps,
            SourceKind.Input => AvailableInputs,
            _ => null
        };
        entry.PickerItems.Clear();
        if (source is not null)
        {
            foreach (var option in source) entry.PickerItems.Add(option);
        }
        entry.SelectedOption = entry.PickerItems.FirstOrDefault(o => o.Id == entry.TargetId);
    }

    private void OnEntryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not AudioSourceEntry entry) return;
        if (e.PropertyName == nameof(AudioSourceEntry.Kind) || e.PropertyName == nameof(AudioSourceEntry.KindIndex))
        {
            RefreshEntryPicker(entry);
            if (entry.Kind == SourceKind.App || entry.Kind == SourceKind.Input)
            {
                _ = RefreshPickersAsync();
            }
        }
        if (e.PropertyName is nameof(AudioSourceEntry.Kind) or nameof(AudioSourceEntry.TargetId)
            or nameof(AudioSourceEntry.Enabled))
        {
            ReconcileWorkers();
            SaveState();
        }
    }

    private readonly AutoResetEvent _mixerWake = new(false);

    private void OnSamples(AudioSourceEntry entry, ReadOnlySpan<float> samples)
    {
        entry.Enqueue(samples);
        _mixerWake.Set();
    }

    private void StartMixer()
    {
        if (_mixer is not null) return;
        Perf.BeginFineTimer();
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        _mixer = new MixerFeeder(() => _mixerSnapshot, PushPcm, _mixerWake);
        _mixer.Start();
    }

    private void StopMixerAndWorkers()
    {
        if (_mixer is not null)
        {
            _mixer.Stop();
            _mixer = null;
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive;
            Perf.EndFineTimer();
        }
        StopAllWorkers();
    }

    private void StopAllWorkers()
    {
        foreach (var handle in _workers.Values) handle.Worker.Stop();
        _workers.Clear();
        foreach (var entry in Sources) entry.ClearQueue();
    }

    private void StopWorker(AudioSourceEntry entry)
    {
        if (_workers.Remove(entry, out var handle))
        {
            handle.Worker.Stop();
            entry.ClearQueue();
        }
    }

    private void ReconcileWorkers()
    {
        _mixerSnapshot = Sources.Where(e => e.Enabled).ToList();
        if (!IsStreaming)
        {
            StopAllWorkers();
            return;
        }
        foreach (var entry in _workers.Keys.ToList())
        {
            if (!entry.Enabled || !_workers[entry].Fingerprint.Equals(entry.Fingerprint, StringComparison.Ordinal))
            {
                StopWorker(entry);
            }
        }
        foreach (var entry in Sources)
        {
            if (entry.Enabled && !_workers.ContainsKey(entry))
            {
                StartWorker(entry);
            }
        }
    }

    private void StartWorker(AudioSourceEntry entry)
    {
        ISourceWorker worker;
        try
        {
            worker = entry.Kind switch
            {
                SourceKind.App => CreateAppWorker(entry),
                SourceKind.Input => CreateInputWorker(entry),
                _ => new WasapiDeviceCapture(new WasapiLoopbackCapture(),
                    samples => OnSamples(entry, samples),
                    msg => OnWorkerError(entry, msg))
            };
            worker.Start();
        }
        catch (Exception ex)
        {
            AppLog.Write($"source start failed kind={entry.Kind} target={entry.TargetId}: {ex.Message}");
            Post(() => entry.Enabled = false);
            return;
        }
        _workers[entry] = new WorkerHandle { Worker = worker, Fingerprint = entry.Fingerprint };
        AppLog.Write($"source started kind={entry.Kind} target={entry.TargetId}");
    }

    private ISourceWorker CreateInputWorker(AudioSourceEntry entry)
    {
        if (!_inputDevices.TryGetValue(entry.TargetId, out var device))
        {
            throw new InvalidOperationException($"input device not found: {entry.TargetId}");
        }
        return new WasapiDeviceCapture(new WasapiCapture(device),
            samples => OnSamples(entry, samples),
            msg => OnWorkerError(entry, msg));
    }

    private ISourceWorker CreateAppWorker(AudioSourceEntry entry)
    {
        if (!uint.TryParse(entry.TargetId, out uint pid) || pid == 0)
        {
            throw new InvalidOperationException($"invalid app pid: {entry.TargetId}");
        }
        return new ProcessLoopbackCapture(pid,
            samples => OnSamples(entry, samples),
            msg => OnWorkerError(entry, msg));
    }

    private void OnWorkerError(AudioSourceEntry entry, string message)
    {
        AppLog.Write($"source stopped kind={entry.Kind} target={entry.TargetId}: {message}");
        Post(() =>
        {
            if (entry.Enabled) entry.Enabled = false;
        });
    }

    private void PushPcm(short[] samples, int frames)
    {
        var c = _ctx;
        if (c == IntPtr.Zero || frames <= 0) return;
        int rc = Lib.akicast_push_pcm(c, samples, (UIntPtr)frames);
        if (rc < 0) AppLog.Write($"push_pcm rc={rc} frames={frames}");
        else System.Threading.Interlocked.Add(ref _pcmFramesPushed, frames);
    }

    private long _pcmFramesPushed;
    private int _lastLoggedVolume = -1;
    private DateTime _lastVolumeLog = DateTime.MinValue;

    public void ApplyVolume()
    {
        var c = _ctx;
        if (c == IntPtr.Zero) return;
        int value = (int)Math.Round(VolumeValue);
        Lib.akicast_set_volume(c, value);
        var now = DateTime.Now;
        if (value != _lastLoggedVolume && (now - _lastVolumeLog).TotalSeconds >= 1)
        {
            _lastLoggedVolume = value;
            _lastVolumeLog = now;
            AppLog.Write($"set_volume {value}");
        }
    }

    public void ApplyLatency()
    {
        var c = _ctx;
        if (c == IntPtr.Zero) return;
        if (LatencyAuto) Lib.akicast_set_latency_auto(c);
        else
        {
            Lib.akicast_set_latency_ms(c, (uint)LatencyMs);
            _ = Task.Delay(700).ContinueWith(_ => TickStats(c));
        }
    }

    public void LatencyModeChanged()
    {
        var c = _ctx;
        if (c == IntPtr.Zero) return;
        if (LatencyAuto)
        {
            Task.Run(() => Lib.akicast_set_latency_auto(c));
        }
        else
        {
            Task.Run(() =>
            {
                uint current = Lib.akicast_get_latency_ms(c);
                Post(() =>
                {
                    LatencyMs = current;
                    ApplyLatency();
                });
            });
        }
    }

    private void StartStatsLoop()
    {
        _statsCts?.Cancel();
        _statsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _statsCts = cts;
        var ctx = _ctx;
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TickStats(ctx);
                try { await Task.Delay(2000, cts.Token); }
                catch (TaskCanceledException) { break; }
            }
        });
    }

    private const uint OwnBaseMs = 18;

    private void TickStats(IntPtr c)
    {
        if (c == IntPtr.Zero || _ctx != c) return;
        int ok = Lib.akicast_get_stats(c, out var st);
        uint lat = Lib.akicast_get_latency_ms(c);
        int vol = Lib.akicast_get_volume(c);
        Post(() =>
        {
            if (ok == 0)
            {
                StatUnderruns = st.Underruns;
                StatDropped = st.FramesDropped;
                StatQueued = st.QueuedFrames;
                LatencyOwnMs = OwnBaseMs + st.QueuedFrames * 1000u / 44100u;
                AppLog.Write($"stats accepted={st.FramesAccepted} underruns={st.Underruns} dropped={st.FramesDropped} queued={st.QueuedFrames} vol={vol} lat={lat} pushed={_pcmFramesPushed}");
            }
            LatencyNowMs = lat;
            VolumeReported = vol;
        });
    }
}

internal sealed class MixerFeeder
{
    private const int Rate = 44100;
    private const int MaxFloats = 8192;

    private readonly Func<IReadOnlyList<AudioSourceEntry>> _sources;
    private readonly Action<short[], int> _push;
    private readonly AutoResetEvent _wake;
    private Thread? _thread;
    private volatile bool _stop;

    public MixerFeeder(Func<IReadOnlyList<AudioSourceEntry>> sources, Action<short[], int> push, AutoResetEvent wake)
    {
        _sources = sources;
        _push = push;
        _wake = wake;
    }

    public void Start()
    {
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "AkiCastMixer", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _wake.Set();
        _thread?.Join(2000);
        _thread = null;
    }

    /* One source: wake-driven pass-through. Several: clocked mix. */
    private void Run()
    {
        using var boost = Perf.BoostAudioThread();
        var mix = new float[MaxFloats];
        var tmp = new float[MaxFloats];
        var output = new short[MaxFloats];
        long freq = Stopwatch.Frequency;
        bool clocked = false;
        long clockStart = 0;
        long emitted = 0;

        while (!_stop)
        {
            var list = _sources();
            int active = 0;
            foreach (var e in list) if (e.Enabled) active++;

            int outFloats = 0;
            if (active <= 1)
            {
                clocked = false;
                _wake.WaitOne(10);
                foreach (var e in list)
                {
                    if (!e.Enabled) continue;
                    int n = e.DequeueInto(tmp.AsSpan(0, MaxFloats));
                    if (n == 0) continue;
                    Accumulate(mix, tmp, n, (float)(e.GainPercent / 100.0));
                    outFloats = Math.Max(outFloats, n);
                }
            }
            else
            {
                long now = Stopwatch.GetTimestamp();
                if (!clocked)
                {
                    clocked = true;
                    clockStart = now;
                    emitted = 0;
                }
                long due = (now - clockStart) * Rate / freq - emitted;
                if (due > Rate / 4)
                {
                    clockStart = now;
                    emitted = 0;
                    due = 0;
                }
                if (due < 220)
                {
                    _wake.WaitOne(2);
                    continue;
                }
                int want = (int)Math.Min(due, MaxFloats / 2) * 2;
                bool any = false;
                foreach (var e in list)
                {
                    if (!e.Enabled) continue;
                    int n = e.PullClocked(tmp.AsSpan(0, want));
                    if (n == 0) continue;
                    any = true;
                    Accumulate(mix, tmp, n, (float)(e.GainPercent / 100.0));
                }
                emitted += want / 2;
                if (any) outFloats = want;
            }

            if (outFloats < 2) continue;
            for (int i = 0; i < outFloats; i++)
            {
                float v = mix[i];
                output[i] = (short)(v >= 1f ? 32767 : v <= -1f ? -32767 : v * 32767f);
                mix[i] = 0f;
            }
            _push(output, outFloats / 2);
        }
    }

    private static void Accumulate(float[] mix, float[] src, int n, float gain)
    {
        for (int i = 0; i < n; i++) mix[i] += src[i] * gain;
    }
}
