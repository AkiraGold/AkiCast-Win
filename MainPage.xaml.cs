using System.Runtime.InteropServices;
using Windows.Foundation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AkiCastWin;

public sealed partial class MainPage : Page
{
    private readonly Poller _poller = ((App)Application.Current).SharedPoller;
    private bool _ready;
    private bool _suppressVolume;
    private bool _suppressFixed;
    private bool _suppressSelection;
    private bool _suppressFormat;

    private static readonly SolidColorBrush GrayBrush = new(Microsoft.UI.Colors.Gray);
    private static readonly SolidColorBrush OrangeBrush = new(Microsoft.UI.Colors.Orange);
    private static readonly SolidColorBrush GreenBrush = new(Microsoft.UI.Colors.Green);
    private static readonly SolidColorBrush RedBrush = new(Microsoft.UI.Colors.Red);

    public MainPage()
    {
        InitializeComponent();
        _poller.PropertyChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateUI);
        StreamExpander.Expanding += (_, _) => DispatcherQueue.TryEnqueue(() => ((App)Application.Current).RefitPopup());
        StreamExpander.Collapsed += (_, _) => DispatcherQueue.TryEnqueue(() => ((App)Application.Current).RefitPopup());
        BridgeDevicesExpander.Expanding += (_, _) => _ = _poller.RefreshBridgeDevicesAsync();
        BridgeDevicesExpander.Collapsed += (_, _) => DispatcherQueue.TryEnqueue(() => ((App)Application.Current).RefitPopup());
        DeviceList.ItemsSource = _poller.Devices;
        LibVersionText.Text = $"AkiCast Win v{App.Version}\nAkiCast-lib v{_poller.LibVersion}";
        AppLog.Write($"app version={App.Version} lib={_poller.LibVersion}");
        UpdateUI();
        _ = _poller.RefreshPickersAsync();
        _poller.StartBridgeWatcher();
        _ready = true;
        _ = SafeDiscover();
    }

    private async Task SafeDiscover()
    {
        try { await _poller.DiscoverAsync(); }
        catch { }
    }

    public double MeasurePopupHeight()
    {
        UpdateLayout();
        double widthDip = ((App)Application.Current).ContentWidthDip();
        RootPanel.Measure(new Size(widthDip, double.PositiveInfinity));
        return RootPanel.DesiredSize.Height;
    }

    private void UpdateUI()
    {
        StatusPillText.Text = _poller.ViewStatusText;
        StatusPill.Background = _poller.ViewPhase switch
        {
            PhaseKind.Connecting => OrangeBrush,
            PhaseKind.Streaming => GreenBrush,
            PhaseKind.Error => RedBrush,
            _ => GrayBrush
        };

        bool failed = _poller.ViewPhase == PhaseKind.Error;
        ErrorBar.IsOpen = failed || _poller.Notice.Length > 0;
        ErrorBar.Severity = failed ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
        if (ErrorBar.IsOpen) ErrorBar.Message = failed ? _poller.ErrorMessage : _poller.Notice;

        BridgeBanner.IsOpen = _poller.BridgeMode;
        BridgeBanner.Title = _poller.BridgeBannerText;
        LibVersionText.Text = $"AkiCast Win v{App.Version}\nAkiCast-lib v{_poller.LibVersion}"
            + (_poller.BridgeMode && _poller.BridgeVersion.Length > 0
                ? $"\nAkiCast Bridge v{_poller.BridgeVersion} (lib v{_poller.BridgeLibVersion})"
                : "");
        BridgeButton.Visibility = _poller.BridgeAvailable ? Visibility.Visible : Visibility.Collapsed;
        BridgeButton.Content = _poller.BridgeMode ? "Local" : "Bridge";
        BridgeButton.IsEnabled = !_poller.BridgeBusy;
        bool pairing = _poller.PairPrompt.Length > 0;
        PairPanel.Visibility = pairing ? Visibility.Visible : Visibility.Collapsed;
        PairPromptText.Text = _poller.PairPrompt;
        PairButton.IsEnabled = !_poller.BridgeBusy;
        BridgeDevicesExpander.Visibility = _poller.BridgeMode ? Visibility.Visible : Visibility.Collapsed;
        if (!_poller.BridgeMode) BridgeDevicesExpander.IsExpanded = false;
        bool hasCode = _poller.NewDeviceCode.Length == 6;
        NewDeviceCodePanel.Visibility = hasCode ? Visibility.Visible : Visibility.Collapsed;
        AddBridgeDeviceButton.Visibility = hasCode ? Visibility.Collapsed : Visibility.Visible;
        if (hasCode) NewDeviceCodeText.Text = _poller.NewDeviceCode.Insert(3, " ");
        LocalSourcesPanel.Visibility = _poller.BridgeMode ? Visibility.Collapsed : Visibility.Visible;
        BridgeSourcesPanel.Visibility = _poller.BridgeMode ? Visibility.Visible : Visibility.Collapsed;
        BridgeSourcesEmptyText.Visibility = _poller.BridgeSources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddBridgeSourceButton.Visibility = _poller.CanAddBridgeSource ? Visibility.Visible : Visibility.Collapsed;
        LatencyBreakdownText.Text =
            $"{_poller.LatencyNowMs} receiver buffer + ~{_poller.LatencyOwnMs} ms from {(_poller.BridgeMode ? "the Bridge" : "this PC")}";

        bool streaming = _poller.ViewStreaming;
        bool connecting = _poller.ViewConnecting;
        ConnectButton.Content = connecting ? "Abort" : "Connect";
        ConnectButton.IsEnabled = connecting
            || !string.IsNullOrWhiteSpace(_poller.ManualHost);
        ConnectButton.Style = connecting ? null : this.Resources["AccentButtonStyle"] as Style;
        DisconnectedPanel.Visibility = streaming ? Visibility.Collapsed : Visibility.Visible;
        ConnectedNameText.Text = _poller.ViewDeviceName;
        LocalSessionText.Text = _poller.LocalSessionText;
        LocalSessionText.Visibility = LocalSessionText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        BridgeSessionText.Text = _poller.BridgeSessionText;
        BridgeSessionText.Visibility = BridgeSessionText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        DiscoverButton.IsEnabled = !_poller.Discovering && !streaming && !connecting;
        DiscoverProgress.IsActive = _poller.Discovering;

        bool controlsEnabled = !streaming && !connecting;
        DeviceList.IsEnabled = controlsEnabled;
        HostBox.IsEnabled = controlsEnabled;
        PortBox.IsEnabled = controlsEnabled;
        if (HostBox.Text != _poller.ManualHost) HostBox.Text = _poller.ManualHost;
        if (PortBox.Text != _poller.ManualPort) PortBox.Text = _poller.ManualPort;

        RateBox.IsEnabled = BitsBox.IsEnabled = !connecting;
        _suppressFormat = true;
        RateBox.SelectedIndex = _poller.StreamRate == 48000 ? 1 : 0;
        BitsBox.SelectedIndex = _poller.StreamBits == 24 ? 1 : 0;
        _suppressFormat = false;

        EmptyPanel.Visibility = _poller.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = _poller.Discovering ? "Listening for AirPlay receivers…" : "No AirPlay receivers found";

        if (!_suppressSelection)
        {
            var selected = DeviceList.SelectedItem as DeviceInfo;
            if (selected?.Id != _poller.SelectedId)
            {
                _suppressSelection = true;
                DeviceList.SelectedItem = _poller.Devices.FirstOrDefault(d => d.Id == _poller.SelectedId);
                _suppressSelection = false;
            }
        }

        StreamingPanel.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
        if (!streaming) return;

        HeroLatencyText.Text = _poller.LatencyEstimateMs.ToString();
        ReceiverVolumePanel.Visibility = _poller.VolumeReported >= 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_poller.VolumeReported >= 0) ReceiverVolumeText.Text = _poller.VolumeReported.ToString();

        VolumeValueText.Text = $"{(int)Math.Round(_poller.VolumeValue)}%";
        if (!_suppressVolume && Math.Abs(VolumeSlider.Value - _poller.VolumeValue) > 0.01)
        {
            _suppressVolume = true;
            VolumeSlider.Value = _poller.VolumeValue;
            _suppressVolume = false;
        }

        int latencyIndex = _poller.LatencyAuto ? 0 : 1;
        if (LatencyModes.SelectedIndex != latencyIndex) LatencyModes.SelectedIndex = latencyIndex;

        FixedPanel.Visibility = _poller.LatencyAuto ? Visibility.Collapsed : Visibility.Visible;
        FixedValueText.Text = $"{(int)Math.Round(_poller.LatencyMs)} ms";
        if (!_suppressFixed && Math.Abs(FixedSlider.Value - _poller.LatencyMs) > 0.01)
        {
            _suppressFixed = true;
            FixedSlider.Value = _poller.LatencyMs;
            _suppressFixed = false;
        }


        StatUnderrunsText.Text = _poller.StatUnderruns.ToString();
        StatDroppedText.Text = _poller.StatDropped.ToString();
        StatBufferedText.Text = $"{_poller.StatQueued} frames";
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (DeviceList.SelectedItem is DeviceInfo device) _poller.SelectById(device.Id);
    }

    private void DiscoverButton_Click(object sender, RoutedEventArgs e) => _ = SafeDiscover();

    private async void BridgeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_poller.BridgeMode) _poller.ExitBridgeMode();
        else await _poller.EnterBridgeModeAsync();
        UpdateUI();
        ((App)Application.Current).RefitPopup();
    }

    private async void PairButton_Click(object sender, RoutedEventArgs e) => await SubmitPairCodeAsync();

    private async void PairCodeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) await SubmitPairCodeAsync();
    }

    private async Task SubmitPairCodeAsync()
    {
        await _poller.SubmitPairCodeAsync(PairCodeBox.Text);
        PairCodeBox.Text = "";
    }

    private void PairCancelButton_Click(object sender, RoutedEventArgs e)
    {
        PairCodeBox.Text = "";
        _poller.CancelPairing();
    }

    private async void AddBridgeDeviceButton_Click(object sender, RoutedEventArgs e) => await _poller.AddBridgeDeviceAsync();

    private async void RemoveBridgeDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BridgeDevice device }) await _poller.RemoveBridgeDeviceAsync(device);
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_poller.ViewConnecting) _poller.Disconnect();
        else _poller.Connect();
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e) => _poller.Disconnect();

    private void AddSourceButton_Click(object sender, RoutedEventArgs e) => _poller.AddSource();

    private void AddBridgeSourceButton_Click(object sender, RoutedEventArgs e) => _poller.AddBridgeSource();

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AudioSourceEntry entry }) _poller.RemoveSource(entry);
    }

    private void RemoveBridgeSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BridgeSourceEntry entry }) _poller.RemoveBridgeSource(entry);
    }

    private void GainSlider_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e) => _poller.PersistState();

    private void HostBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (HostBox.Text != _poller.ManualHost) _poller.ManualHost = HostBox.Text;
    }

    private void PortBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (PortBox.Text != _poller.ManualPort) _poller.ManualPort = PortBox.Text;
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_ready) return;
        VolumeValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        if (_suppressVolume) return;
        _poller.VolumeValue = e.NewValue;
        _poller.ApplyVolume();
    }

    private void VolumeSlider_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (!_suppressVolume) _poller.ApplyVolume();
    }

    private void LatencyModes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        int index = LatencyModes.SelectedIndex;
        if (index < 0) return;
        bool auto = index == 0;
        if (auto == _poller.LatencyAuto) return;
        _poller.LatencyAuto = auto;
        _poller.LatencyModeChanged();
        UpdateUI();
    }

    private async void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _suppressFormat) return;
        await _poller.SetFormatAsync(RateBox.SelectedIndex == 1 ? 48000 : 44100, BitsBox.SelectedIndex == 1 ? 24 : 16);
        UpdateUI(); // a refused change must not stay on show
    }

    private void FixedSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_ready) return;
        FixedValueText.Text = $"{(int)Math.Round(e.NewValue)} ms";
        if (_suppressFixed) return;
        _poller.LatencyMs = e.NewValue;
        _poller.ApplyLatency();
    }

    private void FixedSlider_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (!_suppressFixed) _poller.ApplyLatency();
    }

    private void QuitButton_Click(object sender, RoutedEventArgs e)
    {
        ((App)Application.Current).ExitApp();
    }
}
