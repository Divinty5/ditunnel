using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed partial class UpdateAndDefaultsTests
{
    [Fact]
    public void MigrationAndAutomaticInstallPreferenceSurviveSettingsReload()
    {
        var path = Path.Combine(Path.GetTempPath(), "DiTunnel-defaults-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"CheckForUpdatesAutomatically\":true}");
            var settings = UserSettings.Load(path);
            Assert.False(settings.InstallUpdatesAutomatically);
            Assert.True(settings.OnlyStableUpdates);
            Assert.False(settings.SplitTunnelDefaultsApplied);
            Assert.True(settings.ApplySplitTunnelDefaults([new("outlook.exe", "Outlook")]));
            settings.InstallUpdatesAutomatically = true;
            settings.OnlyStableUpdates = false;
            settings.Save(path);
            var reloaded = UserSettings.Load(path);
            Assert.True(reloaded.InstallUpdatesAutomatically);
            Assert.False(reloaded.OnlyStableUpdates);
            Assert.True(reloaded.SplitTunnelDefaultsApplied);
            Assert.Equal(SplitTunnelMode.BypassSelected, reloaded.SplitTunnelMode);
            Assert.Equal(new[] { "outlook.exe" }, reloaded.BypassSplitTunnelProcesses);
            Assert.False(reloaded.ApplySplitTunnelDefaults([new("saby.exe", "Saby")]));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void DisabledSplitModeIsMigratedOnceWithoutLosingSelections()
    {
        var settings = new UserSettings { BypassSplitTunnelProcesses = ["custom.exe"], BypassSplitTunnelDomains = ["example.com"],
            ProxySelectedSplitTunnelProcesses = ["proxy.exe"] };
        Assert.True(settings.ApplySplitTunnelDefaults([new("outlook.exe", "Outlook"), new("custom.exe", "Custom")]));
        Assert.Equal(SplitTunnelMode.BypassSelected, settings.SplitTunnelMode);
        Assert.Equal(new[] { "custom.exe", "outlook.exe" }, settings.BypassSplitTunnelProcesses);
        Assert.Equal(new[] { "example.com" }, settings.BypassSplitTunnelDomains);
        Assert.Equal(new[] { "proxy.exe" }, settings.ProxySelectedSplitTunnelProcesses);
        settings.SplitTunnelMode = SplitTunnelMode.ProxyAll;
        settings.BypassSplitTunnelProcesses.Clear();
        Assert.False(settings.ApplySplitTunnelDefaults([new("outlook.exe", "Outlook")]));
        Assert.Equal(SplitTunnelMode.ProxyAll, settings.SplitTunnelMode);
        Assert.Empty(settings.BypassSplitTunnelProcesses);
    }

    [Theory]
    [InlineData(SplitTunnelMode.BypassSelected)]
    [InlineData(SplitTunnelMode.ProxySelected)]
    public void ExistingSplitModeAndItsSelectionsArePreserved(SplitTunnelMode mode)
    {
        var settings = new UserSettings { SplitTunnelMode = mode, BypassSplitTunnelProcesses = ["custom.exe"],
            ProxySelectedSplitTunnelProcesses = ["telegram.exe"] };
        Assert.False(settings.ApplySplitTunnelDefaults([new("outlook.exe", "Outlook")]));
        Assert.Equal(mode, settings.SplitTunnelMode);
        Assert.Equal(new[] { "custom.exe" }, settings.BypassSplitTunnelProcesses);
        Assert.Equal(new[] { "telegram.exe" }, settings.ProxySelectedSplitTunnelProcesses);
        Assert.True(settings.SplitTunnelDefaultsApplied);
    }

    private static readonly AppRelease Release = new(new Version(99, 0, 0), "https://github.com/Divinty5/ditunnel/releases",
        "https://example.com/setup.exe", "https://example.com/setup.exe.sha256");
    [Fact]
    public async Task LaterPromptsAgainOnEachLaunchEvenForPreviouslySkippedVersion()
    {
        var settings = new UserSettings { SkippedUpdateVersion = "99.0.0", CheckForUpdatesAutomatically = false };
        var installer = new Installer();
        int prompts = 0;
        for (int i = 0; i < 2; i++)
            await UpdateFlow.CheckCoreAsync(new MainViewModel(null, new EmptyStore()), false, settings, installer,
                () => Task.FromResult(new ReleaseCheckResult("Update", Release)), (_, _) => { prompts++; return Task.FromResult<string?>("later"); });
        Assert.Equal(2, prompts);
        Assert.Equal(0, installer.Downloads);
        Assert.Equal("99.0.0", settings.SkippedUpdateVersion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticInstallDownloadsAndLaunchesWithoutPrompt(bool manual)
    {
        var installer = new Installer();
        await UpdateFlow.CheckCoreAsync(new MainViewModel(null, new EmptyStore()), manual,
            new UserSettings { InstallUpdatesAutomatically = true }, installer,
            () => Task.FromResult(new ReleaseCheckResult("Update", Release)), (_, _) => throw new Exception("Unexpected prompt"));
        Assert.Equal(1, installer.Downloads);
        Assert.Equal(1, installer.Launches);
    }

    [Fact]
    public async Task MissingChecksumNeverStartsAutomaticOrManualInstall()
    {
        var installer = new Installer();
        bool offeredInstall = true;
        await UpdateFlow.CheckCoreAsync(new MainViewModel(null, new EmptyStore()), false,
            new UserSettings { InstallUpdatesAutomatically = true }, installer,
            () => Task.FromResult(new ReleaseCheckResult("Update", Release with { ChecksumUrl = null })),
            (_, canInstall) => { offeredInstall = canInstall; return Task.FromResult<string?>("install"); });
        Assert.False(offeredInstall);
        Assert.Equal(0, installer.Downloads);
        Assert.Equal(0, installer.Launches);
    }

    [Fact]
    public async Task FailedDownloadDoesNotLaunchOrRunAfterLaunchAction()
    {
        var installer = new Installer { Fail = true };
        bool callback = false;
        await UpdateFlow.CheckCoreAsync(new MainViewModel(null, new EmptyStore()), false,
            new UserSettings { InstallUpdatesAutomatically = true }, installer,
            () => Task.FromResult(new ReleaseCheckResult("Update", Release)), (_, _) => Task.FromResult<string?>(null), () => callback = true);
        Assert.Equal(0, installer.Launches);
        Assert.False(callback);
    }

    [Fact]
    public async Task ManualCheckFromAnotherViewModelDoesNotDuplicateAnAutomaticDownload()
    {
        var download = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new Installer { DownloadResult = download.Task };
        var vm = new MainViewModel(null, new EmptyStore());
        var reopenedVm = new MainViewModel(null, new EmptyStore());
        var settings = new UserSettings { InstallUpdatesAutomatically = true };
        Task<ReleaseCheckResult> Check() => Task.FromResult(new ReleaseCheckResult("Update", Release));
        Task<string?> Prompt(AppRelease _, bool __) => throw new InvalidOperationException();
        var automatic = UpdateFlow.CheckCoreAsync(vm, false, settings, installer, Check, Prompt);
        var manual = UpdateFlow.CheckCoreAsync(reopenedVm, true, settings, installer, Check, Prompt);
        download.SetResult("checked-installer.exe");
        await automatic;
        Assert.Equal("Проверка или установка обновления уже выполняется.", await manual);
        Assert.Equal(1, installer.Downloads);
        Assert.Equal(1, installer.Launches);
        await vm.ShutdownAsync();
        await reopenedVm.ShutdownAsync();
    }

    [Fact]
    public async Task BothViewsSeeDownloadProgressAndSettingsReplaceItWithTheCurrentFailure()
    {
        var download = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new Installer { DownloadResult = download.Task };
        var vm = new MainViewModel(null, new EmptyStore());
        vm.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.Notice) && vm.Notice == "Загрузка обновления: 42%")
                reported.TrySetResult();
        };
        var update = UpdateFlow.CheckCoreAsync(vm, true, new UserSettings { InstallUpdatesAutomatically = true }, installer,
            () => Task.FromResult(new ReleaseCheckResult("Update", Release)), (_, _) => throw new InvalidOperationException());
        try
        {
            Assert.Equal("Загружаем обновление…", UpdateFlow.Status);
            installer.Progress!.Report(42);
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(vm.Notice, UpdateFlow.Status);
        }
        finally
        {
            download.SetException(new UpdateInstallException("Ошибка загрузки"));
            await update;
            await vm.ShutdownAsync();
        }
        Assert.Equal("Ошибка загрузки", UpdateFlow.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowClosesOnlyAfterInstallerCompletesSuccessfully(bool success)
    {
        var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new Installer { LaunchResult = launch.Task };
        var vm = new MainViewModel(null, new EmptyStore());
        bool closed = false;
        var update = UpdateFlow.CheckCoreAsync(vm, true, new UserSettings { InstallUpdatesAutomatically = true }, installer,
            () => Task.FromResult(new ReleaseCheckResult("Update", Release)), (_, _) => throw new InvalidOperationException(), () => closed = true);
        Assert.False(update.IsCompleted);
        Assert.False(closed);
        if (success) launch.SetResult();
        else launch.SetException(new UpdateInstallException("Ошибка apt"));
        var status = await update;
        Assert.Equal(success, closed);
        Assert.False(vm.IsBusy);
        if (!success) Assert.Equal("Ошибка apt", status);
        await vm.ShutdownAsync();
    }

    private sealed class Installer : IUpdateInstaller
    {
        public int Downloads, Launches;
        public bool Fail;
        public IProgress<int>? Progress { get; private set; }
        public Task<string> DownloadAsync(AppRelease release, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        { Downloads++; Progress = progress; return Fail ? Task.FromException<string>(new IOException()) : DownloadResult; }
        public Task LaunchAsync(string path)
        {
            Assert.Equal("checked-installer.exe", path);
            Launches++;
            return LaunchResult;
        }
        public Task LaunchResult { get; init; } = Task.CompletedTask;
        public Task<string> DownloadResult { get; init; } = Task.FromResult("checked-installer.exe");
    }
    private sealed class EmptyStore : IProfileStore
    {
        public IReadOnlyList<ImportedProfile> Load() => [];
        public void Save(IEnumerable<ImportedProfile> profiles) { }
    }
}
