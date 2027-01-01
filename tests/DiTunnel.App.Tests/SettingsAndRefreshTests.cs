using System.IO.Compression;
using Avalonia;
using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed class SettingsAndRefreshTests
{
    [Fact]
    public void Ipv4OnlyDefaultsForOldSettingsPersistsAndTriggersReconnect()
    {
        var path = Path.Combine(Path.GetTempPath(), "DiTunnel-ipv4-" + Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, "{\"Theme\":\"dark\"}");
            var settings = UserSettings.Load(path);
            Assert.False(settings.RefreshSubscriptionsDirectly);
            Assert.True(settings.Ipv4Only);
            Assert.True(settings.GetConnectionPolicy().Ipv4Only);
            var fingerprint = settings.NetworkSettingsFingerprint();
            settings.Ipv4Only = false;
            Assert.NotEqual(fingerprint, settings.NetworkSettingsFingerprint());
            settings.RefreshSubscriptionsDirectly = true;
            settings.Save(path);
            Assert.False(UserSettings.Load(path).Ipv4Only);
            Assert.True(UserSettings.Load(path).RefreshSubscriptionsDirectly);
        }
        finally { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!); }
    }

    [Theory]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task DirectRefreshUsesItsOwnHttpClientAndKeepsOldServersOnFailure(ReleaseTarget target)
    {
        var store = new Store();
        var handler = new SubscriptionHandler();
        var settings = new UserSettings { RefreshSubscriptionsDirectly = true };
        var vm = new MainViewModel(null, store, platform: PlatformFor(target),
            selectionSettings: settings, persistSelection: () => { },
            directSubscriptionClient: () => new HttpClient(handler, disposeHandler: false));
        try
        {
            await vm.RefreshSubscriptionsOnStartupAsync();
            Assert.Equal([new Uri("https://example.com/sub")], handler.Requests);
            Assert.Contains(store.Items, profile => profile.Name == "Fresh");
            handler.Fail = true;
            await vm.RefreshSelectedSubscriptionAsync();
            Assert.Equal(2, handler.Requests.Count);
            Assert.Contains("Прямое обновление подписок недоступно.", vm.SubscriptionStatus);
            Assert.Contains(store.Items, profile => profile.Name == "Fresh");
        }
        finally { await vm.ShutdownAsync(); handler.Dispose(); }
    }

    private static AppPlatform PlatformFor(ReleaseTarget target) => target switch
    {
        ReleaseTarget.AndroidArm64 => AppPlatform.Android,
        ReleaseTarget.LinuxX64 => AppPlatform.Linux,
        _ => AppPlatform.Windows
    };

    [Fact]
    public async Task InitialImportUsesThePlatformSubscriptionClient()
    {
        var store = new Store();
        using var handler = new SubscriptionHandler();
        var vm = new MainViewModel(null, store, platform: AppPlatform.Android,
            selectionSettings: new UserSettings(), persistSelection: () => { },
            subscriptionClient: () => new HttpClient(handler, disposeHandler: false));
        try
        {
            vm.ImportText = "https://example.com/new";
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Equal([new Uri("https://example.com/new")], handler.Requests);
            Assert.Contains(store.Items, profile => profile.Name == "Fresh");
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshChoosesTheRequestedRouteAndKeepsOldServersAfterFailure(bool direct)
    {
        var store = new Store();
        using var routed = new SubscriptionHandler();
        using var physical = new SubscriptionHandler();
        var vm = new MainViewModel(null, store, platform: AppPlatform.Android,
            selectionSettings: new UserSettings { RefreshSubscriptionsDirectly = direct }, persistSelection: () => { },
            directSubscriptionClient: () => new HttpClient(physical, disposeHandler: false),
            subscriptionClient: () => new HttpClient(routed, disposeHandler: false));
        try
        {
            await vm.RefreshSubscriptionsOnStartupAsync();
            var selected = direct ? physical : routed;
            Assert.Single(selected.Requests);
            Assert.Empty((direct ? routed : physical).Requests);
            selected.Fail = true;
            await vm.RefreshSelectedSubscriptionAsync();
            Assert.Equal(2, selected.Requests.Count);
            Assert.Contains(store.Items, profile => profile.Name == "Fresh");
        }
        finally { await vm.ShutdownAsync(); }
    }

    private sealed class SubscriptionHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public bool Fail { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            if (Fail) throw new HttpRequestException();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("vless://00000000-0000-0000-0000-000000000001@example.com:443#Fresh")
            });
        }
    }

    [Theory]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task ProtectedDesktopDoesNotOpenADirectSubscriptionClient(ReleaseTarget target)
    {
        var store = new Store();
        var platform = PlatformFor(target);
        var vm = new MainViewModel(new ProtectedEngine(), store, platform: platform,
            selectionSettings: new UserSettings { RefreshSubscriptionsDirectly = true }, persistSelection: () => { },
            directSubscriptionClient: () => throw new InvalidOperationException());
        try
        {
            await vm.RefreshSubscriptionsAsync();
            Assert.Equal("Прямое обновление подписок заблокировано защитой VPN.", vm.SubscriptionStatus);
            Assert.Contains(store.Items, profile => profile.Name == "Old");
        }
        finally { await vm.ShutdownAsync(); }
    }

    private sealed class ProtectedEngine : IProfileVpnEngine
    {
        public VpnStatus Status => VpnStatus.Disconnected;
        public bool RequiresAdministrator => false;
        public bool IsNetworkProtectionActive => true;
        public event EventHandler<VpnStatus>? StatusChanged { add { } remove { } }
        public Task ConnectAsync(ImportedProfile profile, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void AndroidPackageDisplayReversesLabelsWithoutChangingIdsUsedForRouting()
    {
        const string package = "ru.cian.main";
        Assert.Equal("main.cian.ru", ApplicationSelectionPresets.DisplayId(package, ReleaseTarget.AndroidArm64));
        Assert.Equal(package, ApplicationSelectionPresets.DisplayId(package, ReleaseTarget.LinuxX64));
        Assert.Equal([package], ApplicationSelectionPresets.Select(SplitTunnelMode.BypassSelected, [new(package, "Cian")]));
    }
    private sealed class Store : IProfileStore
    {
        public List<ImportedProfile> Items = [new("Old", "VLESS", "old", "sub", "Subscription", "https://example.com/sub"), new("Manual", "SS", "manual", "manual", "Manual")];
        public bool Fail;
        public int SaveLibraryCalls { get; private set; }
        public EmptySubscription[] EmptySubscriptions { get; private set; } = [];
        public IReadOnlyList<ImportedProfile> Load() => Items;
        public void Save(IEnumerable<ImportedProfile> profiles) { if (Fail) throw new IOException(); Items = profiles.ToList(); }
        public ProfileLibrary LoadLibrary() => new(Items.ToArray(), EmptySubscriptions);
        public void SaveLibrary(ProfileLibrary library)
        {
            SaveLibraryCalls++;
            Save(library.Profiles);
            EmptySubscriptions = library.EmptySubscriptions;
        }
    }
    [Fact] public async Task RefreshReplacesSnapshotButKeepsManualProfiles()
    {
        var store = new Store(); var vm = new MainViewModel(null, store);
        await vm.RefreshSubscriptionsAsync((_, _) => Task.FromResult<IReadOnlyList<ImportedProfile>>([new("New", "VLESS", "new")]));
        Assert.Equal(2, store.Items.Count);
        Assert.DoesNotContain(store.Items, p => p.Content == "old");
        Assert.Contains(store.Items, p => p.Content == "manual");
        Assert.Equal("sub", vm.SelectedProfile!.Profile.SourceId);
        Assert.Equal("https://example.com/sub", vm.SelectedProfile.Profile.SourceUrl);
    }

    [Fact]
    public async Task RefreshSelectedPreservesOtherSourcesAndResetsResultsForReturningServers()
    {
        var store = new Store();
        store.Items.Add(new("Second", "VLESS", "second", "sub2", "Subscription 2", "https://example.com/sub2"));
        var vm = new MainViewModel(null, store, new TimeoutProbe());
        try
        {
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "sub");
            await vm.ProbeSelectedCommand.ExecuteAsync(null);
            Assert.Equal("HTTPS · Тайм-аут", Assert.Single(vm.Profiles).ProbeText);

            var requests = new List<string>();
            Task<IReadOnlyList<ImportedProfile>> Download(string url, CancellationToken _)
            {
                requests.Add(url);
                var profile = requests.Count == 1 ? new ImportedProfile("New", "VLESS", "new") : new("Old", "VLESS", "old");
                return Task.FromResult<IReadOnlyList<ImportedProfile>>([profile]);
            }

            await vm.RefreshSelectedSubscriptionAsync(Download);
            await vm.RefreshSelectedSubscriptionAsync(Download);

            Assert.Equal(["https://example.com/sub", "https://example.com/sub"], requests);
            Assert.Contains(store.Items, profile => profile.Content == "second");
            Assert.Equal("Не проверен", Assert.Single(vm.Profiles).ProbeText);
            Assert.False(vm.CanRemoveUnavailable);
            Assert.Equal("Подписка успешно обновлена", vm.RefreshToast);
        }
        finally { await vm.ShutdownAsync(); }
    }

    private sealed class TimeoutProbe : IServerProbe
    {
        public Task<ServerProbeResult> ProbeAsync(ImportedProfile profile, CancellationToken cancellationToken = default,
            ServerProbeMode mode = ServerProbeMode.Fast)
            => Task.FromResult(ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 100));
    }

    [Theory]
    [InlineData(ReleaseTarget.AndroidArm64, true)]
    [InlineData(ReleaseTarget.WindowsX64, true)]
    [InlineData(ReleaseTarget.LinuxX64, true)]
    [InlineData(ReleaseTarget.AndroidArm64, false)]
    public async Task RemovingLastServerKeepsSubscriptionAcrossRestart(ReleaseTarget target, bool filter)
    {
        var store = new Store();
        var platform = PlatformFor(target);
        var settings = new UserSettings { SelectedSourceId = "sub" };
        var vm = new MainViewModel(null, store, new TimeoutProbe(), platform: platform,
            selectionSettings: settings, persistSelection: () => { });
        try
        {
            Assert.Equal("sub", vm.SelectedGroup?.Id);
            if (filter)
            {
                await vm.ProbeAllCommand.ExecuteAsync(null);
                vm.RemoveUnavailableCommand.Execute(null);
            }
            else vm.RemoveProfileCommand.Execute(null);

            Assert.Empty(vm.Profiles);
            Assert.Equal("sub", vm.SelectedGroup?.Id);
            Assert.True(vm.IsSelectedSubscriptionEmpty);
            Assert.True(vm.CanRefreshSelectedSubscription);
            Assert.True(vm.CanShareSubscription);
            Assert.False(vm.CanShareServer);
            Assert.False(vm.CanProbeAll);
            Assert.Equal(new EmptySubscription("sub", "Subscription", "https://example.com/sub"),
                Assert.Single(store.EmptySubscriptions));
        }
        finally { await vm.ShutdownAsync(); }

        var reopened = new MainViewModel(null, store, platform: platform,
            selectionSettings: settings, persistSelection: () => { });
        try
        {
            Assert.Equal("sub", reopened.SelectedGroup?.Id);
            Assert.Equal("https://example.com/sub", reopened.SelectedSubscriptionUrl);
            Assert.True(reopened.IsSelectedSubscriptionEmpty);
            Assert.True(reopened.CanShareSubscription);
            var backgroundRequests = 0;
            await reopened.RefreshSubscriptionsOnStartupAsync((_, _) =>
            {
                backgroundRequests++;
                throw new InvalidOperationException();
            });
            Assert.Equal(0, backgroundRequests);
            Assert.True(reopened.IsSelectedSubscriptionEmpty);
            if (filter)
            {
                await reopened.RefreshSelectedSubscriptionAsync((url, _) =>
                {
                    Assert.Equal("https://example.com/sub", url);
                    return Task.FromResult<IReadOnlyList<ImportedProfile>>([new("Fresh", "VLESS", "fresh")]);
                });
                Assert.Equal("Не проверен", Assert.Single(reopened.Profiles).ProbeText);
                Assert.Empty(store.EmptySubscriptions);
                Assert.False(reopened.IsSelectedSubscriptionEmpty);
            }
            else
            {
                reopened.RemoveGroupCommand.Execute(null);
                Assert.DoesNotContain(reopened.Groups, group => group.Id == "sub");
                Assert.Empty(store.EmptySubscriptions);
            }
        }
        finally { await reopened.ShutdownAsync(); }
    }

    [Fact] public async Task FailedDownloadOrSaveNeverDestroysSnapshot()
    {
        var store = new Store(); var vm = new MainViewModel(null, store);
        try
        {
            var selected = vm.SelectedProfile;
            await vm.RefreshSubscriptionsAsync((_, _) => throw new HttpRequestException());
            Assert.Same(selected, vm.SelectedProfile);
            Assert.Equal(0, store.SaveLibraryCalls);
            Assert.Equal("#d9c8324a", vm.RefreshToastBackground.ToString());
            store.Fail = true;
            await vm.RefreshSubscriptionsAsync((_, _) => Task.FromResult<IReadOnlyList<ImportedProfile>>([new("New", "VLESS", "new")]));
            Assert.Same(selected, vm.SelectedProfile);
            Assert.Equal(1, store.SaveLibraryCalls);
            Assert.Contains("Не удалось обновить: 1", vm.SubscriptionStatus);
            Assert.False(vm.IsBusy);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Fact]
    public async Task StartupRefreshDoesNotRestoreDeletedSource()
    {
        var store = new Store();
        store.Items.Add(new("Second", "VLESS", "second", "sub2", "Subscription 2", "https://example.com/sub2"));
        var vm = new MainViewModel(null, store, selectionSettings: new UserSettings(), persistSelection: () => { });
        var download = new TaskCompletionSource<IReadOnlyList<ImportedProfile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var refresh = vm.RefreshSubscriptionsOnStartupAsync((_, _) => download.Task);
            Assert.Equal("sub", vm.SelectedGroup?.Id);
            vm.RemoveGroupCommand.Execute(null);
            download.SetResult([new("Fresh", "VLESS", "fresh")]);
            await refresh;

            Assert.DoesNotContain(vm.Groups, group => group.Id == "sub");
            Assert.Equal("fresh", Assert.Single(store.Items, profile => profile.SourceId == "sub2").Content);
            Assert.Equal(2, store.SaveLibraryCalls);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Fact]
    public async Task ShutdownCancelsRefreshBeforeAnySourceIsSaved()
    {
        var store = new Store();
        store.Items.Add(new("Second", "VLESS", "second", "sub2", "Subscription 2", "https://example.com/sub2"));
        var vm = new MainViewModel(null, store, selectionSettings: new UserSettings(), persistSelection: () => { });
        var download = new TaskCompletionSource<IReadOnlyList<ImportedProfile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = vm.RefreshSubscriptionsAsync((url, _) => url.EndsWith("/sub2")
            ? download.Task : Task.FromResult<IReadOnlyList<ImportedProfile>>([new("Fresh", "VLESS", "fresh")]));

        await vm.ShutdownAsync();
        await refresh.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, store.SaveLibraryCalls);
        Assert.Equal(["old", "manual", "second"], store.Items.Select(profile => profile.Content));
    }

    [Fact]
    public async Task RefreshOfUnchangedSubscriptionKeepsSelectionWithoutSavingOrRebuildingGroups()
    {
        var store = new Store();
        store.Items.Add(new("Selected", "VLESS", "selected", "sub", "Subscription", "https://example.com/sub"));
        var vm = new MainViewModel(null, store, selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            var rows = vm.Profiles.ToArray();
            vm.SelectedProfile = rows[1];
            var changes = 0;
            var groupChanges = 0;
            vm.Profiles.CollectionChanged += (_, _) => changes++;
            vm.Groups.CollectionChanged += (_, _) => groupChanges++;
            store.Fail = true;

            await vm.RefreshSubscriptionsAsync((_, _) =>
                Task.FromResult<IReadOnlyList<ImportedProfile>>([new("Old", "VLESS", "old"), new("Selected", "VLESS", "selected")]));

            Assert.Equal(0, changes);
            Assert.Equal(0, groupChanges);
            Assert.Equal(0, store.SaveLibraryCalls);
            Assert.Equal("Подписки успешно обновлены: 1", vm.RefreshToast);
            Assert.Equal(rows, vm.Profiles);
            Assert.Same(rows[1], vm.SelectedProfile);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshWritesUpdatedUsageAndReportsUnchangedSourceAsSuccessful(bool failSave)
    {
        var store = new Store { Fail = failSave };
        var previousUsage = new SubscriptionUsage(0, 1, 10, null);
        var currentUsage = new SubscriptionUsage(0, 2, 10, 4_000_000_000L);
        store.Items.Add(new("Second", "VLESS", "second", "sub2", "Subscription 2", "https://example.com/sub2", previousUsage));
        var vm = new MainViewModel(null, store, selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            var groups = vm.Groups.ToArray();
            var groupChanges = 0;
            vm.Groups.CollectionChanged += (_, _) => groupChanges++;
            await vm.RefreshSubscriptionsAsync((url, _) => Task.FromResult<IReadOnlyList<ImportedProfile>>(
                url.EndsWith("/sub2", StringComparison.Ordinal)
                    ? [new("Second", "VLESS", "second", Usage: currentUsage)]
                    : [new("Old", "VLESS", "old")]));

            Assert.Equal(1, store.SaveLibraryCalls);
            Assert.Equal(0, groupChanges);
            Assert.Same(groups[2], vm.Groups[2]);
            Assert.Equal(failSave ? previousUsage : currentUsage, Assert.Single(store.Items, profile => profile.SourceId == "sub2").Usage);
            Assert.Equal(failSave ? "Обновлено: 1. Не удалось обновить: 1" : "Подписки успешно обновлены: 2", vm.RefreshToast);
        }
        finally { await vm.ShutdownAsync(); }
    }
    [Fact] public async Task AutomaticStartupRefreshKeepsFailureSilent()
    {
        var store = new Store(); var vm = new MainViewModel(null, store);

        await vm.RefreshSubscriptionsOnStartupAsync((_, _) => throw new HttpRequestException());

        Assert.False(vm.IsRefreshToastVisible);
        Assert.Equal("old", vm.SelectedProfile!.Profile.Content);
        Assert.Contains("Не удалось обновить: 1", vm.SubscriptionStatus);
    }

    [Fact]
    public async Task StartupDownloadLeavesConnectAvailable()
    {
        var vm = new MainViewModel(new RefreshTestEngine(), new Store());
        var download = new TaskCompletionSource<IReadOnlyList<ImportedProfile>>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var refresh = vm.RefreshSubscriptionsOnStartupAsync((_, _) => download.Task);
            Assert.True(vm.CanConnect);
            Assert.False(vm.CanRefreshSubscriptions);
            Assert.Equal("old", vm.SelectedProfile!.Profile.Content);
            download.SetResult([new("New", "VLESS", "new")]);
            await refresh;
            Assert.True(vm.CanConnect);
            Assert.True(vm.CanRefreshSubscriptions);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Fact]
    public async Task StartupRefreshKeepsRunningServerWhenItsSourceReplacesIt()
    {
        var store = new Store();
        var running = store.Items[0];
        var usage = new SubscriptionUsage(0, 1, 10, null);
        var engine = new RefreshTestEngine(running);
        var vm = new MainViewModel(engine, store, platform: AppPlatform.Windows,
            selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "manual");
            var selected = vm.SelectedProfile;

            await vm.RefreshSubscriptionsOnStartupAsync((_, _) =>
                Task.FromResult<IReadOnlyList<ImportedProfile>>([new("New", "VLESS", "new", Usage: usage)]));

            Assert.Same(selected, vm.SelectedProfile);
            Assert.Equal("manual", vm.SelectedGroup?.Id);
            Assert.Equal(VpnConnectionState.Connected, vm.ConnectionState);
            Assert.Equal(running with { Usage = usage }, vm.RunningProfile);
            Assert.DoesNotContain(store.Items, profile => profile.Content == running.Content);
            Assert.Equal(0, engine.ConnectionChanges);
        }
        finally { await vm.ShutdownAsync(); }
    }

    private sealed class RefreshTestEngine(ImportedProfile? running = null) : IProfileVpnEngine
    {
        public VpnStatus Status => running is null ? VpnStatus.Disconnected : new(VpnConnectionState.Connected);
        public ImportedProfile? ActiveProfile => running;
        public int ConnectionChanges { get; private set; }
        public bool RequiresAdministrator => false;
        public event EventHandler<VpnStatus>? StatusChanged { add { } remove { } }
        public Task ConnectAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
        {
            ConnectionChanges++;
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            ConnectionChanges++;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact] public async Task RefreshDistinguishesInvalidSubscriptionsFromDownloadFailures()
    {
        var store = new Store();
        store.Items.Add(new("Second", "VLESS", "second", "sub2", "Subscription 2", "https://example.com/sub2"));
        var vm = new MainViewModel(null, store);
        try
        {
            await vm.RefreshSubscriptionsAsync((url, _) => Task.FromException<IReadOnlyList<ImportedProfile>>(url.EndsWith("/sub2")
                ? new FormatException("synthetic subscription data")
                : new HttpRequestException("synthetic subscription address")));

            Assert.Contains("Ошибки формата: 1", vm.SubscriptionStatus);
            Assert.Contains("Ошибки загрузки: 1", vm.SubscriptionStatus);
            Assert.DoesNotContain("synthetic subscription", vm.SubscriptionStatus);
            Assert.Equal(new[] { "old", "manual", "second" }, store.Items.Select(profile => profile.Content));
        }
        finally { await vm.ShutdownAsync(); }
    }
    [Fact] public async Task RefreshDownloadsSourcesConcurrentlyAndKeepsFailedSource()
    {
        var store = new Store { Items = Enumerable.Range(0, 6).Select(index =>
            new ImportedProfile($"Old {index}", "VLESS", $"old-{index}", $"sub-{index}", $"Sub {index}", $"https://example.com/{index}")).ToList() };
        var vm = new MainViewModel(null, store);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = 0; var maximum = 0;
        try
        {
            var refresh = vm.RefreshSubscriptionsAsync(async (url, token) =>
            {
                var count = Interlocked.Increment(ref current);
                maximum = Math.Max(maximum, count);
                if (count == 4) fourStarted.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(token);
                    if (url.EndsWith("/2")) throw new HttpRequestException();
                    return new ImportedProfile[] { new("New", "VLESS", "new-" + url) };
                }
                finally { Interlocked.Decrement(ref current); }
            });
            await fourStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(4, maximum);
            release.TrySetResult();
            await refresh;
            Assert.Equal(6, store.Items.Count);
            Assert.Equal(1, store.SaveLibraryCalls);
            Assert.Contains(store.Items, item => item.Content == "old-2");
            Assert.Equal(5, store.Items.Count(item => item.Content.StartsWith("new-")));
            Assert.True(vm.IsRefreshToastVisible);
            Assert.Equal("Обновлено: 5. Не удалось обновить: 1", vm.RefreshToast);
        }
        finally { release.TrySetResult(); await vm.ShutdownAsync(); }
    }
    [Fact] public void WindowPlacementRespectsSideTaskbarAndDpi()
    {
        var work = new PixelRect(80, 0, 1840, 1080);
        var initial = WindowLayout.Fit(null, work, 1.25);
        Assert.Equal(1000, initial.X);
        Assert.Equal(736, initial.Width);
        var moved = WindowLayout.Fit(new(-4000, -500, 4000, 3000, true), work, 1.25);
        Assert.Equal(80, moved.X); Assert.Equal(0, moved.Y);
        Assert.True(moved.Height * 1.25 + 50 <= work.Height);
        Assert.True(moved.Maximized);
        var compact = WindowLayout.Fit(new(100, 100, 100, 100, false), new PixelRect(0, 0, 1920, 1080), 1);
        Assert.Equal(360, compact.Width);
        Assert.Equal(500, compact.Height);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void LegacyStrictFlagDoesNotChangeUnifiedAdBlocking(bool enabled, bool legacyStrict)
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
            {
                BlockAdsEnabled = enabled, StrictAdBlockingEnabled = legacyStrict
            }));
            var loaded = UserSettings.Load(path);
            Assert.Equal(enabled, loaded.BlockAdsEnabled);
            Assert.Equal(new UserSettings { BlockAdsEnabled = enabled }.NetworkSettingsFingerprint(),
                loaded.NetworkSettingsFingerprint());
            loaded.Save(path);
            Assert.DoesNotContain("StrictAdBlockingEnabled", File.ReadAllText(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void SettingsRoundTripAndInvalidValuesFallBack()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            new UserSettings { Theme = "light", Language = "en", CloseAction = "hide", KillSwitchEnabled = true, BlockAdsEnabled = true, AllowLocalNetwork = true, StartWithWindows = true, AutoConnect = true, Window = new(10, 20, 600, 700, true) }.Save(path);
            var loaded = UserSettings.Load(path); Assert.Equal("en", loaded.Language); Assert.Equal("light", loaded.Theme); Assert.True(loaded.Window!.Maximized); Assert.True(loaded.GetConnectionPolicy().KillSwitchEnabled); Assert.True(loaded.BlockAdsEnabled); Assert.True(loaded.GetConnectionPolicy().AutoConnect);
            File.WriteAllText(path, "{\"Language\":\"bad\",\"Theme\":\"bad\"}");
            Assert.Equal("ru", UserSettings.Load(path).Language); Assert.Equal("system", UserSettings.Load(path).Theme);
            File.WriteAllText(path, "broken"); Assert.Equal("ask", UserSettings.Load(path).CloseAction);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FirstWindowsLaunchFillsRightHalfOfWorkAreaAtFractionalDpi()
    {
        var work = new PixelRect(-1840, 40, 1841, 1040);
        var initial = WindowLayout.Fit(null, work, 1.25, windows: true);
        Assert.Equal(work.X + 920, initial.X);
        Assert.Equal(work.Y, initial.Y);
        Assert.Equal(work.Right, initial.X + (int)Math.Round(initial.Width * 1.25));
        Assert.Equal(work.Bottom, initial.Y + (int)Math.Round(initial.Height * 1.25));
        Assert.True(initial.UsesVisibleFrame);
        Assert.False(initial.Maximized);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SavedWindowsPlacementKeepsNormalBoundsAndWindowMode(bool maximized, bool fullScreen)
    {
        var settings = new UserSettings
        {
            Window = new(250, 150, 640, 580, maximized) { FullScreen = fullScreen, UsesVisibleFrame = true }
        };
        var restored = System.Text.Json.JsonSerializer.Deserialize<UserSettings>(System.Text.Json.JsonSerializer.Serialize(settings))!;
        Assert.Equal(settings.Window, WindowLayout.Fit(restored.Window, new PixelRect(0, 0, 1920, 1080), 1.25, windows: true));
    }

    [Fact] public void SplitTunnelRulesAreStoredSeparatelyForBothModes()
    {
        var settings = new UserSettings();
        settings.SetSplitTunnelRules(SplitTunnelMode.BypassSelected, ["direct.example"], ["direct.app"]);
        settings.SetSplitTunnelRules(SplitTunnelMode.ProxySelected, ["proxy.example"], ["proxy.app"]);

        Assert.Equal(["direct.example"], settings.GetSplitTunnelRules(SplitTunnelMode.BypassSelected).Domains);
        Assert.Equal(["direct.app"], settings.GetSplitTunnelRules(SplitTunnelMode.BypassSelected).Processes);
        Assert.Equal(["proxy.example"], settings.GetSplitTunnelRules(SplitTunnelMode.ProxySelected).Domains);
        Assert.Equal(["proxy.app"], settings.GetSplitTunnelRules(SplitTunnelMode.ProxySelected).Processes);
    }

    [Fact] public void LegacySplitTunnelRulesAreMigratedToTheirSelectedMode()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{\"SplitTunnelMode\":2,\"SplitTunnelDomains\":[\"proxy.example\"],\"SplitTunnelProcesses\":[\"proxy.app\"]}");

            var loaded = UserSettings.Load(path);

            Assert.Equal(["proxy.example"], loaded.ProxySelectedSplitTunnelDomains);
            Assert.Equal(["proxy.app"], loaded.ProxySelectedSplitTunnelProcesses);
            Assert.Empty(loaded.BypassSplitTunnelDomains);
            Assert.Empty(loaded.BypassSplitTunnelProcesses);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public void ExecutableSelectionReachesPolicyAndTriggersNetworkSettingsChange(SplitTunnelMode mode)
    {
        var settings = new UserSettings { SplitTunnelMode = mode };
        settings.SetSplitTunnelRules(mode, ["example.com"], []);
        var before = settings.NetworkSettingsFingerprint();
        const string executable = @"C:\Users\tester\AppData\Local\Vivaldi\Application\vivaldi.exe";
        settings.SetSplitTunnelRules(mode, ["example.com"], [executable]);

        var policy = settings.GetSplitTunnelPolicy();
        Assert.Equal(mode, policy.Mode);
        Assert.Equal([executable], policy.Processes);
        Assert.NotEqual(before, settings.NetworkSettingsFingerprint());
        // A policy passed to a running operation must remain a snapshot of its settings.
        settings.GetSplitTunnelRules(mode).Processes.Clear();
        Assert.Equal([executable], policy.Processes);
        Assert.Equal(before, settings.NetworkSettingsFingerprint());
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public void CyrillicRulesStayReadableAfterSaveButReachRoutingAsAscii(SplitTunnelMode mode)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "settings.json");
            var settings = new UserSettings { SplitTunnelMode = mode };
            settings.SetSplitTunnelRules(mode, ["рф", "xn--p1ai", "https://ПРИМЕР.РФ/path", "192.0.2.40"], []);
            var fingerprint = settings.NetworkSettingsFingerprint();
            settings.Save(path);
            var loaded = UserSettings.Load(path);

            Assert.Equal(new[] { "рф", "пример.рф", "192.0.2.40" }, loaded.GetSplitTunnelRules(mode).Domains);
            Assert.Equal(new[] { "xn--p1ai", "xn--e1afmkfd.xn--p1ai", "192.0.2.40" }, loaded.GetSplitTunnelPolicy().Domains);
            Assert.Equal(fingerprint, loaded.NetworkSettingsFingerprint());
            // Existing settings in ASCII and the readable spelling are the same
            // routing policy, so merely opening the editor must not reconnect VPN.
            loaded.GetSplitTunnelRules(mode).Domains[0] = "xn--p1ai";
            Assert.Equal(fingerprint, loaded.NetworkSettingsFingerprint());
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact] public void ChatGptAndCodexHelpersAreAutoSelectedTogether()
    {
        InstalledApplication[] installed =
        [
            new(@"C:\Program Files\WindowsApps\OpenAI.Codex_26.930.2377.0_x64__publisher\app\ChatGPT.exe", "Codex"),
            new(@"C:\Users\tester\AppData\Local\OpenAI\Codex\bin\version\codex.exe", "Codex CLI"),
            new(@"C:\Tools\codex.exe", "codex"),
            new(@"C:\Program Files\nodejs\node.exe", "Node.js"),
            new(@"C:\Windows\System32\cmd.exe", "Windows Command Processor")
        ];
        Assert.Equal(installed.Take(3).Select(app => app.Id), ApplicationSelectionPresets.Select(SplitTunnelMode.ProxySelected, installed));
        Assert.Empty(ApplicationSelectionPresets.Select(SplitTunnelMode.BypassSelected, installed));
    }

    [Fact] public void InactiveRulesDoNotRestartProxyAllOrTheOtherSplitMode()
    {
        var settings = new UserSettings { SplitTunnelMode = SplitTunnelMode.ProxyAll };
        var draft = new SplitTunnelRulesDraft(settings);
        var all = settings.NetworkSettingsFingerprint();
        draft.Capture(SplitTunnelMode.BypassSelected, "direct.example", ["direct.exe"]);
        draft.ApplyTo(settings, SplitTunnelMode.ProxyAll);
        Assert.Equal(all, settings.NetworkSettingsFingerprint());
        draft.ApplyTo(settings, SplitTunnelMode.BypassSelected);
        var bypass = settings.NetworkSettingsFingerprint();
        draft.Capture(SplitTunnelMode.ProxySelected, "proxy.example\nproxy.example", ["proxy.exe"]);
        draft.ApplyTo(settings, SplitTunnelMode.BypassSelected);
        Assert.Equal(bypass, settings.NetworkSettingsFingerprint());
        Assert.Equal(["direct.exe"], settings.GetSplitTunnelRules(SplitTunnelMode.BypassSelected).Processes);
        Assert.Equal(["proxy.exe"], settings.GetSplitTunnelRules(SplitTunnelMode.ProxySelected).Processes);
        Assert.Equal("proxy.example", draft.DomainText(SplitTunnelMode.ProxySelected));
    }

    [Fact] public void AutoSelectionRecognizesDesktopAndAndroidWorkAppsWithoutMatchingUnrelatedTeams()
    {
        InstalledApplication[] installed =
        [
            new(@"C:\Users\me\Programs\VK Teams\vkworkspace.exe", "VK WorkSpace"),
            new(@"C:\Program Files\Yandex\YandexBrowser\Application\browser.exe", "Browser"),
            new(@"C:\Apps\Saby\sbis.exe", "Saby"),
            new(@"C:\Apps\2GIS\2gis.exe", "2Гис"),
            new(@"C:\Apps\Microsoft Office\OUTLOOK.EXE", "Microsoft Outlook"),
            new(@"C:\Apps\OpenCode\opencode.exe", "OpenCode"),
            new("com.microsoft.office.outlook", "Outlook"),
            new("com.doublegis.mobile", "2GIS"),
            new(@"C:\Apps\Microsoft Teams\ms-teams.exe", "Microsoft Teams"),
            new(@"C:\Apps\ChatGPT\ChatGPT.exe", "ChatGPT"),
            new(@"C:\Apps\Claude\claude.exe", "Claude Code"),
            new(@"C:\Apps\Telegram Desktop\Telegram.exe", "Telegram"),
            new("com.google.android.youtube", "YouTube")
        ];
        Assert.Equal(installed.Take(8).Select(app => app.Id), ApplicationSelectionPresets.Select(SplitTunnelMode.BypassSelected, installed));
        Assert.Equal(installed.Skip(9).Select(app => app.Id), ApplicationSelectionPresets.Select(SplitTunnelMode.ProxySelected, installed));
    }

    [Fact] public void ApplicationAutoSelectionAddsExpectedPackagesWithoutInventingMissingOnes()
    {
        InstalledApplication[] installed =
        [
            new("com.google.android.youtube", "YouTube"),
            new("com.openai.chatgpt", "ChatGPT"),
            new("com.vivaldi.browser", "Vivaldi Browser"),
            new("com.vivaldi.browser.snapshot", "Vivaldi Snapshot"),
            new("com.mobifitness", "Fitness"),
            new("app.monobox.mobile.khanbuz", "Ханбуз"),
            new("ru.sberbankmobile", "СберБанк"),
            new("com.yandex.browser", "Яндекс Браузер"),
            new("com.example.notes", "Notes")
        ];

        Assert.Equal(["com.google.android.youtube", "com.openai.chatgpt", "com.vivaldi.browser", "com.vivaldi.browser.snapshot"], ApplicationSelectionPresets.Select(SplitTunnelMode.ProxySelected, installed));
        Assert.Equal(["com.mobifitness", "app.monobox.mobile.khanbuz", "ru.sberbankmobile", "com.yandex.browser"], ApplicationSelectionPresets.Select(SplitTunnelMode.BypassSelected, installed));
    }
    [Fact] public void BypassAutoSelectionAddsRussianSocialAppsAndRuStore()
    {
        InstalledApplication[] installed =
        [
            new("com.vkontakte.android", "ВКонтакте"),
            new("com.vk.vkvideo", "VK Видео"),
            new("ru.oneme.app", "MAX"),
            new("ru.ok.android", "Одноклассники"),
            new("ru.vk.store", "RuStore"),
            new("com.example.notes", "Notes")
        ];

        Assert.Equal(
            ["com.vkontakte.android", "com.vk.vkvideo", "ru.oneme.app", "ru.ok.android", "ru.vk.store"],
            ApplicationSelectionPresets.Select(SplitTunnelMode.BypassSelected, installed));
    }
    [Fact] public void WindowsNetworkJournalMergesAndLimitsSanitizedEntries()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var history = Path.Combine(dir, "logs"); Directory.CreateDirectory(history);
        var now = DateTimeOffset.UtcNow;
        string Line(DateTimeOffset time, string code) => $"{time:O} {code}";
        var latest = Line(now.AddSeconds(-1), "PROBE_RESULT_TIMEOUT");
        try
        {
            var archive = Path.Combine(history, "network-test.log");
            File.WriteAllLines(archive, Enumerable.Range(1, 100).Select(i => Line(now.AddSeconds(-200 + i), "STAGE_PROBE"))
                .Concat([latest, Line(now.AddDays(-4), "ERROR_STALE")]));
            File.WriteAllLines(Path.Combine(dir, "last-network.log"), [latest, Line(now, "STOPPED"),
                Line(now, "SPLIT_ADDRESS_1.2.3.4"), Line(now, "ERROR_IP 1.2.3.4"), Line(now, "https://example.test/secret"),
                "invalid-time CONNECTED", Line(now.AddHours(1), "ERROR_FUTURE")]);
            File.WriteAllText(Path.Combine(dir, "last-xray.log"), Line(now, "secret"));
            File.WriteAllText(Path.Combine(dir, "profiles.dat"), "secret");
            var report = Diagnostics.NetworkJournal(dir, now);
            Assert.Contains("102 событий", report);
            Assert.Contains("Показаны последние 96 событий.", report);
            Assert.Equal(1, report.Split("PROBE_RESULT_TIMEOUT").Length - 1);
            Assert.EndsWith("STOPPED", report);
            Assert.DoesNotContain("1.2.3.4", report);
            Assert.DoesNotContain("secret", report);
            Assert.DoesNotContain("ERROR_STALE", report);
            Assert.DoesNotContain("ERROR_FUTURE", report);
            Assert.DoesNotContain("CONNECTED", report);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void WindowsNetworkJournalWithoutHistoryIsUnavailable()
    {
        Assert.Empty(Diagnostics.NetworkJournal(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [Fact] public void DiagnosticsExportsOnlySanitizedNetworkEvents()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "last-network.log"), "2026-09-06T00:00:00Z CONNECTED\nsecret https://example.com/token\n2026-09-06T00:00:01Z ERROR_STAGE_DNS\n");
            File.WriteAllText(Path.Combine(dir, "profiles.dat"), "secret");
            File.WriteAllText(Path.Combine(dir, "taskbar-icon.log"), "2026-10-17T00:00:00Z STAGE_SHELL_ICON_READY\nsecret https://example.test/private\n");
            var output = Path.Combine(dir, "export.zip"); Diagnostics.Export(output, dir);
            using var zip = ZipFile.OpenRead(output);
            Assert.Equal(3, zip.Entries.Count);
            using var reader = new StreamReader(zip.GetEntry("last-network.log")!.Open()); var text = reader.ReadToEnd();
            Assert.Contains("CONNECTED", text); Assert.DoesNotContain("secret", text);
            using var shellReader = new StreamReader(zip.GetEntry("taskbar-icon.log")!.Open());
            var shellText = shellReader.ReadToEnd();
            Assert.Contains("STAGE_SHELL_ICON_READY", shellText); Assert.DoesNotContain("secret", shellText);
        }
        finally { Directory.Delete(dir, true); }
    }
}
