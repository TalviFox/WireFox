using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WireFox.Models;
using WireFox.Services;
using Wpf.Ui.Controls;

namespace WireFox.ViewModels
{
    public class StatusViewModel : ViewModelBase
    {
        private static readonly ImageSource? _greenSource = LoadIconSource("wirefox_green.ico");
        private static readonly ImageSource? _orangeSource = LoadIconSource("wirefox_orange.ico");
        private static readonly ImageSource? _redSource = LoadIconSource("wirefox_red.ico");
        private static readonly ImageSource? _graySource = LoadIconSource("wirefox_gray.ico");
        private static readonly ImageSource? _tealSource = LoadIconSource("wirefox.ico");
        private static readonly ImageSource? _purpleSource = LoadIconSource("wirefox_purple.ico");

        private string _statusText = "Disconnected";
        private SymbolRegular _statusSymbol = SymbolRegular.ShieldDismiss24;
        private ImageSource? _statusImage = _graySource;
        private string _currentNetworkText = "Checking...";
        private string _gatewayInfoText = string.Empty;
        private string _handshakeAgeText = "None";
        private string _sessionCountdownText = string.Empty;
        private string _activeTunnelName = "wg0";
        private string _transferStatsText = "0 B sent, 0 B received";
        private string _endpointText = string.Empty;
        private bool _isTunnelActive;
        private bool _canTrustCurrentNetwork;
        private bool _canUntrustCurrentNetwork;
        private bool _isSessionActive;
        private bool _isMacMismatch;
        private string _macMismatchMessage = string.Empty;
        private bool _isBusy;
        private readonly System.Windows.Threading.Dispatcher _dispatcher;

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public SymbolRegular StatusSymbol
        {
            get => _statusSymbol;
            set => SetProperty(ref _statusSymbol, value);
        }

        public ImageSource? StatusImage
        {
            get => _statusImage;
            set => SetProperty(ref _statusImage, value);
        }

        public string CurrentNetworkText
        {
            get => _currentNetworkText;
            set => SetProperty(ref _currentNetworkText, value);
        }

        public string GatewayInfoText
        {
            get => _gatewayInfoText;
            set => SetProperty(ref _gatewayInfoText, value);
        }

        private string _gatewayValue = string.Empty;
        public string GatewayValue
        {
            get => _gatewayValue;
            set => SetProperty(ref _gatewayValue, value);
        }

        private string _apValue = string.Empty;
        public string ApValue
        {
            get => _apValue;
            set => SetProperty(ref _apValue, value);
        }

        private string _dnsLabel = "DNS:";
        public string DnsLabel
        {
            get => _dnsLabel;
            set => SetProperty(ref _dnsLabel, value);
        }

        private string _dnsValue = string.Empty;
        public string DnsValue
        {
            get => _dnsValue;
            set => SetProperty(ref _dnsValue, value);
        }

        private bool _hasGateway;
        public bool HasGateway
        {
            get => _hasGateway;
            set
            {
                if (SetProperty(ref _hasGateway, value))
                {
                    OnPropertyChanged(nameof(HasConnectionDetails));
                }
            }
        }

        private bool _hasAp;
        public bool HasAp
        {
            get => _hasAp;
            set
            {
                if (SetProperty(ref _hasAp, value))
                {
                    OnPropertyChanged(nameof(HasConnectionDetails));
                }
            }
        }

        private bool _hasDns;
        public bool HasDns
        {
            get => _hasDns;
            set
            {
                if (SetProperty(ref _hasDns, value))
                {
                    OnPropertyChanged(nameof(HasConnectionDetails));
                }
            }
        }

        public bool HasConnectionDetails => _hasGateway || _hasAp || _hasDns;

        public string HandshakeAgeText
        {
            get => _handshakeAgeText;
            set => SetProperty(ref _handshakeAgeText, value);
        }

        public string SessionCountdownText
        {
            get => _sessionCountdownText;
            set => SetProperty(ref _sessionCountdownText, value);
        }

        public string ActiveTunnelName
        {
            get => _activeTunnelName;
            set => SetProperty(ref _activeTunnelName, value);
        }

        public string TransferStatsText
        {
            get => _transferStatsText;
            set => SetProperty(ref _transferStatsText, value);
        }

        public string EndpointText
        {
            get => _endpointText;
            set => SetProperty(ref _endpointText, value);
        }

