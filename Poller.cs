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

    /* Non-fatal message: unlike PhaseKind.Error it says nothing about the current session. */
    private string _notice = "";
    public string Notice { get => _notice; private set => SetProperty(ref _notice, value); }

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
        public string? BridgeHost { get; set; }
        public ushort BridgePort { get; set; } = BridgeInfo.DefaultPort;
        public string? BridgeToken { get; set; }
        public string? BridgeName { get; set; }
        public bool BridgeMode { get; set; }
    }

    private readonly BridgeClient _bridge = new();
    private CancellationTokenSource? _bridgePollCts;
    private CancellationTokenSource? _bridgeDiscoverCts;

    private bool _bridgeMode;
    public bool BridgeMode
    {
        get => _bridgeMode;
        private set
        {
            if (SetProperty(ref _bridgeMode, value))
            {
                OnPropertyChanged(nameof(BridgeBannerText));
                OnPropertyChanged(nameof(BridgeAvailable));
            }
        }
    }

    private BridgeInfo? _foundBridge;
    public BridgeInfo? FoundBridge
    {
        get => _foundBridge;
        private set
        {
            if (SetProperty(ref _foundBridge, value))
                OnPropertyChanged(nameof(BridgeAvailable));
        }
    }

    /* Last Bridge seen, kept while it is down so it can be probed and remembered; FoundBridge is only set while it answers. */
    private BridgeInfo? _knownBridge;

    public bool BridgeAvailable => FoundBridge is not null || BridgeMode;

    private bool _bridgeBusy;
    public bool BridgeBusy { get => _bridgeBusy; private set => SetProperty(ref _bridgeBusy, value); }

    private string _bridgeName = "";
    public string BridgeName
    {
        get => _bridgeName;
        private set
        {
            if (SetProperty(ref _bridgeName, value))
                OnPropertyChanged(nameof(BridgeBannerText));
        }
    }

    private string _bridgeVersion = "";
    public string BridgeVersion
    {
        get => _bridgeVersion;
        private set
        {
            if (SetProperty(ref _bridgeVersion, value))
                OnPropertyChanged(nameof(BridgeBannerText));
        }
    }

    private string _bridgeLibVersion = "";
    public string BridgeLibVersion { get => _bridgeLibVersion; private set => SetProperty(ref _bridgeLibVersion, value); }

    public string BridgeBannerText =>
        (string.IsNullOrEmpty(BridgeName) ? "Controlling Bridge" : $"Controlling Bridge · {BridgeName}")
        + (string.IsNullOrEmpty(BridgeVersion) ? "" : $" · v{BridgeVersion}");

    public ObservableCollection<BridgeSourceInfo> BridgeSources { get; } = new();
    public ObservableCollection<BridgeSourceEntry> BridgeSourceEntries { get; } = new();

    private string? _bridgeSelectedSource;
    public string? BridgeSelectedSource
    {
        get => _bridgeSelectedSource;
        set => SetProperty(ref _bridgeSelectedSource, value);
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
            if (!string.IsNullOrEmpty(state.BridgeHost))
            {
                _knownBridge = new BridgeInfo
                {
                    Host = state.BridgeHost!,
                    Port = state.BridgePort == 0 ? BridgeInfo.DefaultPort : state.BridgePort,
                    Name = string.IsNullOrEmpty(state.BridgeName) ? BridgeInfo.DefaultName : state.BridgeName,
                    Paired = !string.IsNullOrEmpty(state.BridgeToken)
                };
                BridgeName = _knownBridge.Name;
                _bridge.BaseUrl = _knownBridge.Endpoint;
                _bridge.Token = state.BridgeToken;
                if (state.BridgeMode && !string.IsNullOrEmpty(state.BridgeToken))
                {
                    BridgeMode = true;
                    StartBridgePolling();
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
                }).ToList(),
                BridgeHost = _knownBridge?.Host,
                BridgePort = _knownBridge?.Port ?? BridgeInfo.DefaultPort,
                BridgeToken = _bridge.Token,
                BridgeName = BridgeName,
                BridgeMode = BridgeMode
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
        if (BridgeMode)
        {
            try
            {
                await _bridge.DiscoverReceiversAsync();
                var results = await _bridge.GetReceiversAsync();
                Post(() =>
                {
                    Devices.Clear();
                    foreach (var device in results) Devices.Add(device);
                    if (SelectedId is not null && !results.Any(d => d.Id == SelectedId))
                        SelectedId = null;
                    SaveState();
                    Discovering = false;
                });
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    ErrorMessage = ex.Message;
                    Discovering = false;
                });
            }
            return;
        }

        var resultsLocal = new List<DeviceInfo>();
        var gc = GCHandle.Alloc(resultsLocal);
        Lib.DiscoverFn fn = (device, _) =>
        {
            if (device == IntPtr.Zero) return;
            var nd = Marshal.PtrToStructure<Lib.NativeDevice>(device);
            resultsLocal.Add(new DeviceInfo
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
            foreach (var device in resultsLocal) Devices.Add(device);
            if (SelectedId is not null && !resultsLocal.Any(d => d.Id == SelectedId))
            {
                SelectedId = null;
            }
            SaveState();
            Discovering = false;
        });
    }

    public void StartBridgeWatcher()
    {
        _bridgeDiscoverCts?.Cancel();
        _bridgeDiscoverCts = new CancellationTokenSource();
        var ct = _bridgeDiscoverCts.Token;
        _ = Task.Run(async () =>
        {
            int misses = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var info = await BridgeClient.DiscoverAsync(TimeSpan.FromSeconds(2), ct, _knownBridge);
                    if (info is null)
                    {
                        // Two misses in a row: stop offering it. One lost probe should not flicker the button.
                        if (++misses >= 2) Post(() => { if (!BridgeMode) FoundBridge = null; });
                    }
                    else
                    {
                        misses = 0;
                        Post(() =>
                        {
                            _knownBridge = info;
                            FoundBridge = info;
                            if (string.IsNullOrEmpty(BridgeName) || BridgeName == BridgeInfo.DefaultName)
                                BridgeName = string.IsNullOrEmpty(info.Name) ? BridgeInfo.DefaultName : info.Name;
                            OnPropertyChanged(nameof(BridgeAvailable));
                        });
                    }
                }
                catch { }
                try { await Task.Delay(5000, ct); }
                catch { break; }
            }
        }, ct);
    }

    /// <summary>Everything that can fail happens before the local session is touched, so a dead or refusing
    /// Bridge leaves the current stream and its controls alone.</summary>
    public async Task EnterBridgeModeAsync()
    {
        var target = FoundBridge;
        if (target is null || BridgeBusy || BridgeMode) return;
        BridgeBusy = true;
        Notice = "";
        try
        {
            if (await BridgeClient.ProbeHttpAsync(target.Host, target.Port) is null)
            {
                AppLog.Write($"bridge unreachable {target.Endpoint}");
                FoundBridge = null;
                Notice = $"{BridgeLabel(target)} isn't responding. Check that AkiCast Bridge is running on it.";
                return;
            }

            _bridge.BaseUrl = target.Endpoint;
            BridgeStatusDto? st = null;
            bool needPair = string.IsNullOrEmpty(_bridge.Token);
            if (!needPair) (st, needPair) = await _bridge.FetchStatusAsync();
            if (needPair)
            {
                var (ok, err, _, name) = await _bridge.PairAsync();
                if (!ok)
                {
                    AppLog.Write($"bridge pairing failed: {err}");
                    Notice = err;
                    return;
                }
                if (!string.IsNullOrEmpty(name)) BridgeName = name!;
                SaveState(); // the Bridge hands out its token only once
                (st, _) = await _bridge.FetchStatusAsync();
            }
            if (st is null)
            {
                Notice = $"{BridgeLabel(target)} rejected the request.";
                return;
            }
            var sources = await _bridge.GetSourcesAsync();

            if (_ctx != IntPtr.Zero || IsStreaming || IsConnecting) Disconnect();
            BridgeMode = true;
            BridgeName = st.BridgeName;
            BridgeSources.Clear();
            foreach (var s in sources) BridgeSources.Add(s);
            BridgeSelectedSource = string.IsNullOrEmpty(st.SelectedSource) ? sources.FirstOrDefault()?.Id : st.SelectedSource;
            RebuildBridgeSourceEntries(BridgeSelectedSource);
            ErrorMessage = "";
            ApplyBridgeStatus(st);
            StartBridgePolling();
            SaveState();
            AppLog.Write("bridge mode entered");
        }
        catch (Exception ex)
        {
            AppLog.Write($"bridge switch failed: {ex.Message}");
            Notice = $"Couldn't switch to {BridgeLabel(target)}: {ex.Message}";
            return;
        }
        finally
        {
            BridgeBusy = false;
        }
        await DiscoverAsync();
    }

    private static string BridgeLabel(BridgeInfo info) =>
        string.IsNullOrEmpty(info.Name) || info.Name == BridgeInfo.DefaultName ? "The Bridge" : info.Name;

    public void ExitBridgeMode()
    {
        if (BridgeMode && (IsStreaming || IsConnecting))
            _ = _bridge.DisconnectAsync();
        StopBridgePolling();
        BridgeMode = false;
        BridgeVersion = "";
        BridgeLibVersion = "";
        Notice = "";
        Phase = PhaseKind.Idle;
        ConnectedDeviceName = "";
        SaveState();
        _ = DiscoverAsync(); // the list still holds what the Bridge could see
    }

    private void StartBridgePolling()
    {
        StopBridgePolling();
        _bridgePollCts = new CancellationTokenSource();
        var ct = _bridgePollCts.Token;
        _ = Task.Run(async () =>
        {
            int failures = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var st = await _bridge.GetStatusAsync();
                    if (st is not null)
                    {
                        bool recovered = failures >= 3;
                        failures = 0;
                        Post(() =>
                        {
                            if (recovered) Notice = "";
                            ApplyBridgeStatus(st);
                        });
                    }
                    else if (++failures == 3)
                    {
                        Post(() =>
                        {
                            if (BridgeMode) Notice = "Lost contact with the Bridge. Press Local to go back to this PC.";
                        });
                    }
                }
                catch { }
                try { await Task.Delay(500, ct); }
                catch { break; }
            }
        }, ct);
    }

    private void StopBridgePolling()
    {
        _bridgePollCts?.Cancel();
        _bridgePollCts?.Dispose();
        _bridgePollCts = null;
    }

    private void ApplyBridgeStatus(BridgeStatusDto? st)
    {
        if (st is null || !BridgeMode) return; // a late poll must not overwrite the local session
        BridgeName = st.BridgeName;
        BridgeVersion = st.Version;
        BridgeLibVersion = st.LibVersion;
        VolumeValue = st.Volume;
        VolumeReported = st.VolumeReported;
        LatencyAuto = st.LatencyAuto;
        LatencyMs = st.LatencyMs;
        LatencyNowMs = (uint)st.LatencyNowMs;
        LatencyOwnMs = st.CaptureMs + st.Queued * 1000u / 44100u;
        StatUnderruns = st.Underruns;
        StatDropped = st.Dropped;
        StatQueued = st.Queued;
        BridgeSelectedSource = st.SelectedSource;
        ConnectedDeviceName = string.IsNullOrEmpty(st.ReceiverName) ? st.ReceiverHost : st.ReceiverName;
        Phase = st.Phase switch
        {
            "connecting" => PhaseKind.Connecting,
            "streaming" => PhaseKind.Streaming,
            "error" => PhaseKind.Error,
            _ => PhaseKind.Idle
        };
        if (Phase == PhaseKind.Error && !string.IsNullOrEmpty(st.Error))
            ErrorMessage = st.Error;
        if (!string.IsNullOrEmpty(st.ReceiverHost))
        {
            ManualHost = st.ReceiverHost;
            ManualPort = st.ReceiverPort.ToString();
        }
    }

    public async Task SelectBridgeSourceAsync(string id)
    {
        if (!BridgeMode || string.IsNullOrEmpty(id)) return;
        await _bridge.SelectSourceAsync(id);
        BridgeSelectedSource = id;
    }

    public async Task ApplyBridgeSourceGainAsync(BridgeSourceEntry entry)
    {
        if (!BridgeMode || string.IsNullOrEmpty(entry.SourceId)) return;
        try
        {
            await _bridge.SetSourceGainAsync(entry.SourceId, (int)Math.Round(entry.GainPercent));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            Phase = PhaseKind.Error;
        }
    }

    public void AddBridgeSource()
    {
        if (!BridgeMode || BridgeSources.Count == 0) return;
        var entry = NewBridgeSourceEntry(BridgeSources[0].Id);
        entry.PropertyChanged += OnBridgeEntryChanged;
        BridgeSourceEntries.Add(entry);
        _ = SelectBridgeSourceAsync(entry.SourceId);
    }

    public void RemoveBridgeSource(BridgeSourceEntry entry)
    {
        entry.PropertyChanged -= OnBridgeEntryChanged;
        BridgeSourceEntries.Remove(entry);
        var next = BridgeSourceEntries.FirstOrDefault(e => e.Enabled) ?? BridgeSourceEntries.FirstOrDefault();
        if (next is not null)
            _ = SelectBridgeSourceAsync(next.SourceId);
    }

    private void RebuildBridgeSourceEntries(string? selectedId)
    {
        foreach (var e in BridgeSourceEntries)
            e.PropertyChanged -= OnBridgeEntryChanged;
        BridgeSourceEntries.Clear();
        if (BridgeSources.Count == 0) return;
        var id = selectedId ?? BridgeSources[0].Id;
        var entry = NewBridgeSourceEntry(id);
        entry.PropertyChanged += OnBridgeEntryChanged;
        BridgeSourceEntries.Add(entry);
    }

    private BridgeSourceEntry NewBridgeSourceEntry(string sourceId)
    {
        var entry = new BridgeSourceEntry { Enabled = true, SourceId = sourceId };
        foreach (var s in BridgeSources)
            entry.PickerItems.Add(new SourceOption { Id = s.Id, Label = s.Label });
        entry.SelectedOption = entry.PickerItems.FirstOrDefault(o => o.Id == sourceId)
            ?? entry.PickerItems.FirstOrDefault();
        if (entry.SelectedOption is not null)
            entry.SourceId = entry.SelectedOption.Id;
        return entry;
    }

    private void OnBridgeEntryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not BridgeSourceEntry entry) return;
        if (e.PropertyName is nameof(BridgeSourceEntry.SourceId) or nameof(BridgeSourceEntry.SelectedOption)
            or nameof(BridgeSourceEntry.Enabled))
        {
            if (entry.Enabled && !string.IsNullOrEmpty(entry.SourceId))
                _ = SelectBridgeSourceAsync(entry.SourceId);
        }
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
        if (host.Length == 0) return;

        if (BridgeMode)
        {
            if (IsConnecting || IsStreaming) return;
            ushort bport = ushort.TryParse(ManualPort, out var bp) ? bp : (ushort)7000;
            Phase = PhaseKind.Connecting;
            ErrorMessage = "";
            _ = Task.Run(async () =>
            {
                try
                {
                    await _bridge.SetLatencyAsync(LatencyAuto, (int)LatencyMs);
                    await _bridge.SetVolumeAsync((int)Math.Round(VolumeValue));
                    await _bridge.ConnectAsync(host, bport);
                    Post(() =>
                    {
                        ConnectedDeviceName = SelectedId is not null
                            ? Devices.FirstOrDefault(d => d.Id == SelectedId)?.DisplayName ?? host
                            : host;
                    });
                }
                catch (Exception ex)
                {
                    Post(() =>
                    {
                        ErrorMessage = ex.Message;
                        Phase = PhaseKind.Error;
                    });
                }
            });
            return;
        }

        if (IsConnecting || IsStreaming) return;
        Notice = "";
        if (_ctx != IntPtr.Zero) CleanupConnection(); // never let a leftover session block reconnecting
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
                    if (_ctx == c) _ctx = IntPtr.Zero;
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
        if (BridgeMode)
        {
            _ = _bridge.DisconnectAsync();
            Phase = PhaseKind.Idle;
            return;
        }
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
                _ => new WasapiDeviceCapture(new EventLoopbackCapture(),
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
        return new WasapiDeviceCapture(new WasapiCapture(device, true),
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
        int value = (int)Math.Round(VolumeValue);
        if (BridgeMode)
        {
            _ = _bridge.SetVolumeAsync(value);
            return;
        }
        var c = _ctx;
        if (c == IntPtr.Zero) return;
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
        if (BridgeMode)
        {
            _ = _bridge.SetLatencyAsync(LatencyAuto, (int)LatencyMs);
            return;
        }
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
        if (BridgeMode)
        {
            if (!LatencyAuto)
                LatencyMs = Math.Max(32, LatencyNowMs > 0 ? LatencyNowMs : LatencyMs);
            ApplyLatency();
            return;
        }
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
