using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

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
    private ToneFeeder? _feeder;
    private SystemAudioCapture? _capture;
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

    private bool _toneOn;
    public bool ToneOn { get => _toneOn; set => SetProperty(ref _toneOn, value); }

    private bool _systemAudioOn;
    public bool SystemAudioOn { get => _systemAudioOn; set => SetProperty(ref _systemAudioOn, value); }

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
    public uint LatencyNowMs { get => _latencyNowMs; set => SetProperty(ref _latencyNowMs, value); }

    private int _volumeReported = -1;
    public int VolumeReported { get => _volumeReported; set => SetProperty(ref _volumeReported, value); }

    public string LibVersion => Lib.Version;

    public Poller()
    {
        _ui = SynchronizationContext.Current;
        _selfHandle = GCHandle.Alloc(this);
        LoadState();
    }

    private void Post(Action action)
    {
        if (_ui is not null) _ui.Post(_ => action(), null);
        else action();
    }

    private static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AkiCast", "state.json");

    private sealed class PersistedState
    {
        public List<DeviceInfo> Devices { get; set; } = new();
        public string? SelectedId { get; set; }
        public bool SystemAudio { get; set; }
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var state = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(StatePath));
            if (state is null) return;
            foreach (var device in state.Devices) Devices.Add(device);
            SystemAudioOn = state.SystemAudio;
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
                SystemAudio = SystemAudioOn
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
        bool wantTone = ToneOn;
        bool wantSystem = SystemAudioOn;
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
                    int v = Lib.akicast_get_volume(c);
                    if (v >= 0) VolumeValue = v;
                    StartStatsLoop();
                    if (wantSystem) StartSystemAudio();
                    else if (wantTone) StartTone();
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
        StopSystemAudio();
        _feeder?.Stop();
        _feeder = null;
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

    public void SetToneOn(bool on)
    {
        if (on && SystemAudioOn) SetSystemAudioOn(false);
        ToneOn = on;
        if (on)
        {
            if (IsStreaming) StartTone();
        }
        else
        {
            _feeder?.Stop();
            _feeder = null;
        }
    }

    private void StartTone()
    {
        if (_ctx == IntPtr.Zero || _feeder is not null) return;
        var feeder = new ToneFeeder(_ctx, PushPcm);
        _feeder = feeder;
        feeder.Start();
    }

    public void SetSystemAudioOn(bool on)
    {
        SystemAudioOn = on;
        AppLog.Write($"system audio on={on} streaming={IsStreaming}");
        SaveState();
        if (on)
        {
            if (ToneOn) SetToneOn(false);
            if (IsStreaming) StartSystemAudio();
        }
        else
        {
            StopSystemAudio();
        }
    }

    private void StartSystemAudio()
    {
        if (_ctx == IntPtr.Zero || _capture is not null) return;
        var cap = new SystemAudioCapture(PushPcm, msg => { AppLog.Write($"system audio stopped: {msg}"); Post(() => FailSystemAudio()); });
        _capture = cap;
        try
        {
            cap.Start();
            AppLog.Write("system audio started");
        }
        catch (Exception ex)
        {
            AppLog.Write($"system audio start failed: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            FailSystemAudio();
        }
    }

    private void FailSystemAudio()
    {
        if (!IsStreaming) return;
        SystemAudioOn = false;
        SaveState();
        CleanupConnection();
        ErrorMessage = "System audio failed to start.";
        Phase = PhaseKind.Error;
    }

    private void StopSystemAudio()
    {
        _capture?.Stop();
        _capture = null;
    }

    private void PushPcm(short[] samples)
    {
        var c = _ctx;
        if (c == IntPtr.Zero || samples.Length < 2) return;
        int rc = Lib.akicast_push_pcm(c, samples, (UIntPtr)(samples.Length / 2));
        if (rc < 0) AppLog.Write($"push_pcm rc={rc} frames={samples.Length / 2}");
        else System.Threading.Interlocked.Add(ref _pcmFramesPushed, samples.Length / 2);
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
        else Lib.akicast_set_latency_ms(c, (uint)LatencyMs);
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
                AppLog.Write($"stats accepted={st.FramesAccepted} underruns={st.Underruns} dropped={st.FramesDropped} queued={st.QueuedFrames} vol={vol} lat={lat} pushed={_pcmFramesPushed}");
            }
            LatencyNowMs = lat;
            VolumeReported = vol;
        });
    }
}

internal sealed class ToneFeeder
{
    private readonly IntPtr _ctx;
    private readonly Action<short[]> _push;
    private Thread? _thread;
    private CancellationTokenSource? _cts;

    public ToneFeeder(IntPtr ctx, Action<short[]> push)
    {
        _ctx = ctx;
        _push = push;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _thread = new Thread(() => Run(ct)) { IsBackground = true, Name = "AkiCastTone" };
        _thread.Start();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _thread?.Join(2000);
        _thread = null;
        _cts?.Dispose();
        _cts = null;
    }

    private void Run(CancellationToken ct)
    {
        double angle = 0;
        double step = 2.0 * Math.PI * 440.0 / 44100.0;
        long sent = 0;
        var start = Stopwatch.StartNew();
        var buf = new short[352 * 2];
        while (!ct.IsCancellationRequested)
        {
            for (int i = 0; i < 352; i++)
            {
                var s = (short)(Math.Sin(angle) * 0.2 * 32767.0);
                buf[2 * i] = s;
                buf[2 * i + 1] = s;
                angle += step;
                if (angle > 2.0 * Math.PI) angle -= 2.0 * Math.PI;
            }
            _push(buf);
            sent += 352;
            double dueMs = sent * 1000.0 / 44100.0;
            double remaining = dueMs - start.Elapsed.TotalMilliseconds;
            if (remaining > 0) Thread.Sleep((int)Math.Min(remaining, 50));
        }
    }
}
