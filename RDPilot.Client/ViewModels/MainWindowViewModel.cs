using System;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RDPilot.Client.Models;
using RDPilot.Client.Services;

namespace RDPilot.Client.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, ISelectedSessionSource, IDisposable
{
    [ObservableProperty] private SavedConnection? _selectedConnection;
    [ObservableProperty] private RdpSessionViewModel? _selectedSession;
    [ObservableProperty] private string _statusMessage = "Loading saved connections...";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _selectedSessionCanDisconnect;
    [ObservableProperty] private bool _selectedSessionCanReconnect;
    [ObservableProperty] private ShellPanel _activeShellPanel;
    [ObservableProperty] private string _connectionFilter = "";

    /// <summary>
    /// Mirrors the selected session's grab state so the toolbar can bind to it. The view layer
    /// owns the actual platform grab and watches this property.
    /// </summary>
    [ObservableProperty] private bool _isKeyboardGrabActive;

    /// <summary>
    /// Set by the view once it knows which grab implementation the platform provides.
    /// Defaults to unsupported so headless tests never assume a grab exists.
    /// </summary>
    [ObservableProperty] private bool _isKeyboardGrabSupported;
    [ObservableProperty] private string _keyboardGrabTooltip = "Keyboard grab is unavailable.";

    /// <summary>Persisted layout choices from the "..." menu. Fullscreen hides both regardless.</summary>
    [ObservableProperty] private bool _showNavigationRail = true;
    [ObservableProperty] private bool _showStatusBar = true;

    private readonly ConnectionStore _connectionStore;
    private readonly AppSettingsStore _settingsStore;
    private readonly IRdpSessionFactory _sessionFactory;
    private readonly LaunchOptions _launchOptions;
    private readonly IJumpListService _jumpListService;
    private AppSettings _settings = new();
    private readonly Task _initialLoadTask;
    private int _requestedWidth = 1280;
    private int _requestedHeight = 720;
    private double _renderScaling = 1.0;
    private bool _viewportVisible = true;
    private readonly HashSet<RdpSessionViewModel> _codecFallbackPending = [];

    public AppUpdateViewModel Updates { get; }
    public ObservableCollection<SavedConnection> Connections { get; } = new();
    public ObservableCollection<RdpSessionViewModel> Sessions { get; } = new();
    public ObservableCollection<SavedConnection> FilteredConnections { get; } = new();
    public bool HasConnections => Connections.Count > 0;
    public bool HasNoConnections => Connections.Count == 0;
    public bool HasNoFilterMatches => Connections.Count > 0 && FilteredConnections.Count == 0;
    public bool IsConnectionsPanelOpen => ActiveShellPanel == ShellPanel.Connections;
    public bool IsConnectionsOverlayOpen => IsConnectionsPanelOpen && SelectedSession != null;
    public bool IsConnectionsViewActive => IsConnectionsPanelOpen || SelectedSession == null;
    public bool IsLauncherVisible => SelectedSession == null;
    public bool IsSessionNoticeVisible => SelectedSession != null && !IsViewportLive;
    public bool HasSelectedSession => SelectedSession != null;
    public bool IsViewportLive => SelectedSession?.IsConnected == true;
    public bool IsViewportSplashVisible => !IsViewportLive;
    public bool CanShowReconnectAction => SelectedSession?.CanReconnect == true;
    public bool CanShowConnectAction => SelectedSession == null && SelectedConnection != null;
    public bool CanShowConnectionsAction => SelectedSession == null && SelectedConnection == null;
    public bool IsSelectedSessionConnecting => SelectedSession?.IsConnecting == true;
    public bool IsSelectedSessionFailed => SelectedSession?.IsFailed == true;
    public bool IsSelectedSessionDisconnected => SelectedSession?.IsDisconnected == true;
    public string ViewportHeading => SelectedSession?.Status switch
    {
        RdpSessionStatus.Connecting => $"Connecting to {SelectedSession.Title}",
        RdpSessionStatus.Disconnecting => $"Disconnecting from {SelectedSession.Title}",
        RdpSessionStatus.Disconnected => $"{SelectedSession.Title} is disconnected",
        RdpSessionStatus.Failed => $"Could not connect to {SelectedSession.Title}",
        _ when Connections.Count > 0 => "No active session",
        _ => "No saved connections"
    };
    public string ViewportDetail => SelectedSession?.Status switch
    {
        RdpSessionStatus.Connecting => "Establishing the remote desktop session.",
        RdpSessionStatus.Disconnecting => "Closing the remote desktop session.",
        RdpSessionStatus.Disconnected => "Reconnect to continue using this desktop.",
        RdpSessionStatus.Failed when SelectedSession.ErrorText is { Length: > 0 } error => error,
        RdpSessionStatus.Failed => "Check the connection details and try again.",
        _ when SelectedConnection != null => $"Connect to {SelectedConnection.Name} to begin.",
        _ when Connections.Count > 0 => "Open Connections to choose a saved connection.",
        _ => "Add a saved connection to get started."
    };
    public string ConnectionsFilePath => _connectionStore.ConnectionsFilePath;
    public string SettingsFilePath => _settingsStore.SettingsFilePath;
    public string SecretStoreDescription => _connectionStore.SecretStoreDescription;
    public event EventHandler<RdpSessionViewModel>? SessionRedrawRequested;
    public event EventHandler? SelectedSessionChanged;

