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
                OnPropertyChanged(nameof(IsStreaming));
                OnPropertyChanged(nameof(IsConnecting));
            }
        }
    }

    private static string PhaseText(PhaseKind p) => p switch
    {
        PhaseKind.Connecting => "Connecting",
        PhaseKind.Streaming => "Streaming",
        PhaseKind.Error => "Error",
        _ => "Idle"
    };

    public bool IsStreaming => Phase == PhaseKind.Streaming;
    public bool IsConnecting => Phase == PhaseKind.Connecting;

    private PhaseKind _bridgePhase = PhaseKind.Idle;
    public PhaseKind BridgePhase { get => _bridgePhase; private set => SetProperty(ref _bridgePhase, value); }
    public bool BridgeStreaming => BridgePhase == PhaseKind.Streaming;
    public bool BridgeConnecting => BridgePhase == PhaseKind.Connecting;

    private string _bridgeDeviceName = "";
    public string BridgeDeviceName { get => _bridgeDeviceName; private set => SetProperty(ref _bridgeDeviceName, value); }

    /* The session the window shows: the Bridge's in Bridge mode, this PC's otherwise. */
    public PhaseKind ViewPhase => BridgeMode ? BridgePhase : Phase;
    public bool ViewStreaming => ViewPhase == PhaseKind.Streaming;
    public bool ViewConnecting => ViewPhase == PhaseKind.Connecting;
    public string ViewStatusText => PhaseText(ViewPhase);
    public string ViewDeviceName => BridgeMode ? BridgeDeviceName : ConnectedDeviceName;

    /* Both sessions are listed whatever view is shown, so a stream is never hidden by the other one. */
    public string LocalSessionText => IsStreaming || IsConnecting ? SessionLine("This PC", Phase, ConnectedDeviceName) : "";
    public string BridgeSessionText => BridgeStreaming || BridgeConnecting ? SessionLine("Bridge", BridgePhase, BridgeDeviceName) : "";
    private static string SessionLine(string who, PhaseKind phase, string device) => $"{who} · {PhaseText(phase)} · {device}";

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

    /* Stream format on show: this PC's choice, or the Bridge's while controlling it. */
    private int _streamRate = 44100;
    public int StreamRate { get => _streamRate; private set => SetProperty(ref _streamRate, value); }

    private int _streamBits = 16;
    public int StreamBits { get => _streamBits; private set => SetProperty(ref _streamBits, value); }

    private int _localRate = 44100;
    private int _localBits = 16;
    private string _sessionHost = ""; // receiver the local session was opened to
    private ushort _sessionPort;
    private string _bridgeHost = ""; // receiver the Bridge last reported
    private ushort _bridgePort;
    /* What the window showed for this PC, kept while Bridge mode replaces it. */
    private sealed record LocalView(List<DeviceInfo> Devices, string? SelectedId, string Host, string Port,
        double Volume, bool LatencyAuto, double LatencyMs);
    private LocalView? _localView;
    private int _sessionRate = 44100; // rate the current local session was opened with
    private bool _bridgeFormatPending;

    private static bool IsValidFormat(int rate, int bits) => rate is 44100 or 48000 && bits is 16 or 24;

    /// <summary>The format is fixed for a session, so changing it mid-stream reconnects.</summary>
    public async Task SetFormatAsync(int rate, int bits)
    {
        if (!IsValidFormat(rate, bits) || (rate == StreamRate && bits == StreamBits) || ViewConnecting) return;
        if (BridgeMode)
        {
            if (_bridgeFormatPending) return;
            _bridgeFormatPending = true; // a poll answered meanwhile still carries the old format
            (int oldRate, int oldBits) = (StreamRate, StreamBits);
            (StreamRate, StreamBits) = (rate, bits);
            try
            {
                await _bridge.SetFormatAsync(rate, bits);
            }
            catch (Exception ex)
            {
                AppLog.Write($"bridge format failed: {ex.Message}");
                if (!BridgeMode) return; // already back on this PC, which shows its own format
                (StreamRate, StreamBits) = (oldRate, oldBits);
                Notice = "The Bridge couldn't change the audio format.";
            }
            finally
            {
                _bridgeFormatPending = false;
            }
            return;
        }
        (_localRate, _localBits) = (rate, bits);
        (StreamRate, StreamBits) = (rate, bits);
        SaveState();
        AppLog.Write($"format {rate} Hz / {bits}-bit");
        if (!IsStreaming) return;
        Disconnect();
        Connect();
    }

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
        public int StreamRate { get; set; } = 44100;
        public int StreamBits { get; set; } = 16;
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

    /* Last Bridge seen; kept while it is down so it can be probed. FoundBridge is set only while it answers. */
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
    public string BridgeVersion { get => _bridgeVersion; private set => SetProperty(ref _bridgeVersion, value); }

    private string _bridgeLibVersion = "";
    public string BridgeLibVersion { get => _bridgeLibVersion; private set => SetProperty(ref _bridgeLibVersion, value); }

    public string BridgeBannerText =>
        string.IsNullOrEmpty(BridgeName) ? "Controlling Bridge" : $"Controlling Bridge · {BridgeName}";

    public ObservableCollection<BridgeSourceInfo> BridgeSources { get; } = new();
    public ObservableCollection<BridgeSourceEntry> BridgeSourceEntries { get; } = new();

    public bool CanAddBridgeSource => BridgeSourceEntries.Count < BridgeSources.Count;

    private string _pairPrompt = "";
    public string PairPrompt { get => _pairPrompt; private set => SetProperty(ref _pairPrompt, value); }

    private string _newDeviceCode = "";
    public string NewDeviceCode { get => _newDeviceCode; private set => SetProperty(ref _newDeviceCode, value); }

    public ObservableCollection<BridgeDevice> BridgeDevices { get; } = new();

    /* Counts changes to the inputs when made and when delivered: a status from in between is already outdated. */
    private volatile int _bridgeInputEdits;
    private bool _showingBridgeInputs; // entries are being filled from a status, not edited

    private bool _loadingState;

    private void LoadState()
    {
        _loadingState = true;
        try
        {
            if (!File.Exists(StatePath)) return;
            var text = File.ReadAllText(StatePath);
            var state = JsonSerializer.Deserialize<PersistedState>(text);
            if (state is null) return;
            if (IsValidFormat(state.StreamRate, state.StreamBits))
            {
                (_localRate, _localBits) = (state.StreamRate, state.StreamBits);
                (StreamRate, StreamBits) = (_localRate, _localBits);
            }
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
                    Name = string.IsNullOrEmpty(state.BridgeName) ? BridgeInfo.DefaultName : state.BridgeName
                };
                BridgeName = _knownBridge.Name;
                _bridge.BaseUrl = _knownBridge.Endpoint;
                _bridge.Token = state.BridgeToken;
            }
        }
        catch
        {
            // Corrupt or unreadable state: start clean rather than crash.
        }
        finally
        {
            _loadingState = false;
        }
    }

    private void SaveState()
    {
        if (_loadingState) return; // filling Sources raises change events; half the state is not read yet
        try
        {
            var state = new PersistedState
            {
                Devices = _localView?.Devices ?? Devices.ToList(),
                SelectedId = _localView is null ? SelectedId : _localView.SelectedId,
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
                StreamRate = _localRate,
                StreamBits = _localBits
            };
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath + ".tmp", JsonSerializer.Serialize(state));
            File.Move(StatePath + ".tmp", StatePath, true); // never leaves a half-written file
        }
        catch
        {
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
                    if (!BridgeMode) { RestartDiscovery(); return; }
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
        }
        finally
        {
            gc.Free();
            _discoverFn = null;
        }

        Post(() =>
        {
            if (BridgeMode) { RestartDiscovery(); return; }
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

    /* The view was switched while a search ran: its results belong to the other view's list. */
    private void RestartDiscovery()
    {
        Discovering = false;
        _ = DiscoverAsync();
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
                            if (_bridgePollCts is null) StartBridgePolling();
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
                PairPrompt = await _bridge.PairAsync(""); // a Bridge with open pairing needs no code
                if (PairPrompt.Length > 0) return;
                SaveState();
                (st, _) = await _bridge.FetchStatusAsync();
            }
            if (st is null)
            {
                Notice = $"{BridgeLabel(target)} rejected the request.";
                return;
            }
            var sources = await _bridge.GetSourcesAsync();

            _localView = new LocalView(Devices.ToList(), SelectedId, ManualHost, ManualPort, VolumeValue, LatencyAuto, LatencyMs);
            BridgeMode = true;
            BridgeName = st.BridgeName;
            BridgeSources.Clear();
            foreach (var s in sources) BridgeSources.Add(s);
            RebuildBridgeSourceEntries(st.Inputs);
            ErrorMessage = "";
            ApplyBridgeStatus(st, _bridgeInputEdits);
            if (_bridgePollCts is null) StartBridgePolling();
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

    public async Task SubmitPairCodeAsync(string code)
    {
        code = code.Replace(" ", "");
        if (code.Length == 0 || BridgeBusy) return;
        BridgeBusy = true;
        try
        {
            PairPrompt = await _bridge.PairAsync(code);
            if (PairPrompt.Length > 0) return;
            SaveState(); // the Bridge hands out a token only once
            AppLog.Write("bridge paired");
        }
        catch (Exception ex)
        {
            AppLog.Write($"bridge pairing failed: {ex.Message}");
            PairPrompt = $"Pairing failed: {ex.Message}";
            return;
        }
        finally
        {
            BridgeBusy = false;
        }
        await EnterBridgeModeAsync();
    }

    public void CancelPairing() => PairPrompt = "";

    public async Task RefreshBridgeDevicesAsync()
    {
        try { ShowBridgeDevices(await _bridge.GetDevicesAsync()); }
        catch (Exception ex) { Notice = ex.Message; }
    }

    private void ShowBridgeDevices(List<BridgeDevice> devices)
    {
        BridgeDevices.Clear();
        foreach (var d in devices) BridgeDevices.Add(d);
        OnPropertyChanged(nameof(BridgeDevices));
    }

    public async Task AddBridgeDeviceAsync()
    {
        try
        {
            var before = (await _bridge.GetDevicesAsync()).Select(d => d.Id).ToHashSet();
            var (code, seconds) = await _bridge.NewPairCodeAsync();
            NewDeviceCode = code;
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until && NewDeviceCode == code)
            {
                await Task.Delay(2000);
                var now = await _bridge.GetDevicesAsync();
                if (now.All(d => before.Contains(d.Id))) continue;
                ShowBridgeDevices(now);
                break;
            }
            if (NewDeviceCode == code) NewDeviceCode = "";
        }
        catch (Exception ex)
        {
            NewDeviceCode = "";
            Notice = ex.Message;
        }
    }

    public async Task RemoveBridgeDeviceAsync(BridgeDevice device)
    {
        try
        {
            await _bridge.RemoveDeviceAsync(device.Id);
            if (device.Current) ForgetBridge("");
            else await RefreshBridgeDevicesAsync();
        }
        catch (Exception ex)
        {
            Notice = ex.Message;
        }
    }

    /* Our token no longer works: removed here, or from another app. */
    private void ForgetBridge(string notice)
    {
        if (string.IsNullOrEmpty(_bridge.Token)) return;
        _bridge.Token = null;
        NewDeviceCode = "";
        BridgePhase = PhaseKind.Idle;
        if (BridgeMode) ExitBridgeMode();
        else SaveState();
        Notice = notice;
        AppLog.Write("bridge unpaired");
    }

    private static string BridgeLabel(BridgeInfo info) =>
        string.IsNullOrEmpty(info.Name) || info.Name == BridgeInfo.DefaultName ? "The Bridge" : info.Name;

    /// <summary>Back to this PC. The Bridge keeps playing.</summary>
    public void ExitBridgeMode()
    {
        BridgeMode = false;
        BridgeVersion = "";
        BridgeLibVersion = "";
        (StreamRate, StreamBits) = (_localRate, _localBits);
        if (_localView is { } local)
        {
            _localView = null;
            Devices.Clear();
            foreach (var device in local.Devices) Devices.Add(device);
            SelectedId = local.SelectedId;
            (ManualHost, ManualPort) = (local.Host, local.Port);
            (VolumeValue, LatencyAuto, LatencyMs) = (local.Volume, local.LatencyAuto, local.LatencyMs);
        }
        var c = _ctx;
        if (IsStreaming && c != IntPtr.Zero)
        {
            int volume = Lib.akicast_get_volume(c); // the HomePod's own buttons may have moved it meanwhile
            if (volume >= 0) VolumeValue = volume;
            _ = Task.Run(() => TickStats(c));
        }
        Notice = "";
        SaveState();
        _ = DiscoverAsync();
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
                    BridgeStatusDto? st = null;
                    int inputEdits = _bridgeInputEdits;
                    var token = _bridge.Token;
                    if (!string.IsNullOrEmpty(token))
                    {
                        bool rejected = false;
                        try { (st, rejected) = await _bridge.FetchStatusAsync(); }
                        catch { }
                        if (rejected)
                            Post(() => { if (_bridge.Token == token) ForgetBridge("This PC is no longer paired with the Bridge."); });
                    }
                    if (st is not null)
                    {
                        bool recovered = failures >= 3;
                        failures = 0;
                        Post(() =>
                        {
                            if (recovered && BridgeMode) Notice = "";
                            ApplyBridgeStatus(st, inputEdits);
                        });
                    }
                    else if (++failures == 3)
                    {
                        Post(() =>
                        {
                            BridgePhase = PhaseKind.Idle;
                            if (BridgeMode) Notice = "Lost contact with the Bridge. Press Local to go back to this PC.";
                        });
                    }
                }
                catch { }
                try { await Task.Delay(BridgeMode ? 500 : 2000, ct); }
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

    private void ApplyBridgeStatus(BridgeStatusDto? st, int inputEdits)
    {
        if (st is null) return;
        BridgePhase = st.Phase switch
        {
            "connecting" => PhaseKind.Connecting,
            "streaming" => PhaseKind.Streaming,
            "error" => PhaseKind.Error,
            _ => PhaseKind.Idle
        };
        BridgeDeviceName = string.IsNullOrEmpty(st.ReceiverName) ? st.ReceiverHost : st.ReceiverName;
        if (!string.IsNullOrEmpty(st.ReceiverHost)) (_bridgeHost, _bridgePort) = (st.ReceiverHost, (ushort)st.ReceiverPort);
        BridgeName = st.BridgeName;
        BridgeVersion = st.Version;
        BridgeLibVersion = st.LibVersion;
        if (!BridgeMode) return; // the rest only describes the view
        VolumeValue = st.Volume;
        VolumeReported = st.VolumeReported;
        LatencyAuto = st.LatencyAuto;
        LatencyMs = st.LatencyMs;
        LatencyNowMs = (uint)st.LatencyNowMs;
        if (!_bridgeFormatPending)
            (StreamRate, StreamBits) = (st.SampleRate, st.Bits);
        LatencyOwnMs = st.CaptureMs + st.Queued * 1000u / (uint)st.SampleRate;
        StatUnderruns = st.Underruns;
        StatDropped = st.Dropped;
        StatQueued = st.Queued;
        if (inputEdits == _bridgeInputEdits) ShowBridgeInputs(st.Inputs);
        if (BridgePhase == PhaseKind.Error && !string.IsNullOrEmpty(st.Error))
            ErrorMessage = st.Error;
        if ((BridgeStreaming || BridgeConnecting) && !string.IsNullOrEmpty(st.ReceiverHost))
        {
            ManualHost = st.ReceiverHost;
            ManualPort = st.ReceiverPort.ToString();
        }
    }

    public void AddBridgeSource()
    {
        var unused = BridgeSources.FirstOrDefault(s => BridgeSourceEntries.All(e => e.SourceId != s.Id));
        if (!BridgeMode || unused is null) return;
        _ = ChangeBridgeInputsAsync(() => _bridge.SetInputAsync(unused.Id, 100, true));
    }

    public void RemoveBridgeSource(BridgeSourceEntry entry) =>
        _ = ChangeBridgeInputsAsync(() => _bridge.RemoveInputAsync(entry.BridgeId));

    private async Task ChangeBridgeInputsAsync(Func<Task> change)
    {
        _bridgeInputEdits++;
        try
        {
            await change();
            var (st, _) = await _bridge.FetchStatusAsync();
            _bridgeInputEdits++;
            if (st is not null && BridgeMode) ShowBridgeInputs(st.Inputs);
        }
        catch (Exception ex)
        {
            _bridgeInputEdits++;
            Notice = ex.Message;
        }
    }

    private void ShowBridgeInputs(List<BridgeInputDto> inputs)
    {
        if (BridgeSourceEntries.Any(e => e.Sending)) return;
        if (!inputs.Select(i => i.Id).SequenceEqual(BridgeSourceEntries.Select(e => e.SourceId)))
        {
            RebuildBridgeSourceEntries(inputs);
            return;
        }
        _showingBridgeInputs = true;
        foreach (var (input, entry) in inputs.Zip(BridgeSourceEntries))
        {
            entry.Enabled = input.Enabled;
            if ((int)Math.Round(entry.GainPercent) != input.Gain) entry.GainPercent = input.Gain;
        }
        _showingBridgeInputs = false;
    }

    private void RebuildBridgeSourceEntries(List<BridgeInputDto> inputs)
    {
        foreach (var e in BridgeSourceEntries)
            e.PropertyChanged -= OnBridgeEntryChanged;
        BridgeSourceEntries.Clear();
        foreach (var input in inputs)
        {
            var entry = new BridgeSourceEntry
            {
                BridgeId = input.Id,
                SourceId = input.Id,
                Enabled = input.Enabled,
                GainPercent = input.Gain
            };
            // An input can be in the mix only once, so the ones other entries use are left out.
            foreach (var s in BridgeSources.Where(s => s.Id == input.Id || inputs.All(i => i.Id != s.Id)))
                entry.PickerItems.Add(new SourceOption { Id = s.Id, Label = s.Label });
            if (entry.PickerItems.All(o => o.Id != input.Id))
                entry.PickerItems.Insert(0, new SourceOption { Id = input.Id, Label = $"{input.Id} (not connected)" });
            entry.SelectedOption = entry.PickerItems.First(o => o.Id == input.Id);
            entry.PropertyChanged += OnBridgeEntryChanged;
            BridgeSourceEntries.Add(entry);
        }
        OnPropertyChanged(nameof(CanAddBridgeSource));
    }

    private void OnBridgeEntryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_showingBridgeInputs || sender is not BridgeSourceEntry entry) return;
        if (e.PropertyName is nameof(BridgeSourceEntry.SourceId) or nameof(BridgeSourceEntry.Enabled)
            or nameof(BridgeSourceEntry.GainPercent))
            _ = SendBridgeEntryAsync(entry);
    }

    /* One request per entry at a time, always with the newest values, so dragging a slider cannot arrive out of order. */
    private async Task SendBridgeEntryAsync(BridgeSourceEntry entry)
    {
        _bridgeInputEdits++;
        entry.Changed = true;
        if (entry.Sending) return;
        entry.Sending = true;
        bool replaced = false;
        try
        {
            while (entry.Changed)
            {
                entry.Changed = false;
                var id = entry.SourceId;
                var old = entry.BridgeId == id ? "" : entry.BridgeId;
                await _bridge.SetInputAsync(id, (int)Math.Round(entry.GainPercent), entry.Enabled, old);
                entry.BridgeId = id;
                replaced |= old.Length > 0;
            }
        }
        catch (Exception ex)
        {
            entry.Changed = false;
            Notice = ex.Message;
            replaced = true;
        }
        finally
        {
            entry.Sending = false;
            _bridgeInputEdits++;
        }
        if (replaced) await ChangeBridgeInputsAsync(() => Task.CompletedTask); // the other entries' choices changed too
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
            if (BridgeConnecting || BridgeStreaming) return;
            ushort bport = ushort.TryParse(ManualPort, out var bp) ? bp : (ushort)7000;
            // A receiver takes one sender, so a local stream to this same receiver must end first.
            if (_ctx != IntPtr.Zero && _sessionHost == host && _sessionPort == bport)
            {
                ++_connectGen;
                CleanupConnection();
                Phase = PhaseKind.Idle;
            }
            BridgePhase = PhaseKind.Connecting;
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
                        BridgeDeviceName = SelectedId is not null
                            ? Devices.FirstOrDefault(d => d.Id == SelectedId)?.DisplayName ?? host
                            : host;
                    });
                }
                catch (Exception ex)
                {
                    Post(() =>
                    {
                        ErrorMessage = ex.Message;
                        BridgePhase = PhaseKind.Error;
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
        (_sessionHost, _sessionPort) = (host, port);
        if (BridgeStreaming && _bridgeHost == host && _bridgePort == port) _ = _bridge.DisconnectAsync();
        ConnectedDeviceName = Devices.FirstOrDefault(d => d.Id == SelectedId)?.DisplayName ?? host;
        Phase = PhaseKind.Connecting;
        ErrorMessage = "";
        bool useAuto = LatencyAuto;
        uint fixedMs = (uint)LatencyMs;
        int rate = _sessionRate = _localRate;
        int bits = _localBits;
        int gen = ++_connectGen;
        _connectInFlightGen = gen;

        Task.Run(() =>
        {
            Lib.akicast_config_init(out var cfg);
            cfg.SampleRate = (uint)rate;
            cfg.Channels = 2;
            cfg.BitsPerSample = (ushort)bits;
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
            AppLog.Write($"connect finished gen={gen} rc={rc} format={rate}/{bits}");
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
                    int v = Lib.akicast_get_volume(c);
                    if (v >= 0 && !BridgeMode) VolumeValue = v;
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
            BridgePhase = PhaseKind.Idle;
            return;
        }
        ++_connectGen;
        CleanupConnection();
        Phase = PhaseKind.Idle;
    }

    /// <summary>Quit: ends this PC's stream only. A Bridge stream keeps playing.</summary>
    public void Shutdown()
    {
        ++_connectGen;
        CleanupConnection();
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
        // A new context can get the address of the one just destroyed, so the pointer alone is not enough.
        int gen = Volatile.Read(ref _connectGen);
        Post(() =>
        {
            if (gen != _connectGen || ctx != _ctx) return;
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
        _mixer = new MixerFeeder(() => _mixerSnapshot, PushPcm, _mixerWake, _sessionRate);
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
                _ => new WasapiDeviceCapture(new EventLoopbackCapture(), _sessionRate,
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
        return new WasapiDeviceCapture(new WasapiCapture(device, true), _sessionRate,
            samples => OnSamples(entry, samples),
            msg => OnWorkerError(entry, msg));
    }

    private ISourceWorker CreateAppWorker(AudioSourceEntry entry)
    {
        if (!uint.TryParse(entry.TargetId, out uint pid) || pid == 0)
        {
            throw new InvalidOperationException($"invalid app pid: {entry.TargetId}");
        }
        return new ProcessLoopbackCapture(pid, _sessionRate,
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

    private void PushPcm(float[] samples, int frames)
    {
        var c = _ctx;
        if (c == IntPtr.Zero || frames <= 0) return;
        int rc = Lib.akicast_push_f32_rate(c, samples, (UIntPtr)frames, (uint)_sessionRate);
        if (rc < 0) AppLog.Write($"push rc={rc} frames={frames}");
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
                AppLog.Write($"stats accepted={st.FramesAccepted} underruns={st.Underruns} dropped={st.FramesDropped} queued={st.QueuedFrames} vol={vol} lat={lat} pushed={_pcmFramesPushed}");
            if (BridgeMode) return; // the window shows the Bridge's numbers
            if (ok == 0)
            {
                StatUnderruns = st.Underruns;
                StatDropped = st.FramesDropped;
                StatQueued = st.QueuedFrames;
                LatencyOwnMs = OwnBaseMs + st.QueuedFrames * 1000u / (uint)_sessionRate;
            }
            LatencyNowMs = lat;
            VolumeReported = vol;
        });
    }
}

internal sealed class MixerFeeder
{
    private const int MaxFloats = 8192;

    private readonly Func<IReadOnlyList<AudioSourceEntry>> _sources;
    private readonly Action<float[], int> _push;
    private readonly int _rate;
    private readonly AutoResetEvent _wake;
    private Thread? _thread;
    private volatile bool _stop;

    public MixerFeeder(Func<IReadOnlyList<AudioSourceEntry>> sources, Action<float[], int> push, AutoResetEvent wake,
        int rate)
    {
        _sources = sources;
        _push = push;
        _wake = wake;
        _rate = rate;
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
                long due = (now - clockStart) * _rate / freq - emitted;
                if (due > _rate / 4)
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
                    int n = e.PullClocked(tmp.AsSpan(0, want), _rate * 2 / 50);
                    if (n == 0) continue;
                    any = true;
                    Accumulate(mix, tmp, n, (float)(e.GainPercent / 100.0));
                }
                emitted += want / 2;
                if (any) outFloats = want;
            }

            if (outFloats < 2) continue;
            _push(mix, outFloats / 2); // the library clips and rounds to the stream's bit depth
            Array.Clear(mix, 0, outFloats);
        }
    }

    private static void Accumulate(float[] mix, float[] src, int n, float gain)
    {
        for (int i = 0; i < n; i++) mix[i] += src[i] * gain;
    }
}
