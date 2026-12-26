using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using RDPilot.Client.Models;
using RDPilot.Client.Services;
using RDPilot.Client.ViewModels;
using Xunit;

namespace RDPilot.Client.Tests;

[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "xUnit test names use underscores for readability.")]
public sealed class MainWindowViewModelTests
{
    [Fact]
    public void TabSelectionAndMinimization_OnlyResumeTheVisibleSession()
    {
        using var first = new SessionTestContext("First");
        using var second = new SessionTestContext("Second");
        using var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), new QueueSessionFactory([]));
        AvaloniaTestEnvironment.RunOnUiThread(() =>
        {
            vm.SelectedSession = first.ViewModel;
            vm.SelectedSession = second.ViewModel;
            vm.SetViewportVisible(false);
            vm.SelectedSession = first.ViewModel;
        });
        Assert.Equal([false], first.Native.OutputStates);
        Assert.Equal([false], second.Native.OutputStates);
        AvaloniaTestEnvironment.RunOnUiThread(() => vm.SetViewportVisible(true));
        Assert.Equal([false, true], first.Native.OutputStates);
        Assert.Equal([false], second.Native.OutputStates);
    }

    [Theory]
    [InlineData("WRAPPER_H264_DECODE_FAILED", 2, true)]
    [InlineData("WRAPPER_H264_DECODE_FAILED", 3, true)]
    [InlineData("FREERDP_ERROR_CONNECT_TRANSPORT_FAILED", 3, false)]
    [InlineData("FREERDP_ERROR_AUTHENTICATION_FAILED", 2, false)]
    public async Task DecoderFailure_RetriesOnceWithoutH264(string name, int status, bool retry)
    {
        using var env = new TestConfigHome();
        using var factory = new CodecFallbackSessionFactory();
        var secrets = new FakeSecretStore();
        var profile = CreateConnection("Codec fallback");
        secrets.SetPassword(profile.Id, "pw", "");
        using var vm = new MainWindowViewModel(new ConnectionStore(secrets), factory);
        await vm.LoadConnectionsAsync();
        await AvaloniaTestEnvironment.RunOnUiThreadAsync(async () =>
        {
            vm.SelectedConnection = profile;
            await vm.ConnectCommand.ExecuteAsync(null);
            factory.Contexts[0].FailStatus(50, name, "Failure", status);
        });
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        await AvaloniaTestEnvironment.RunOnUiThreadAsync(async () =>
        {
            Assert.Equal(retry ? 2 : 1, factory.Contexts.Count);
            if (!retry) return;
            Assert.True(factory.Contexts[1].Request.DisableH264);
            Assert.Same(factory.Contexts[1].ViewModel, Assert.Single(vm.Sessions));
            factory.Contexts[1].ConnectStatus();
            await Task.Yield();
            Assert.True(factory.Contexts[1].ViewModel.H264Disabled);
            factory.Contexts[1].FailStatus(50, "WRAPPER_H264_DECODE_FAILED", "Still unavailable", 3);
        });
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        Assert.Equal(retry ? 2 : 1, factory.Contexts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecoderFallback_CancelOrCloseDuringCredentialReadDoesNotReconnect(bool close)
    {
        using var env = new TestConfigHome();
        using var factory = new CodecFallbackSessionFactory();
        var secrets = new FakeSecretStore();
        var profile = CreateConnection("Cancelled fallback");
        secrets.SetPassword(profile.Id, "pw", "");
        using var vm = new MainWindowViewModel(new ConnectionStore(secrets), factory);
        await vm.LoadConnectionsAsync();
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await AvaloniaTestEnvironment.RunOnUiThreadAsync(async () =>
        {
            vm.SelectedConnection = profile;
            await vm.ConnectCommand.ExecuteAsync(null);
            secrets.PendingRead = pending;
            factory.Contexts[0].FailStatus(50, "WRAPPER_H264_DECODE_FAILED", "Unavailable", 3);
            await Task.Yield();
            if (close) await vm.CloseSessionCommand.ExecuteAsync(factory.Contexts[0].ViewModel);
            else await factory.Contexts[0].ViewModel.DisconnectAsync();
            pending.SetResult("pw");
        });
        await Task.Delay(50, TestContext.Current.CancellationToken);
        AvaloniaTestEnvironment.RunPendingDispatcherJobs();
        Assert.Single(factory.Contexts);
    }

    private sealed class CodecFallbackSessionFactory : IRdpSessionFactory, IDisposable
    {
        public List<SessionTestContext> Contexts { get; } = [];
        public RdpSessionViewModel Create(RdpSessionStartRequest request)
        {
            var context = new SessionTestContext(connection: request.Connection, disableH264: request.DisableH264);
            Contexts.Add(context);
            return context.ViewModel;
        }
        public void Dispose()
        {
            foreach (var context in Contexts) context.Dispose();
        }
    }

    [Fact]
    public async Task ConnectById_SelectsAndConnectsSavedConnection()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var connection = CreateConnection("Direct Connect");
        await store.SaveAsync(connection, "pw", true, null, false);
        var session = SessionTestContext.CreateSession(connection, RdpSessionStatus.Connecting);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([session]));
        await vm.LoadConnectionsAsync();

        await vm.ConnectByIdAsync(connection.Id);

        Assert.NotNull(vm.SelectedConnection);
        Assert.Equal(connection.Id, vm.SelectedConnection.Id);
        Assert.Same(session, vm.SelectedSession);
    }

    [Fact]
    public async Task ConnectTwice_CreatesTwoIndependentTabsForTheSameProfile()
    {
        using var env = new TestConfigHome();
        var secrets = new FakeSecretStore();
        var store = new ConnectionStore(secrets);
        var profile = CreateConnection("Duplicate");
        var first = SessionTestContext.CreateSession(profile, RdpSessionStatus.Connecting);
        var second = SessionTestContext.CreateSession(profile, RdpSessionStatus.Connecting);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([first, second]));
        await vm.LoadConnectionsAsync();
        vm.SelectedConnection = profile;

        await vm.ConnectCommand.ExecuteAsync(null);
        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal([first, second], vm.Sessions);
        Assert.Same(second, vm.SelectedSession);
    }

    [Fact]
    public async Task Connect_WhenSecretReadFails_LeavesTabsUnchanged()
    {
        using var env = new TestConfigHome();
        var secrets = new FakeSecretStore { GetError = new InvalidOperationException("locked") };
        var vm = new MainWindowViewModel(new ConnectionStore(secrets), new QueueSessionFactory([]));
        await vm.LoadConnectionsAsync();
        vm.SelectedConnection = CreateConnection("Locked");

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.Empty(vm.Sessions);
        Assert.Contains("locked", vm.StatusMessage);
    }

    [Fact]
    public async Task Reconnect_WhenTabClosesDuringCredentialRead_DoesNotReplaceAnotherTab()
    {
        using var env = new TestConfigHome();
        var secrets = new FakeSecretStore();
        var store = new ConnectionStore(secrets);
        var profile = CreateConnection("Closing");
        var old = SessionTestContext.CreateSession(profile, RdpSessionStatus.Failed);
        var neighbor = SessionTestContext.CreateSession(CreateConnection("Neighbor"), RdpSessionStatus.Connected);
        var replacement = SessionTestContext.CreateSession(profile, RdpSessionStatus.Connecting);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([old, neighbor, replacement]));
        await vm.LoadConnectionsAsync();
        vm.SelectedConnection = profile;
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedConnection = neighbor.Connection;
        await vm.ConnectCommand.ExecuteAsync(null);

        var pendingRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        secrets.PendingRead = pendingRead;
        var reconnect = vm.ReconnectSessionCommand.ExecuteAsync(old);
        await vm.CloseSessionCommand.ExecuteAsync(old);
        pendingRead.SetResult("pw");
        await reconnect;

        Assert.Equal([neighbor], vm.Sessions);
        Assert.Same(neighbor, vm.SelectedSession);
    }

    [Fact]
    public async Task Reconnect_WhenSelectionChangesDuringCredentialRead_KeepsTheNewSelection()
    {
        using var env = new TestConfigHome();
        var secrets = new FakeSecretStore();
        var profile = CreateConnection("Reconnect Background");
        var old = SessionTestContext.CreateSession(profile, RdpSessionStatus.Failed);
        var neighbor = SessionTestContext.CreateSession(CreateConnection("Active"), RdpSessionStatus.Connected);
        var replacement = SessionTestContext.CreateSession(profile, RdpSessionStatus.Connecting);
        var vm = new MainWindowViewModel(new ConnectionStore(secrets), new QueueSessionFactory([old, neighbor, replacement]));
        await vm.LoadConnectionsAsync();
        vm.SelectedConnection = profile;
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedConnection = neighbor.Connection;
        await vm.ConnectCommand.ExecuteAsync(null);
        vm.SelectedSession = old;

        var pendingRead = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        secrets.PendingRead = pendingRead;
        var reconnect = vm.ReconnectSessionCommand.ExecuteAsync(old);
        vm.SelectedSession = neighbor;
        pendingRead.SetResult("pw");
        await reconnect;

        Assert.Equal([replacement, neighbor], vm.Sessions);
        Assert.Same(neighbor, vm.SelectedSession);
    }

    [Fact]
    public async Task LoadConnections_DoesNotSelectFirstSavedConnection()
    {
        using var env = new TestConfigHome();
        var store = new ConnectionStore(new FakeSecretStore());
        await store.SaveAsync(CreateConnection("First"), "pw", true, null, false);
        await store.SaveAsync(CreateConnection("Second"), "pw", true, null, false);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([]));

        await vm.LoadConnectionsAsync();

        Assert.Null(vm.SelectedConnection);
        Assert.False(vm.CanShowConnectAction);
        Assert.True(vm.CanShowConnectionsAction);
        Assert.Equal("Open Connections to choose a saved connection.", vm.ViewportDetail);
    }

    [Fact]
    public async Task ConnectionFilter_MatchesNameHostOrUser_AndKeepsStoreOrder()
    {
        using var env = new TestConfigHome();
        var store = new ConnectionStore(new FakeSecretStore());
        await store.SaveAsync(CreateConnection("File Server"), "pw", true, null, false);
        await store.SaveAsync(CreateConnection("Build Agent"), "pw", true, null, false);
        await store.SaveAsync(new SavedConnection { Name = "Kiosk", Host = "10.0.0.5", Username = "fileadmin" }, "pw", true, null, false);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([]));
        await vm.LoadConnectionsAsync();

        vm.ConnectionFilter = "file";

        Assert.Equal(["File Server", "Kiosk"], vm.FilteredConnections.Select(c => c.Name));
        Assert.False(vm.HasNoFilterMatches);

        vm.ConnectionFilter = "nothing";

        Assert.Empty(vm.FilteredConnections);
        Assert.True(vm.HasNoFilterMatches);

        vm.ConnectionFilter = "";

        Assert.Equal(vm.Connections, vm.FilteredConnections);
    }

    [Fact]
    public async Task ConnectTo_OpensATabForThatConnection_AndShowsTheSessionInsteadOfTheLauncher()
    {
        using var env = new TestConfigHome();
        var store = new ConnectionStore(new FakeSecretStore());
        var profile = CreateConnection("Launcher");
        await store.SaveAsync(profile, "pw", true, null, false);
        var session = SessionTestContext.CreateSession(profile, RdpSessionStatus.Connecting);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([session]));
        await vm.LoadConnectionsAsync();
        Assert.True(vm.IsLauncherVisible);

        await vm.ConnectToCommand.ExecuteAsync(vm.Connections[0]);

        Assert.Same(session, vm.SelectedSession);
        Assert.False(vm.IsLauncherVisible);
        Assert.True(vm.IsSessionNoticeVisible);
    }

    [Fact]
    public async Task ConnectionsOverlay_OnlyOpensOverASession()
    {
        using var env = new TestConfigHome();
        var profile = CreateConnection("Overlay");
        var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()),
            new QueueSessionFactory([SessionTestContext.CreateSession(profile, RdpSessionStatus.Connected)]));
        await vm.LoadConnectionsAsync();

        vm.ToggleConnectionsPanelCommand.Execute(null);
        Assert.False(vm.IsConnectionsOverlayOpen);

        await vm.ConnectToCommand.ExecuteAsync(profile);
        vm.ToggleConnectionsPanelCommand.Execute(null);

        Assert.True(vm.IsConnectionsOverlayOpen);
    }

    [Fact]
    public async Task ConnectById_UnknownConnection_ReportsMissingProfile()
    {
        using var env = new TestConfigHome();
        var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), new QueueSessionFactory([]));
        await vm.LoadConnectionsAsync();

        await vm.ConnectByIdAsync("missing");

        Assert.Empty(vm.Sessions);
        Assert.Equal("The requested saved connection no longer exists.", vm.StatusMessage);
    }

    [Fact]
    public async Task IsKeyboardGrabActive_MirrorsTheSelectedSessionGrabState()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var factory = new QueueSessionFactory([SessionTestContext.CreateSession(CreateConnection("Grabbable"), RdpSessionStatus.Connected)]);
        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();
        await ConnectAsync(vm, CreateConnection("Grabbable"), secretStore);

        Assert.False(vm.IsKeyboardGrabActive);

        vm.SelectedSession!.IsKeyboardGrabbed = true;
        Assert.True(vm.IsKeyboardGrabActive);

        vm.ReleaseKeyboardGrab();
        Assert.False(vm.IsKeyboardGrabActive);
        Assert.False(vm.SelectedSession.IsKeyboardGrabbed);
    }

    [Fact]
    public async Task ToggleKeyboardGrab_WithoutPlatformSupport_DoesNothing()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var factory = new QueueSessionFactory([SessionTestContext.CreateSession(CreateConnection("Ungrabbable"), RdpSessionStatus.Connected)]);
        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();
        await ConnectAsync(vm, CreateConnection("Ungrabbable"), secretStore);
        vm.IsKeyboardGrabSupported = false;

        vm.ToggleKeyboardGrabCommand.Execute(null);

        Assert.False(vm.IsKeyboardGrabActive);
        Assert.False(vm.SelectedSession!.IsKeyboardGrabbed);
    }

    [Fact]
    public async Task ToggleKeyboardGrab_WithPlatformSupport_FlipsTheSelectedSession()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        using var context = new SessionTestContext("Toggleable");
        context.ConnectStatus();
        var factory = new QueueSessionFactory([context.ViewModel]);
        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();
        await ConnectAsync(vm, CreateConnection("Toggleable"), secretStore);
        vm.IsKeyboardGrabSupported = true;

        vm.ToggleKeyboardGrabCommand.Execute(null);
        Assert.True(vm.IsKeyboardGrabActive);

        vm.ToggleKeyboardGrabCommand.Execute(null);
        Assert.False(vm.IsKeyboardGrabActive);
    }

    [Fact]
    public async Task ToggleKeyboardGrab_SessionWithoutLiveHandle_DoesNothing()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        using var context = new SessionTestContext(connection: CreateConnection("Not Live"));
        context.ConnectStatus();
        context.Dispose();
        var factory = new QueueSessionFactory([context.ViewModel]);
        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();
        await ConnectAsync(vm, CreateConnection("Not Live"), secretStore);
        vm.IsKeyboardGrabSupported = true;

        vm.ToggleKeyboardGrabCommand.Execute(null);

        Assert.False(vm.IsKeyboardGrabActive);
    }


    [Fact]
    public async Task CloseSelectedSession_SelectsNeighbor()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var factory = new QueueSessionFactory(
            new[]
            {
                SessionTestContext.CreateSession(CreateConnection("One"), RdpSessionStatus.Connected),
                SessionTestContext.CreateSession(CreateConnection("Two"), RdpSessionStatus.Connected)
            });

        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();

        await ConnectAsync(vm, CreateConnection("One"), secretStore);
        await ConnectAsync(vm, CreateConnection("Two"), secretStore);

        var first = vm.Sessions[0];
        var second = vm.Sessions[1];
        vm.SelectedSession = first;

        await vm.CloseSessionCommand.ExecuteAsync(first);

        Assert.Single(vm.Sessions);
        Assert.Same(second, vm.SelectedSession);
    }

    [Fact]
    public async Task CloseNonSelectedSession_PreservesSelection()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var factory = new QueueSessionFactory(
            new[]
            {
                SessionTestContext.CreateSession(CreateConnection("One"), RdpSessionStatus.Connected),
                SessionTestContext.CreateSession(CreateConnection("Two"), RdpSessionStatus.Connected)
            });

        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();

        await ConnectAsync(vm, CreateConnection("One"), secretStore);
        await ConnectAsync(vm, CreateConnection("Two"), secretStore);

        var first = vm.Sessions[0];
        var second = vm.Sessions[1];
        vm.SelectedSession = second;

        await vm.CloseSessionCommand.ExecuteAsync(first);

        Assert.Single(vm.Sessions);
        Assert.Same(second, vm.SelectedSession);
    }

    [Fact]
    public async Task ReconnectSession_ReplacesSessionInPlace()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var originalConnection = CreateConnection("Reconnect Me");
        var oldSession = SessionTestContext.CreateSession(originalConnection, RdpSessionStatus.Failed);
        var replacement = SessionTestContext.CreateSession(originalConnection, RdpSessionStatus.Connecting);
        var factory = new QueueSessionFactory(new[] { replacement });

        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();
        vm.Sessions.Add(oldSession);
        vm.SelectedSession = oldSession;
        secretStore.SetPassword(originalConnection.Id, "pw", "gw");

        var editedConnection = originalConnection.Clone();
        editedConnection.DisplayMode = DesktopDisplayMode.Fit;
        vm.Connections.Add(editedConnection);

        await vm.ReconnectSessionCommand.ExecuteAsync(oldSession);

        Assert.Single(vm.Sessions);
        Assert.Same(replacement, vm.Sessions[0]);
        Assert.Same(replacement, vm.SelectedSession);
        Assert.Equal(DesktopDisplayMode.Fit, factory.DisplayMode);
    }

    [Fact]
    public void SessionStatus_UpdatesDisconnectAndReconnectState()
    {
        using var context = new SessionTestContext(connection: CreateConnection("State Test"));
        var session = context.ViewModel;

        Assert.True(session.CanDisconnect);
        Assert.False(session.CanReconnect);

        context.FailStatus(1, "FREERDP_ERROR_CONNECT_FAILED", "Connection failed.");

        Assert.False(session.CanDisconnect);
        Assert.True(session.CanReconnect);
        Assert.Equal("Connection failed.", session.ErrorText);
    }

    [Fact]
    public async Task SaveConnection_DoesNotPersistPasswordsInConnectionsFile()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var connection = CreateConnection("Persist Test");
        connection.Port = 3390;

        await store.SaveAsync(connection, "top-secret", true, "gateway-secret", true);

        var json = await File.ReadAllTextAsync(AppDataPaths.ConnectionsFilePath, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("top-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("gateway-secret", json, StringComparison.Ordinal);
        Assert.Contains("\"Port\": 3390", json, StringComparison.Ordinal);
        var loaded = Assert.Single(await store.LoadAsync());
        Assert.Equal((ushort)3390, loaded.Port);
        Assert.Equal("top-secret", await secretStore.GetSecretAsync(SecretStore.PasswordKey(connection.Id)));
        Assert.Equal("gateway-secret", await secretStore.GetSecretAsync(SecretStore.GatewayPasswordKey(connection.Id)));
    }

    [Fact]
    public async Task ImportLocalConnection_PreservesCustomPort()
    {
        using var env = new TestConfigHome();
        var localConnectionPath = Path.Combine(AppContext.BaseDirectory, "connection.local.json");
        var originalFile = File.Exists(localConnectionPath) ? await File.ReadAllTextAsync(localConnectionPath, TestContext.Current.CancellationToken) : null;

        try
        {
            await File.WriteAllTextAsync(localConnectionPath, "{\"Host\":\"rdp.example.local\",\"Port\":3390}", TestContext.Current.CancellationToken);
            var store = new ConnectionStore(new FakeSecretStore());
            var method = typeof(ConnectionStore).GetMethod("TryImportLocalConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);

            var imported = await Assert.IsAssignableFrom<Task<List<SavedConnection>>>(method.Invoke(store, null));

            Assert.Equal((ushort)3390, Assert.Single(imported).Port);
        }
        finally
        {
            if (originalFile == null)
            {
                File.Delete(localConnectionPath);
            }
            else
            {
                await File.WriteAllTextAsync(localConnectionPath, originalFile, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task SaveConnection_RefreshesConnectionsImmediately()
    {
        using var env = new TestConfigHome();
        var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), new QueueSessionFactory([]));
        await vm.LoadConnectionsAsync();
        var connection = CreateConnection("New Connection");

        await vm.SaveConnectionAsync(new ConnectionEditResult { Connection = connection });

        var saved = Assert.Single(vm.Connections);
        Assert.Equal(connection.Id, saved.Id);
        Assert.Same(saved, vm.SelectedConnection);
    }

    [Fact]
    public async Task DeleteConnection_RefreshesConnectionsImmediately()
    {
        using var env = new TestConfigHome();
        var store = new ConnectionStore(new FakeSecretStore());
        var connection = CreateConnection("Delete Me");
        await store.SaveAsync(connection, null, false, null, false);
        var vm = new MainWindowViewModel(store, new QueueSessionFactory([]));
        await vm.LoadConnectionsAsync();
        vm.SelectedConnection = Assert.Single(vm.Connections);

        await vm.DeleteSelectedConnectionAsync();

        Assert.Empty(vm.Connections);
        Assert.Null(vm.SelectedConnection);
    }

    [Fact]
    public async Task SaveConnection_PersistsQualityOverrides()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var connection = CreateConnection("Quality Persist");
        connection.QualityOverrides = new RdpQualitySettings
        {
            ColorDepth = 32,
            FontSmoothing = true,
            DesktopWallpaper = false,
            ConnectionType = RdpConnectionType.Lan
        };

        await store.SaveAsync(connection, null, false, null, false);
        var loaded = Assert.Single(await store.LoadAsync(), c => c.Id == connection.Id);

        Assert.NotNull(loaded.QualityOverrides);
        Assert.Equal(32, loaded.QualityOverrides.ColorDepth);
        Assert.True(loaded.QualityOverrides.FontSmoothing);
        Assert.False(loaded.QualityOverrides.DesktopWallpaper);
        Assert.Equal(RdpConnectionType.Lan, loaded.QualityOverrides.ConnectionType);
    }

    [Fact]
    public void QualityDefaults_ResolveUsesPropertyOverridesOnlyWhenSet()
    {
        var global = new RdpQualitySettings
        {
            ColorDepth = 24,
            FontSmoothing = true,
            DesktopWallpaper = true,
            Themes = true,
            MenuAnimations = true,
            FullWindowDrag = true,
            Compression = false,
            BitmapCache = false,
            ConnectionType = RdpConnectionType.Lan
        };
        var overrides = new RdpQualitySettings
        {
            ColorDepth = 32,
            FontSmoothing = false,
            ConnectionType = RdpConnectionType.Wan
        };

        var resolved = RdpQualityDefaults.Resolve(global, overrides);

        Assert.Equal(32, resolved.ColorDepth);
        Assert.False(resolved.FontSmoothing);
        Assert.True(resolved.DesktopWallpaper);
        Assert.True(resolved.Themes);
        Assert.True(resolved.MenuAnimations);
        Assert.True(resolved.FullWindowDrag);
        Assert.False(resolved.Compression);
        Assert.False(resolved.BitmapCache);
        Assert.Equal(RdpConnectionType.Wan, resolved.ConnectionType);
    }

    [Fact]
    public async Task BarVisibility_PersistsAndSurvivesSettingsDialogSave()
    {
        using var env = new TestConfigHome();
        var settingsStore = new AppSettingsStore();
        using var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), settingsStore, new QueueSessionFactory([]));
        await vm.LoadConnectionsAsync();
        Assert.True(vm.ShowNavigationRail);
        Assert.True(vm.ShowStatusBar);

        await vm.ToggleNavigationRailCommand.ExecuteAsync(null);
        await vm.ToggleStatusBarCommand.ExecuteAsync(null);

        // The settings dialog builds its result without these flags.
        await vm.SaveSettingsAsync(new AppSettings());

        using var restarted = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), settingsStore, new QueueSessionFactory([]));
        await restarted.LoadConnectionsAsync();
        Assert.False(restarted.ShowNavigationRail);
        Assert.False(restarted.ShowStatusBar);

        await restarted.ToggleStatusBarCommand.ExecuteAsync(null);
        var saved = await settingsStore.LoadAsync();
        Assert.False(saved.ShowNavigationRail);
        Assert.True(saved.ShowStatusBar);
    }

    [Fact]
    public async Task ConnectSession_UsesResolvedQualitySettings()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var settingsStore = new AppSettingsStore();
        await settingsStore.SaveAsync(new AppSettings
        {
            QualitySettings = new RdpQualitySettings
            {
                ColorDepth = 24,
                FontSmoothing = true,
                Compression = false,
                ConnectionType = RdpConnectionType.Lan
            }
        });

        var connection = CreateConnection("Quality Connect");
        connection.QualityOverrides = new RdpQualitySettings
        {
            FontSmoothing = false,
            BitmapCache = false
        };
        var session = SessionTestContext.CreateSession(connection, RdpSessionStatus.Connected);
        var factory = new QueueSessionFactory(new[] { session });
        var vm = new MainWindowViewModel(store, settingsStore, factory);
        await vm.LoadConnectionsAsync();

        await ConnectAsync(vm, connection, secretStore);

        Assert.Equal(session, vm.SelectedSession);
        Assert.Equal(24, factory.ColorDepth);
        Assert.False(factory.Compression);
        Assert.False(factory.FontSmoothing);
        Assert.False(factory.BitmapCache);
        Assert.False(factory.DesktopWallpaper);
        Assert.False(factory.Themes);
        Assert.False(factory.MenuAnimations);
        Assert.False(factory.FullWindowDrag);
        Assert.Equal(RdpConnectionType.Lan, factory.ConnectionType);
    }

    [Fact]
    public async Task SelectedSessionStatusChange_UpdatesShellStateWhileBackgroundChangeDoesNot()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        using var first = new SessionTestContext(connection: CreateConnection("One"));
        using var second = new SessionTestContext(connection: CreateConnection("Two"));
        first.ConnectStatus();
        second.ConnectStatus();
        var factory = new QueueSessionFactory(new[] { first.ViewModel, second.ViewModel });

        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();

        await ConnectAsync(vm, first.ViewModel.Connection, secretStore);
        await ConnectAsync(vm, second.ViewModel.Connection, secretStore);
        vm.SelectedSession = first.ViewModel;

        first.DisconnectStatus();

        Assert.False(vm.IsConnected);
        Assert.False(vm.SelectedSessionCanDisconnect);
        Assert.True(vm.SelectedSessionCanReconnect);
        Assert.Equal("Disconnected from One.", vm.StatusMessage);

        second.FailStatus(1, "FREERDP_ERROR_CONNECT_FAILED", "background failure");

        Assert.False(vm.IsConnected);
        Assert.False(vm.SelectedSessionCanDisconnect);
        Assert.True(vm.SelectedSessionCanReconnect);
        Assert.Equal("Disconnected from One.", vm.StatusMessage);
    }

    [Fact]
    public async Task SessionRedrawRequested_RaisesOnlyForSelectedSession()
    {
        using var env = new TestConfigHome();
        var secretStore = new FakeSecretStore();
        var store = new ConnectionStore(secretStore);
        var first = SessionTestContext.CreateSession(CreateConnection("One"), RdpSessionStatus.Connected);
        var second = SessionTestContext.CreateSession(CreateConnection("Two"), RdpSessionStatus.Connected);
        var factory = new QueueSessionFactory(new[] { first, second });

        var vm = new MainWindowViewModel(store, factory);
        await vm.LoadConnectionsAsync();

        await ConnectAsync(vm, first.Connection, secretStore);
        await ConnectAsync(vm, second.Connection, secretStore);
        vm.SelectedSession = first;

        var redrawCount = 0;
        RdpSessionViewModel? raisedSession = null;
        vm.SessionRedrawRequested += (_, session) =>
        {
            redrawCount++;
            raisedSession = session;
        };

        InvokePrivate(vm, "OnSessionRequestRedraw", second, EventArgs.Empty);
        Assert.Equal(0, redrawCount);

        InvokePrivate(vm, "OnSessionRequestRedraw", first, EventArgs.Empty);
        Assert.Equal(1, redrawCount);
        Assert.Same(first, raisedSession);
    }

    [Fact]
    public async Task SelectedSessionChanged_RaisesOnEveryTransitionAfterTheSelectionIsVisible()
    {
        using var env = new TestConfigHome();
        var first = SessionTestContext.CreateSession(CreateConnection("One"), RdpSessionStatus.Connected);
        var second = SessionTestContext.CreateSession(CreateConnection("Two"), RdpSessionStatus.Connected);
        var vm = new MainWindowViewModel(new ConnectionStore(new FakeSecretStore()), new QueueSessionFactory(Array.Empty<RdpSessionViewModel>()));
        await vm.LoadConnectionsAsync();
        var observed = new List<RdpSessionViewModel?>();
        vm.SelectedSessionChanged += (_, _) => observed.Add(vm.SelectedSession);

        vm.SelectedSession = first;
        vm.SelectedSession = second;
        vm.SelectedSession = first;
        vm.SelectedSession = null;

        Assert.Equal(new RdpSessionViewModel?[] { first, second, first, null }, observed);
    }

    private static void InvokePrivate(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(target, args);
    }

    private static async Task ConnectAsync(MainWindowViewModel vm, SavedConnection connection, FakeSecretStore secretStore)
    {
        secretStore.SetPassword(connection.Id, "pw", "gw");
        vm.Connections.Add(connection);
        vm.SelectedConnection = connection;
        await vm.ConnectCommand.ExecuteAsync(null);
    }

    private static SavedConnection CreateConnection(string name)
    {
        return new SavedConnection
        {
            Name = name,
            Host = $"{name.ToLowerInvariant().Replace(' ', '-')}.example.local",
            Username = "user"
        };
    }

    private sealed class QueueSessionFactory : IRdpSessionFactory
    {
        private readonly Queue<RdpSessionViewModel> _sessions;

        public int ColorDepth { get; private set; }
        public DesktopDisplayMode DisplayMode { get; private set; }
        public bool Compression { get; private set; }
        public bool FontSmoothing { get; private set; }
        public bool BitmapCache { get; private set; }
        public bool DesktopWallpaper { get; private set; }
        public bool Themes { get; private set; }
        public bool MenuAnimations { get; private set; }
        public bool FullWindowDrag { get; private set; }
        public RdpConnectionType ConnectionType { get; private set; }

        public QueueSessionFactory(IEnumerable<RdpSessionViewModel> sessions)
        {
            _sessions = new Queue<RdpSessionViewModel>(sessions);
        }

        public RdpSessionViewModel Create(RdpSessionStartRequest request)
        {
            ColorDepth = request.Quality.ColorDepth;
            DisplayMode = request.Connection.DisplayMode;
            Compression = request.Quality.Compression;
            FontSmoothing = request.Quality.FontSmoothing;
            BitmapCache = request.Quality.BitmapCache;
            DesktopWallpaper = request.Quality.DesktopWallpaper;
            Themes = request.Quality.Themes;
            MenuAnimations = request.Quality.MenuAnimations;
            FullWindowDrag = request.Quality.FullWindowDrag;
            ConnectionType = request.Quality.ConnectionType;
            return _sessions.Dequeue();
        }
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new();
        public Exception? GetError { get; set; }
        public TaskCompletionSource<string?>? PendingRead { get; set; }

        public string Description => "Fake";

        public Task<string?> GetSecretAsync(string key)
        {
            if (GetError != null) return Task.FromException<string?>(GetError);
            if (PendingRead is { } pending)
            {
                PendingRead = null;
                return pending.Task;
            }
            _values.TryGetValue(key, out var value);
            return Task.FromResult<string?>(value);
        }

        public Task SetSecretAsync(string key, string secret)
        {
            _values[key] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteSecretAsync(string key)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }

        public void SetPassword(string connectionId, string password, string gatewayPassword)
        {
            _values[SecretStore.PasswordKey(connectionId)] = password;
            _values[SecretStore.GatewayPasswordKey(connectionId)] = gatewayPassword;
        }
    }
}