    internal MainWindowViewModel() : this(new LaunchOptions(), new WindowsJumpListService(), new ConnectionStore(SecretStore.CreateDefault()), new AppSettingsStore(), new RdpSessionFactory(), AppUpdateEnvironment.Disabled)
    {
    }

    internal MainWindowViewModel(ConnectionStore connectionStore, IRdpSessionFactory sessionFactory) : this(new LaunchOptions(), new WindowsJumpListService(), connectionStore, new AppSettingsStore(), sessionFactory, AppUpdateEnvironment.Disabled)
    {
    }

    internal MainWindowViewModel(ConnectionStore connectionStore, AppSettingsStore settingsStore, IRdpSessionFactory sessionFactory) : this(new LaunchOptions(), new WindowsJumpListService(), connectionStore, settingsStore, sessionFactory, AppUpdateEnvironment.Disabled)
    {
    }

    public MainWindowViewModel(LaunchOptions launchOptions, IJumpListService jumpListService, ConnectionStore connectionStore, AppSettingsStore settingsStore, IRdpSessionFactory sessionFactory, AppUpdateEnvironment updateEnvironment)
    {
        Updates = new AppUpdateViewModel(updateEnvironment, () => Sessions.Count(session => session.IsConnected || session.IsConnecting));
        _launchOptions = launchOptions;
        _jumpListService = jumpListService;
        _connectionStore = connectionStore;
        _settingsStore = settingsStore;
        _sessionFactory = sessionFactory;
        _initialLoadTask = LoadConnectionsCoreAsync();
    }

    public Task LoadConnectionsAsync() => _initialLoadTask;