        public bool IsTunnelActive
        {
            get => _isTunnelActive;
            set
            {
                if (SetProperty(ref _isTunnelActive, value))
                {
                    OnPropertyChanged(nameof(CanPause));
                }
            }
        }

        private string _pauseButtonText = "Pause 15 Mins";
        public string PauseButtonText
        {
            get => _pauseButtonText;
            set => SetProperty(ref _pauseButtonText, value);
        }

        private SymbolRegular _pauseButtonSymbol = SymbolRegular.Pause24;
        public SymbolRegular PauseButtonSymbol
        {
            get => _pauseButtonSymbol;
            set => SetProperty(ref _pauseButtonSymbol, value);
        }

        private ControlAppearance _pauseButtonAppearance = ControlAppearance.Secondary;
        public ControlAppearance PauseButtonAppearance
        {
            get => _pauseButtonAppearance;
            set => SetProperty(ref _pauseButtonAppearance, value);
        }

        private bool _canPauseAction;
        public bool CanPauseAction
        {
            get => _canPauseAction;
            set
            {
                if (SetProperty(ref _canPauseAction, value))
                {
                    OnPropertyChanged(nameof(CanPause));
                }
            }
        }

        private string _pauseButtonToolTip = "Temporarily pause VPN tunnel for 15 minutes";
        public string PauseButtonToolTip
        {
            get => _pauseButtonToolTip;
            set => SetProperty(ref _pauseButtonToolTip, value);
        }

        private string _splitTunnelButtonText = "Split-Tunnel";
        public string SplitTunnelButtonText
        {
            get => _splitTunnelButtonText;
            set => SetProperty(ref _splitTunnelButtonText, value);
        }

        private bool _canSplitTunnel;
        public bool CanSplitTunnel
        {
            get => _canSplitTunnel;
            set => SetProperty(ref _canSplitTunnel, value);
        }

        private string _splitTunnelToolTip = "Route only configured subnets through VPN for 15 mins";
        public string SplitTunnelToolTip
        {
            get => _splitTunnelToolTip;
            set => SetProperty(ref _splitTunnelToolTip, value);
        }

        private string _fullTunnelButtonText = "Restart Tunnel";
        public string FullTunnelButtonText
        {
            get => _fullTunnelButtonText;
            set => SetProperty(ref _fullTunnelButtonText, value);
        }

        private SymbolRegular _fullTunnelButtonSymbol = SymbolRegular.ArrowSync24;
        public SymbolRegular FullTunnelButtonSymbol
        {
            get => _fullTunnelButtonSymbol;
            set => SetProperty(ref _fullTunnelButtonSymbol, value);
        }

        private ControlAppearance _fullTunnelButtonAppearance = ControlAppearance.Secondary;
        public ControlAppearance FullTunnelButtonAppearance
        {
            get => _fullTunnelButtonAppearance;
            set => SetProperty(ref _fullTunnelButtonAppearance, value);
        }

        private bool _canFullTunnelAction;
        public bool CanFullTunnelAction
        {
            get => _canFullTunnelAction;
            set => SetProperty(ref _canFullTunnelAction, value);
        }

        private string _fullTunnelToolTip = "Restart active WireGuard tunnel connection";
        public string FullTunnelToolTip
        {
            get => _fullTunnelToolTip;
            set => SetProperty(ref _fullTunnelToolTip, value);
        }

        public bool CanPause => _canPauseAction;

        public bool CanTrustCurrentNetwork
        {
            get => _canTrustCurrentNetwork;
            set => SetProperty(ref _canTrustCurrentNetwork, value);
        }

        public bool CanUntrustCurrentNetwork
        {
            get => _canUntrustCurrentNetwork;
            set => SetProperty(ref _canUntrustCurrentNetwork, value);
        }

        public bool IsSessionActive
        {
            get => _isSessionActive;
            set => SetProperty(ref _isSessionActive, value);
        }

        public bool IsMacMismatch
        {
            get => _isMacMismatch;
            set => SetProperty(ref _isMacMismatch, value);
        }