    private async Task LoadConnectionsCoreAsync()
    {
        try
        {
            _settings = await _settingsStore.LoadAsync();
            ShowNavigationRail = _settings.ShowNavigationRail;
            ShowStatusBar = _settings.ShowStatusBar;
            Updates.SetAutomaticChecks(_settings.CheckForUpdatesAutomatically);
            await RefreshConnectionsAsync();

            // A saved profile is not an active choice until the user selects it.
            // This avoids presenting an ambiguous Connect action in the empty viewport.
            SelectedConnection = null;
            StatusMessage = Connections.Count == 0
                ? "Add a connection to get started."
                : $"Loaded {Connections.Count} saved connection{(Connections.Count == 1 ? "" : "s")}.";
            NotifyViewportStateChanged();

            if (!string.IsNullOrWhiteSpace(_launchOptions.ConnectionId))
            {
                await ConnectByIdAsync(_launchOptions.ConnectionId);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to load saved connections: {ex.Message}";
        }
    }

    public AppSettings CreateSettingsSnapshot()
    {
        return _settings.Clone();
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        try
        {
            _settings = settings.Clone();
            // Owned by the "..." menu, not the settings dialog, so the dialog's copy never wins.
            _settings.ShowNavigationRail = ShowNavigationRail;
            _settings.ShowStatusBar = ShowStatusBar;
            Updates.SetAutomaticChecks(_settings.CheckForUpdatesAutomatically);
            await _settingsStore.SaveAsync(_settings);
            StatusMessage = "Saved global settings.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to save global settings: {ex.Message}";
        }
    }

    public async Task SaveConnectionAsync(ConnectionEditResult result)
    {
        try
        {
            await _connectionStore.SaveAsync(
                result.Connection,
                result.Password,
                result.PasswordChanged,
                result.GatewayPassword,
                result.GatewayPasswordChanged);

            await RefreshConnectionsAsync();
            SelectedConnection = Connections.FirstOrDefault(c => c.Id == result.Connection.Id) ?? Connections.FirstOrDefault();
            StatusMessage = $"Saved {result.Connection.Name}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to save {result.Connection.Name}: {ex.Message}";
        }
    }

    public Task DeleteSelectedConnectionAsync() =>
        SelectedConnection == null ? Task.CompletedTask : DeleteConnectionAsync(SelectedConnection);

    public async Task DeleteConnectionAsync(SavedConnection connection)
    {
        try
        {
            var deletedName = connection.Name;
            await _connectionStore.DeleteAsync(connection);
            await RefreshConnectionsAsync();
            SelectedConnection = null;
            StatusMessage = $"Deleted {deletedName}.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to delete connection: {ex.Message}";
        }
    }

    private async Task RefreshConnectionsAsync()
    {
        var connections = await _connectionStore.LoadAsync();
        Connections.Clear();
        foreach (var connection in connections)
        {
            Connections.Add(connection);
        }

        ApplyConnectionFilter();

        try
        {
            _jumpListService.Refresh(connections);
        }
        catch (Exception)
        {
            // Optional Windows shell integration must not block profile refresh.
        }

        NotifyViewportStateChanged();
    }

    private bool CanConnect() => SelectedConnection != null;

    partial void OnSelectedConnectionChanged(SavedConnection? value)
    {
        ConnectCommand.NotifyCanExecuteChanged();
        NotifyViewportStateChanged();
    }

    partial void OnActiveShellPanelChanged(ShellPanel value)
    {
        OnPropertyChanged(nameof(IsConnectionsPanelOpen));
        OnPropertyChanged(nameof(IsConnectionsOverlayOpen));
        OnPropertyChanged(nameof(IsConnectionsViewActive));
    }

    partial void OnConnectionFilterChanged(string value) => ApplyConnectionFilter();

    private void ApplyConnectionFilter()
    {
        var term = ConnectionFilter.Trim();
        var matches = Connections.Where(connection => term.Length == 0
            || connection.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || connection.Host.Contains(term, StringComparison.OrdinalIgnoreCase)
            || connection.Username.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        for (var i = FilteredConnections.Count - 1; i >= 0; i--)
        {
            if (!matches.Contains(FilteredConnections[i])) FilteredConnections.RemoveAt(i);
        }

        for (var i = 0; i < matches.Count; i++)
        {
            if (i < FilteredConnections.Count && ReferenceEquals(FilteredConnections[i], matches[i])) continue;
            var existing = FilteredConnections.IndexOf(matches[i]);
            if (existing >= 0) FilteredConnections.Move(existing, i);
            else FilteredConnections.Insert(i, matches[i]);
        }

        OnPropertyChanged(nameof(HasConnections));
        OnPropertyChanged(nameof(HasNoConnections));
        OnPropertyChanged(nameof(HasNoFilterMatches));
    }

    internal void SetViewportVisible(bool visible)
    {
        if (_viewportVisible == visible) return;
        _viewportVisible = visible;
        if (visible) SelectedSession?.ResumePresentation();
        else SelectedSession?.SuspendPresentation();
    }

    partial void OnSelectedSessionChanged(RdpSessionViewModel? oldValue, RdpSessionViewModel? newValue)
    {
        if (oldValue != null)
        {
            // Grab never follows a tab switch; the user re-arms it explicitly per session.
            oldValue.IsKeyboardGrabbed = false;
        }

        oldValue?.SuspendPresentation();
        if (_viewportVisible) newValue?.ResumePresentation();
        else newValue?.SuspendPresentation();
        UpdateSelectedSessionState();
        if (newValue != null)
        {
            newValue.UpdateResolution(_requestedWidth, _requestedHeight, _renderScaling);
            StatusMessage = $"Active session: {newValue.Title}.";
        }
        SelectedSessionChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (SelectedConnection == null) return;

        var connection = SelectedConnection;
        var session = await OpenSessionAsync(connection, "Opening");
        if (session == null) return;

        SubscribeSession(session);
        Sessions.Add(session);
        SelectedSession = session;
        ActiveShellPanel = ShellPanel.None;
        StatusMessage = $"Connecting to {connection.Name}...";
    }

    [RelayCommand]
    private async Task ConnectToAsync(SavedConnection? connection)
    {
        if (connection == null) return;

        SelectedConnection = connection;
        await ConnectAsync();
    }

    [RelayCommand]
    private void ToggleKeyboardGrab()
    {
        if (!IsKeyboardGrabSupported || SelectedSession is not { IsConnected: true } session)
        {
            return;
        }

        session.IsKeyboardGrabbed = !session.IsKeyboardGrabbed;
    }

    [RelayCommand]
    private Task ToggleNavigationRailAsync()
    {
        ShowNavigationRail = !ShowNavigationRail;
        return SaveLayoutAsync();
    }

    [RelayCommand]
    private Task ToggleStatusBarAsync()
    {
        ShowStatusBar = !ShowStatusBar;
        return SaveLayoutAsync();
    }

    private async Task SaveLayoutAsync()
    {
        _settings.ShowNavigationRail = ShowNavigationRail;
        _settings.ShowStatusBar = ShowStatusBar;
        try
        {
            await _settingsStore.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to save layout: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SendCtrlAltDel()
    {
        SelectedSession?.SendCtrlAltDel();
    }

    /// <summary>Called by the view when the platform grab releases outside of a user toggle.</summary>
    public void ReleaseKeyboardGrab()
    {
        if (SelectedSession != null)
        {
            SelectedSession.IsKeyboardGrabbed = false;
        }

        IsKeyboardGrabActive = false;
    }

    [RelayCommand]
    private void ToggleConnectionsPanel()
    {
        ActiveShellPanel = ActiveShellPanel == ShellPanel.Connections ? ShellPanel.None : ShellPanel.Connections;
    }

    [RelayCommand]
    private void CloseConnectionsPanel()
    {
        ActiveShellPanel = ShellPanel.None;
    }

    private static bool CanDisconnectSession(RdpSessionViewModel? session) => session?.CanDisconnect == true;
    private static bool CanReconnectSession(RdpSessionViewModel? session) => session?.CanReconnect == true;
    private static bool CanCloseSession(RdpSessionViewModel? session) => session != null;

    [RelayCommand(CanExecute = nameof(CanDisconnectSession))]
    private async Task DisconnectSessionAsync(RdpSessionViewModel? session)
    {
        if (session == null) return;

        await session.DisconnectAsync();
        if (ReferenceEquals(session, SelectedSession))
        {
            IsConnected = false;
            UpdateStatusMessageFromSelectedSession();
        }
    }

    [RelayCommand(CanExecute = nameof(CanReconnectSession))]
    private async Task ReconnectSessionAsync(RdpSessionViewModel? session)
        => await ReplaceSessionAsync(session, disableH264: false);

    private async Task ReplaceSessionAsync(RdpSessionViewModel? session, bool disableH264)
    {
        if (session == null) return;

        var oldSession = session;
        if (!Sessions.Contains(oldSession)) return;

        var connection = Connections.FirstOrDefault(c => c.Id == oldSession.Connection.Id) ?? oldSession.Connection;
        var newSession = await OpenSessionAsync(connection, disableH264 ? "Retrying without H.264" : "Reconnecting", disableH264,
            () => Sessions.Contains(oldSession) && (!disableH264 || oldSession.LastError?.NativeName == "WRAPPER_H264_DECODE_FAILED"));
        if (newSession == null) return;
        // A close can complete while credentials are being read. Never replace another tab.
        var index = Sessions.IndexOf(oldSession);
        if (index < 0)
        {
            newSession.Dispose();
            return;
        }
        var wasSelected = ReferenceEquals(oldSession, SelectedSession);
        SubscribeSession(newSession);
        UnsubscribeSession(oldSession);
        Sessions[index] = newSession;
        if (wasSelected)
        {
            SelectedSession = newSession;
        }
        else
        {
            newSession.SuspendPresentation();
        }
        oldSession.Dispose();
    }

    [RelayCommand(CanExecute = nameof(CanCloseSession))]
    private async Task CloseSessionAsync(RdpSessionViewModel? session)
    {
        if (session == null) return;

        var index = Sessions.IndexOf(session);
        if (index < 0) return;

        await session.DisconnectAsync();
        UnsubscribeSession(session);
        Sessions.Remove(session);
        session.Dispose();

        if (Sessions.Count == 0)
        {
            SelectedSession = null;
            IsConnected = false;
        }
        else
        {
            SelectedSession = Sessions[Math.Clamp(index, 0, Sessions.Count - 1)];
        }

        StatusMessage = $"Closed {session.Title}.";
    }

    public void UpdateResolution(int width, int height, double renderScaling = 0)
    {
        if (width <= 0 || height <= 0) return;
        if (renderScaling > 0) _renderScaling = renderScaling;
        _requestedWidth = width;
        _requestedHeight = height;
        SelectedSession?.UpdateResolution(width, height, _renderScaling);
    }

    /// <summary>
    /// Records the host's render scaling on its own, without a viewport size. The remote DPI is
    /// locked at connect time, so the scale has to be known before the first session is created -
    /// and <see cref="UpdateResolution"/> cannot deliver it, because it needs a measured viewport
    /// that only exists once a session is live.
    /// </summary>
    public void UpdateRenderScaling(double renderScaling)
    {
        if (renderScaling > 0) _renderScaling = renderScaling;
    }

    private void OnSessionRequestRedraw(object? sender, EventArgs e)
    {
        if (sender is RdpSessionViewModel session && ReferenceEquals(session, SelectedSession))
        {
            SessionRedrawRequested?.Invoke(this, session);
        }
    }

    public async Task ConnectByIdAsync(string connectionId)
    {
        var connection = Connections.FirstOrDefault(candidate => string.Equals(candidate.Id, connectionId, StringComparison.OrdinalIgnoreCase));
        if (connection == null)
        {
            StatusMessage = "The requested saved connection no longer exists.";
            return;
        }

        SelectedConnection = connection;
        await ConnectAsync();
    }

    private async Task<RdpSessionViewModel?> OpenSessionAsync(SavedConnection connection, string action, bool disableH264 = false, Func<bool>? stillNeeded = null)
    {
        string password;
        string gatewayPassword;
        try
        {
            password = await _connectionStore.GetPasswordAsync(connection) ?? "";
            gatewayPassword = await _connectionStore.GetGatewayPasswordAsync(connection) ?? "";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Unable to read password from {SecretStoreDescription}: {ex.Message}";
            return null;
        }

        if (stillNeeded != null && !stillNeeded()) return null;
        StatusMessage = $"{action} {connection.Name}...";
        var qualitySettings = RdpQualityDefaults.Resolve(_settings.QualitySettings, connection.QualityOverrides);
        var request = new RdpSessionStartRequest(connection, password, gatewayPassword, _requestedWidth, _requestedHeight, _renderScaling, qualitySettings, disableH264);
        return _sessionFactory.Create(request);
    }

    private void SubscribeSession(RdpSessionViewModel session)
    {
        session.RequestRedraw += OnSessionRequestRedraw;
        session.PropertyChanged += OnSessionPropertyChanged;
    }

    private void UnsubscribeSession(RdpSessionViewModel session)
    {
        session.RequestRedraw -= OnSessionRequestRedraw;
        session.PropertyChanged -= OnSessionPropertyChanged;
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RdpSessionViewModel.Status) && sender is RdpSessionViewModel failed &&
            failed.CanReconnect && !failed.H264Disabled &&
            failed.LastError?.NativeName == "WRAPPER_H264_DECODE_FAILED" && Sessions.Contains(failed) &&
            _codecFallbackPending.Add(failed))
            _ = RetryWithoutH264Async(failed);
        if (e.PropertyName is nameof(RdpSessionViewModel.Status) or nameof(RdpSessionViewModel.StatusText) or nameof(RdpSessionViewModel.LastError) or nameof(RdpSessionViewModel.ErrorText) or nameof(RdpSessionViewModel.IsConnected) or nameof(RdpSessionViewModel.CanDisconnect) or nameof(RdpSessionViewModel.CanReconnect) or nameof(RdpSessionViewModel.IsKeyboardGrabbed)
            && ReferenceEquals(sender, SelectedSession))
        {
            UpdateSelectedSessionState();
            UpdateStatusMessageFromSelectedSession();
        }
    }

    private async Task RetryWithoutH264Async(RdpSessionViewModel session)
    {
        try { await ReplaceSessionAsync(session, disableH264: true); }
        catch (Exception ex) { StatusMessage = $"Unable to retry without H.264: {ex.Message}"; }
        finally { _codecFallbackPending.Remove(session); }
    }

    private void UpdateSelectedSessionState()
    {
        IsConnected = SelectedSession?.IsConnected == true;
        SelectedSessionCanDisconnect = SelectedSession?.CanDisconnect == true;
        SelectedSessionCanReconnect = SelectedSession?.CanReconnect == true;
        IsKeyboardGrabActive = SelectedSession?.IsKeyboardGrabbed == true;
        DisconnectSessionCommand.NotifyCanExecuteChanged();
        ReconnectSessionCommand.NotifyCanExecuteChanged();
        CloseSessionCommand.NotifyCanExecuteChanged();
        NotifyViewportStateChanged();
    }

    private void NotifyViewportStateChanged()
    {
        OnPropertyChanged(nameof(HasSelectedSession));
        OnPropertyChanged(nameof(IsViewportLive));
        OnPropertyChanged(nameof(IsViewportSplashVisible));
        OnPropertyChanged(nameof(CanShowReconnectAction));
        OnPropertyChanged(nameof(CanShowConnectAction));
        OnPropertyChanged(nameof(CanShowConnectionsAction));
        OnPropertyChanged(nameof(IsSelectedSessionConnecting));
        OnPropertyChanged(nameof(IsSelectedSessionFailed));
        OnPropertyChanged(nameof(IsSelectedSessionDisconnected));
        OnPropertyChanged(nameof(ViewportHeading));
        OnPropertyChanged(nameof(ViewportDetail));
        OnPropertyChanged(nameof(IsLauncherVisible));
        OnPropertyChanged(nameof(IsSessionNoticeVisible));
        OnPropertyChanged(nameof(IsConnectionsOverlayOpen));
        OnPropertyChanged(nameof(IsConnectionsViewActive));
    }

    private void UpdateStatusMessageFromSelectedSession()
    {
        if (SelectedSession == null) return;

        StatusMessage = SelectedSession.Status switch
        {
            RdpSessionStatus.Connected => $"Connected to {SelectedSession.Title}.",
            RdpSessionStatus.Connecting => $"Connecting to {SelectedSession.Title}...",
            RdpSessionStatus.Failed => SelectedSession.ErrorText is { Length: > 0 } error
                ? $"Failed to connect to {SelectedSession.Title}: {error}"
                : $"Failed to connect to {SelectedSession.Title}.",
            RdpSessionStatus.Disconnected => SelectedSession.ErrorText is { Length: > 0 } disconnectError
                ? $"Disconnected from {SelectedSession.Title}: {disconnectError}"
                : $"Disconnected from {SelectedSession.Title}.",
            RdpSessionStatus.Disconnecting => $"Disconnecting from {SelectedSession.Title}...",
            _ => StatusMessage
        };
    }

    public void Dispose()
    {
        foreach (var session in Sessions.ToArray())
        {
            UnsubscribeSession(session);
            session.Dispose();
        }

        Sessions.Clear();
        Updates.Dispose();
        GC.SuppressFinalize(this);
    }
}