        public string MacMismatchMessage
        {
            get => _macMismatchMessage;
            set => SetProperty(ref _macMismatchMessage, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            set => SetProperty(ref _isBusy, value);
        }

        public ICommand ToggleTunnelCommand { get; }
        public ICommand TrustCurrentNetworkCommand { get; }
        public ICommand UntrustCurrentNetworkCommand { get; }
        public ICommand UpdateGatewayMacCommand { get; }
        public ICommand Pause15Command => PauseToggleCommand;
        public ICommand PauseToggleCommand { get; }
        public ICommand SplitTunnel15Command { get; }
        public ICommand RevertFullCommand => FullTunnelActionCommand;
        public ICommand FullTunnelActionCommand { get; }

        public StatusViewModel()
        {
            _dispatcher = System.Windows.Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;

            ToggleTunnelCommand = new RelayCommand(OnToggleTunnelClicked);
            TrustCurrentNetworkCommand = new RelayCommand(OnTrustCurrentNetwork);
            UntrustCurrentNetworkCommand = new RelayCommand(OnUntrustCurrentNetwork);
            UpdateGatewayMacCommand = new RelayCommand(OnUpdateGatewayMac);
            PauseToggleCommand = new RelayCommand(OnPauseToggleClicked);
            SplitTunnel15Command = new RelayCommand(OnSplitTunnelClicked);
            FullTunnelActionCommand = new RelayCommand(OnFullTunnelActionClicked);

            WatchdogService.Instance.StatusChanged += OnStatusChanged;
            WatchdogService.Instance.HandshakeUpdated += OnHandshakeUpdated;
            WatchdogService.Instance.TunnelDetailsUpdated += OnTunnelDetailsUpdated;
            WatchdogService.Instance.SessionTimeRemainingUpdated += OnSessionTimerUpdated;
            NetworkMonitorService.Instance.NetworkSettled += OnNetworkSettled;
            ConfigManager.Instance.ConfigChanged += OnConfigChanged;
            WfpKillSwitchService.Instance.KillSwitchStateChanged += OnKillSwitchStateChanged;

            // Initial UI state
            ActiveTunnelName = ConfigManager.Instance.Config.WireGuardInterface;
            UpdateStatus(WatchdogService.Instance.Status);
            UpdateNetwork(NetworkMonitorService.Instance.CurrentState);
            OnHandshakeUpdated(WatchdogService.Instance.LatestHandshakeUtc);
        }

        private async void OnToggleTunnelClicked()
        {
            if (IsBusy) return;
            IsBusy = true;
            try
            {
                await WatchdogService.Instance.ToggleTunnelManualAsync();
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Error("StatusViewModel", "ToggleTunnel error", ex);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OnStatusChanged(TunnelStatus status)
        {
            _dispatcher.InvokeAsync(() => UpdateStatus(status));
        }

        private void OnKillSwitchStateChanged(bool engaged)
        {
            _dispatcher.InvokeAsync(() => UpdateStatus(WatchdogService.Instance.Status));
        }

        private void UpdateStatus(TunnelStatus status)
        {
            var netState = NetworkMonitorService.Instance.CurrentState;
            if (WfpKillSwitchService.Instance.IsEngaged)
            {
                StatusText = "Kill Switch Active (Traffic Blocked)";
                StatusSymbol = SymbolRegular.ShieldError24;
                StatusImage = _redSource;
                IsTunnelActive = false;
                IsSessionActive = false;
                UpdateQuickActionButtons(status);
                OnPropertyChanged(nameof(IsTunnelActive));
                OnPropertyChanged(nameof(CanPause));
                return;
            }

            switch (status)
            {
                case TunnelStatus.Connected:
                    if (netState.IsEvaluated && !netState.IsConnected)
                    {
                        StatusText = "Tunnel Ready (Offline)";
                        StatusSymbol = SymbolRegular.ShieldCheckmark24;
                        StatusImage = _graySource;
                    }
                    else
                    {
                        StatusText = "Connected";
                        StatusSymbol = SymbolRegular.ShieldCheckmark24;
                        StatusImage = _greenSource;
                    }
                    IsTunnelActive = true;
                    IsSessionActive = false;
                    break;
                case TunnelStatus.Connecting:
                    StatusText = "Connecting...";
                    StatusSymbol = SymbolRegular.ArrowSync24;
                    StatusImage = _orangeSource;
                    IsTunnelActive = false;
                    IsSessionActive = false;
                    break;
                case TunnelStatus.Paused:
                    StatusText = "Paused (15m)";
                    StatusSymbol = SymbolRegular.Pause24;
                    StatusImage = _orangeSource;
                    IsTunnelActive = false;
                    IsSessionActive = true;
                    break;
                case TunnelStatus.SplitTunnel:
                    StatusText = "Split-Tunnel (LAN Only)";
                    StatusSymbol = SymbolRegular.ArrowRouting24;
                    StatusImage = _orangeSource;
                    IsTunnelActive = false;
                    IsSessionActive = true;
                    break;
                case TunnelStatus.Bypassed:
                    StatusText = "Bypassed (Trusted Network)";
                    StatusSymbol = SymbolRegular.Checkmark24;
                    StatusImage = _tealSource; // Classic Teal Shield on Trusted Network
                    IsTunnelActive = false;
                    IsSessionActive = false;
                    break;
                case TunnelStatus.CaptivePortal:
                    StatusText = "Captive Portal (Login Required)";
                    StatusSymbol = SymbolRegular.Globe24;
                    StatusImage = _orangeSource;
                    IsTunnelActive = false;
                    IsSessionActive = false;
                    break;
                case TunnelStatus.Disconnected:
                default:
                    StatusText = "Disconnected";
                    StatusSymbol = SymbolRegular.ShieldDismiss24;
                    IsTunnelActive = false;
                    IsSessionActive = false;
                    if (netState.IsConnected && !netState.IsTrusted)
                    {
                        StatusImage = _redSource; // Problem: Untrusted network with tunnel down
                    }
                    else
                    {
                        StatusImage = _graySource; // Disabled / Offline / Inactive
                    }
                    break;
            }

            UpdateQuickActionButtons(status);

            OnPropertyChanged(nameof(IsTunnelActive));
            OnPropertyChanged(nameof(CanPause));
        }

        private void UpdateQuickActionButtons(TunnelStatus status)
        {
            var config = ConfigManager.Instance.Config;
            string effectiveTunnel = !string.IsNullOrEmpty(ActiveTunnelName) 
                ? ActiveTunnelName 
                : (!string.IsNullOrEmpty(config.WireGuardInterface) ? config.WireGuardInterface : "wg0");
            var profile = config.GetProfile(effectiveTunnel);
            bool hasSplitTunnel = !string.IsNullOrWhiteSpace(profile.SplitTunnelAllowedIPs);

            // --- Button 1: Pause / Resume ---
            if (WfpKillSwitchService.Instance.IsEngaged)
            {
                PauseButtonText = "Disengage Kill Switch";
                PauseButtonSymbol = SymbolRegular.Play24;
                PauseButtonAppearance = ControlAppearance.Primary;
                CanPauseAction = true;
                PauseButtonToolTip = "Disengage ephemeral WFP kill switch and restore normal internet (15m pause)";
            }
            else if (status == TunnelStatus.Paused)
            {
                PauseButtonText = "Resume VPN";
                PauseButtonSymbol = SymbolRegular.Play24;
                PauseButtonAppearance = ControlAppearance.Primary;
                CanPauseAction = true;
                PauseButtonToolTip = "Resume full WireGuard protection immediately";
            }
            else if (status == TunnelStatus.CaptivePortal)
            {
                PauseButtonText = "Connect VPN Now";
                PauseButtonSymbol = SymbolRegular.Play24;
                PauseButtonAppearance = ControlAppearance.Primary;
                CanPauseAction = true;
                PauseButtonToolTip = "Skip captive portal wait and start VPN immediately";
            }
            else if (status == TunnelStatus.Connected || status == TunnelStatus.SplitTunnel)
            {
                PauseButtonText = "Pause 15 Mins";
                PauseButtonSymbol = SymbolRegular.Pause24;
                PauseButtonAppearance = ControlAppearance.Secondary;
                CanPauseAction = true;
                PauseButtonToolTip = "Temporarily pause VPN tunnel for 15 minutes";
            }
            else
            {
                PauseButtonText = "Pause 15 Mins";
                PauseButtonSymbol = SymbolRegular.Pause24;
                PauseButtonAppearance = ControlAppearance.Secondary;
                CanPauseAction = false;
                PauseButtonToolTip = "No active tunnel to pause";
            }

            // --- Button 2: Split-Tunnel ---
            if (!hasSplitTunnel)
            {
                SplitTunnelButtonText = "Split-Tunnel";
                CanSplitTunnel = false;
                SplitTunnelToolTip = "Split-Tunnel is not configured. Add AllowedIPs in Settings to enable.";
            }
            else if (status == TunnelStatus.SplitTunnel)
            {
                SplitTunnelButtonText = "Split-Tunnel Active";
                CanSplitTunnel = false;
                SplitTunnelToolTip = "Split-Tunnel is currently active";
            }
            else if (status == TunnelStatus.Connected)
            {
                SplitTunnelButtonText = "Split-Tunnel";
                CanSplitTunnel = true;
                SplitTunnelToolTip = $"Route only configured subnets ({profile.SplitTunnelAllowedIPs}) through VPN for 15 mins";
            }
            else if (status == TunnelStatus.Paused)
            {
                SplitTunnelButtonText = "Split-Tunnel";
                CanSplitTunnel = false;
                SplitTunnelToolTip = "Tunnel is currently paused. Resume VPN first.";
            }
            else
            {
                SplitTunnelButtonText = "Split-Tunnel";
                CanSplitTunnel = false;
                SplitTunnelToolTip = "Tunnel is not running";
            }

            // --- Button 3: Contextual Full Tunnel / Restart ---
            if (status == TunnelStatus.SplitTunnel)
            {
                FullTunnelButtonText = "Restore Full Tunnel";
                FullTunnelButtonSymbol = SymbolRegular.ArrowCounterclockwise24;
                FullTunnelButtonAppearance = ControlAppearance.Primary;
                CanFullTunnelAction = true;
                FullTunnelToolTip = "Restore full tunnel routing (route all internet traffic through VPN)";
            }
            else if (status == TunnelStatus.Connected)
            {
                FullTunnelButtonText = "Restart Tunnel";
                FullTunnelButtonSymbol = SymbolRegular.ArrowSync24;
                FullTunnelButtonAppearance = ControlAppearance.Secondary;
                CanFullTunnelAction = true;
                FullTunnelToolTip = "Restart active WireGuard tunnel connection and renegotiate keys";
            }
            else if (status == TunnelStatus.Paused)
            {
                FullTunnelButtonText = "Restart Tunnel";
                FullTunnelButtonSymbol = SymbolRegular.ArrowSync24;
                FullTunnelButtonAppearance = ControlAppearance.Secondary;
                CanFullTunnelAction = false;
                FullTunnelToolTip = "Tunnel is currently paused. Use Resume VPN to reconnect.";
            }
            else
            {
                FullTunnelButtonText = "Restart Tunnel";
                FullTunnelButtonSymbol = SymbolRegular.ArrowSync24;
                FullTunnelButtonAppearance = ControlAppearance.Secondary;
                CanFullTunnelAction = false;
                FullTunnelToolTip = "No active tunnel connection to restart";
            }
        }

        private async void OnSplitTunnelClicked()
        {
            try
            {
                await WatchdogService.Instance.EnableSplitTunnelAsync(TimeSpan.FromMinutes(15));
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Error("StatusViewModel", "EnableSplitTunnel error", ex);
            }
        }

        private async void OnFullTunnelActionClicked()
        {
            try
            {
                if (WatchdogService.Instance.Status == TunnelStatus.SplitTunnel)
                {
                    await WatchdogService.Instance.RevertToFullTunnelAsync();
                }
                else
                {
                    await WatchdogService.Instance.RestartTunnelAsync();
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Error("StatusViewModel", "FullTunnelAction error", ex);
            }
        }

        private void OnConfigChanged(AppConfig cfg)
        {
            _dispatcher.InvokeAsync(() => UpdateQuickActionButtons(WatchdogService.Instance.Status));
        }

        private async void OnPauseToggleClicked()
        {
            try
            {
                if (WatchdogService.Instance.Status == TunnelStatus.Paused ||
                    WatchdogService.Instance.Status == TunnelStatus.CaptivePortal)
                {
                    await WatchdogService.Instance.RevertToFullTunnelAsync();
                }
                else
                {
                    await WatchdogService.Instance.PauseTunnelAsync(TimeSpan.FromMinutes(15));
                }
            }
            catch (Exception ex)
            {
                LoggingService.Instance.Error("StatusViewModel", "PauseToggle error", ex);
            }
        }

        private static ImageSource? LoadIconSource(string iconName)
        {
            try
            {
                var asm = typeof(StatusViewModel).Assembly;
                using var resStream = asm.GetManifestResourceStream($"WireFox.Assets.{iconName}")
                                   ?? asm.GetManifestResourceStream($"WireFox.{iconName}");
                if (resStream != null)
                {
                    var decoder = BitmapDecoder.Create(resStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault() ?? decoder.Frames[0];
                    if (frame.CanFreeze) frame.Freeze();
                    return frame;
                }

                string localPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", iconName);
                if (File.Exists(localPath))
                {
                    using var fs = File.OpenRead(localPath);
                    var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault() ?? decoder.Frames[0];
                    if (frame.CanFreeze) frame.Freeze();
                    return frame;
                }

                localPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, iconName);
                if (File.Exists(localPath))
                {
                    using var fs = File.OpenRead(localPath);
                    var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault() ?? decoder.Frames[0];
                    if (frame.CanFreeze) frame.Freeze();
                    return frame;
                }
            }
            catch { }
            return null;
        }

        private void OnNetworkSettled(NetworkState state)
        {
            _dispatcher.InvokeAsync(() =>
            {
                UpdateNetwork(state);
                UpdateStatus(WatchdogService.Instance.Status);
            });
        }

        private void UpdateNetwork(NetworkState state)
        {
            if (!state.IsConnected)
            {
                CurrentNetworkText = "No Network Connection";
                GatewayInfoText = string.Empty;
                GatewayValue = string.Empty;
                ApValue = string.Empty;
                DnsValue = string.Empty;
                HasGateway = false;
                HasAp = false;
                HasDns = false;
                CanTrustCurrentNetwork = false;
                CanUntrustCurrentNetwork = false;
                IsMacMismatch = false;
                return;
            }

            if (state.IsWireless && !string.IsNullOrEmpty(state.Ssid))
            {
                CurrentNetworkText = state.IsTrusted ? $"{state.Ssid} (Trusted)" : $"{state.Ssid} (Untrusted)";
            }
            else if (!string.IsNullOrEmpty(state.GatewayIp))
            {
                CurrentNetworkText = state.IsTrusted ? $"{state.ConnectionType}: {state.GatewayIp} (Trusted)" : $"{state.ConnectionType}: {state.GatewayIp} (Untrusted)";
            }
            else
            {
                CurrentNetworkText = state.IsTrusted ? $"{state.ConnectionType} (Trusted)" : $"{state.ConnectionType} (Untrusted)";
            }

            var parts = new List<string>();
            if (!string.IsNullOrEmpty(state.GatewayIp))
            {
                string gwVal = state.GatewayIp;
                if (!string.IsNullOrEmpty(state.GatewayMac))
                {
                    gwVal += $" [{state.GatewayMac}]";
                }
                parts.Add($"Gateway: {gwVal}");
                GatewayValue = gwVal;
                HasGateway = true;
            }
            else
            {
                GatewayValue = string.Empty;
                HasGateway = false;
            }

            if (!string.IsNullOrEmpty(state.Bssid))
            {
                parts.Add($"AP: [{state.Bssid}]");
                ApValue = $"[{state.Bssid}]";
                HasAp = true;
            }
            else
            {
                ApValue = string.Empty;
                HasAp = false;
            }

            if (!string.IsNullOrEmpty(state.DnsServerName))
            {
                parts.Add($"DNS: {state.DnsServerName}");
                DnsLabel = "DNS:";
                DnsValue = state.DnsServerName;
                HasDns = true;
            }
            else if (!string.IsNullOrEmpty(state.DnsSuffix))
            {
                parts.Add($"Domain: {state.DnsSuffix}");
                DnsLabel = "Domain:";
                DnsValue = state.DnsSuffix;
                HasDns = true;
            }
            else
            {
                DnsLabel = "DNS:";
                DnsValue = string.Empty;
                HasDns = false;
            }
            GatewayInfoText = string.Join("  \u2022  ", parts);

            CanTrustCurrentNetwork = !state.IsTrusted && (!string.IsNullOrEmpty(state.Ssid) || !string.IsNullOrEmpty(state.GatewayIp));
            CanUntrustCurrentNetwork = state.IsTrusted && (!string.IsNullOrEmpty(state.Ssid) || !string.IsNullOrEmpty(state.GatewayIp));

            IsMacMismatch = state.IsGatewayMacMismatch;
            if (state.IsGatewayMacMismatch)
            {
                MacMismatchMessage = $"Gateway MAC changed! Registered [{state.RegisteredGatewayMac}] vs Detected [{state.GatewayMac}]. VPN kept active for protection.";
            }
            else
            {
                MacMismatchMessage = string.Empty;
            }
        }

        private void OnTunnelDetailsUpdated(WireGuardTunnelInfo info)
        {
            _dispatcher.InvokeAsync(() =>
            {
                if (!string.IsNullOrEmpty(info.InterfaceName))
                {
                    ActiveTunnelName = info.InterfaceName;
                }
                TransferStatsText = info.FormattedTransfer;
                EndpointText = !string.IsNullOrEmpty(info.Endpoint) ? $"Endpoint: {info.Endpoint}" : string.Empty;
                OnHandshakeUpdated(info.LatestHandshakeUtc);
            });
        }

        private void OnHandshakeUpdated(DateTime? handshakeUtc)
        {
            _dispatcher.InvokeAsync(() =>
            {
                if (!handshakeUtc.HasValue)
                {
                    HandshakeAgeText = "No handshake yet";
                    return;
                }

                var elapsed = DateTime.UtcNow - handshakeUtc.Value;
                if (elapsed.TotalSeconds < 5) HandshakeAgeText = "Just now";
                else if (elapsed.TotalSeconds < 60) HandshakeAgeText = $"{(int)elapsed.TotalSeconds} seconds ago";
                else if (elapsed.TotalMinutes < 60) HandshakeAgeText = $"{(int)elapsed.TotalMinutes} minutes ago";
                else HandshakeAgeText = handshakeUtc.Value.ToLocalTime().ToString("g");
            });
        }

        private void OnSessionTimerUpdated(TimeSpan? remaining)
        {
            _dispatcher.InvokeAsync(() =>
            {
                if (!remaining.HasValue || remaining.Value <= TimeSpan.Zero)
                {
                    SessionCountdownText = string.Empty;
                    IsSessionActive = false;
                }
                else
                {
                    SessionCountdownText = $"Expires in {remaining.Value.Minutes:D2}:{remaining.Value.Seconds:D2}";
                    IsSessionActive = true;
                }
            });
        }

        private void OnTrustCurrentNetwork()
        {
            var netState = NetworkMonitorService.Instance.CurrentState;
            if (netState.IsWireless && !string.IsNullOrEmpty(netState.Ssid))
            {
                ConfigManager.Instance.AddTrustedNetwork(netState.Ssid);
            }

            if (!string.IsNullOrEmpty(netState.GatewayIp))
            {
                var stacked = new List<string>();
                if (!string.IsNullOrWhiteSpace(netState.Ssid))
                {
                    stacked.Add(netState.Ssid);
                }
                else if (!string.IsNullOrWhiteSpace(netState.DnsSuffix))
                {
                    stacked.Add(netState.DnsSuffix);
                }

                var gw = new TrustedGateway
                {
                    Name = !string.IsNullOrWhiteSpace(netState.Ssid) ? netState.Ssid : (netState.DnsServerName ?? $"Gateway {netState.GatewayIp}"),
                    IpAddress = netState.GatewayIp,
                    MacAddress = netState.GatewayMac ?? string.Empty,
                    StackedNames = stacked
                };
                ConfigManager.Instance.AddOrUpdateTrustedGateway(gw);
            }

            NetworkMonitorService.Instance.TriggerDebouncedEvaluation(TimeSpan.FromMilliseconds(200));
        }

        private void OnUntrustCurrentNetwork()
        {
            var netState = NetworkMonitorService.Instance.CurrentState;
            LoggingService.Instance.Info("Status", $"User untrusting current network SSID='{netState.Ssid}', Gateway='{netState.GatewayIp}'");
            WatchdogService.Instance.ResetManualOverride();
            ConfigManager.Instance.UntrustNetwork(netState.Ssid, netState.GatewayIp, netState.GatewayMac);
            NetworkMonitorService.Instance.TriggerDebouncedEvaluation(TimeSpan.FromMilliseconds(50));
        }

        private void OnUpdateGatewayMac()
        {
            var netState = NetworkMonitorService.Instance.CurrentState;
            if (!string.IsNullOrEmpty(netState.GatewayIp) && !string.IsNullOrEmpty(netState.GatewayMac) && !string.IsNullOrEmpty(netState.RegisteredGatewayMac))
            {
                ConfigManager.Instance.UpdateGatewayMac(netState.GatewayIp, netState.RegisteredGatewayMac, netState.GatewayMac);
                NetworkMonitorService.Instance.TriggerDebouncedEvaluation(TimeSpan.FromMilliseconds(200));
            }
        }
    }
}
