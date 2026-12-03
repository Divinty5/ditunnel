using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed class ManagedTunnelRecoveryTests
{
    private sealed class Store : IProfileStore
    {
        public IReadOnlyList<ImportedProfile> Load() =>
            [new("A", "VLESS", "synthetic-a", "group", "Group"), new("B", "VLESS", "synthetic-b", "group", "Group")];
        public void Save(IEnumerable<ImportedProfile> profiles) { }
    }

    private sealed class Engine : IProfileVpnEngine
    {
        public VpnStatus Status { get; set; } = new(VpnConnectionState.Connected);
        public ImportedProfile? ActiveProfile { get; set; } = new Store().Load()[0];
        public bool ManagesTunnelHealth => true;
        public bool RequiresAdministrator => false;
        public int Starts { get; private set; }
        public event EventHandler<VpnStatus>? StatusChanged { add { } remove { } }
        public Task ConnectAsync(ImportedProfile profile, CancellationToken cancellationToken = default)
        {
            Starts++;
            ActiveProfile = profile;
            Status = new(VpnConnectionState.Error, "Synthetic exhausted operation", Probe: Failure());
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { Status = VpnStatus.Disconnected; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Probe : IServerProbe, IActiveTunnelProbe
    {
        public int TunnelChecks { get; private set; }
        public Task<ServerProbeResult> ProbeAsync(ImportedProfile profile, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast) =>
            Task.FromResult(ProbePolicy.Success(18, "HTTPS", "HTTPS", true));
        public Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken cancellationToken = default)
        {
            TunnelChecks++;
            return Task.FromResult(Failure());
        }
    }

    private static ServerProbeResult Failure() => ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000);

    [Fact]
    public async Task ManagedEngineIsTheOnlyOwnerOfBackgroundProbesAndRestarts()
    {
        var engine = new Engine();
        var probe = new Probe();
        var vm = new MainViewModel(engine, new Store(), probe, platform: AppPlatform.Android,
            selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            await vm.CheckActiveConnectionAsync(default);
            await vm.CheckActiveConnectionAsync(default);
            Assert.Equal(0, probe.TunnelChecks);
            Assert.Equal(0, engine.Starts);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task ExhaustedOperationTurnsRedAndCopiesOnlyItsLatestFailure(string platform)
    {
        var engine = new Engine();
        var target = platform == "Android" ? AppPlatform.Android : platform == "Linux" ? AppPlatform.Linux : AppPlatform.Windows;
        var vm = new MainViewModel(engine, new Store(), new Probe(), platform: target,
            selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            var profile = engine.ActiveProfile!;
            vm.ApplyEngineStatus(new(VpnConnectionState.Connected, "VPN подключён.", DelayMilliseconds: 19,
                Probe: ProbePolicy.Success(19, "HTTPS", "HTTPS", true, platform: platform)), profile);
            var failed = ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000, platform);
            engine.Status = new(VpnConnectionState.Error, "Не удалось подключиться после 10 попыток. Повторите подключение вручную.", Probe: failed);
            vm.ApplyEngineStatus(engine.Status, profile);
            Assert.Equal(VpnConnectionState.Error, vm.DisplayConnectionState);
            Assert.Equal("Не удалось подключиться", vm.StatusText);
            Assert.Equal("Подключить", vm.PowerText);
            Assert.Contains("Тип ошибки: Timeout", vm.DiagnosticText);
            Assert.Contains("Работа профиля подтверждена: нет", vm.DiagnosticText);
            Assert.DoesNotContain("Тип ошибки: None", vm.DiagnosticText);
            Assert.DoesNotContain("19 мс", vm.DiagnosticText);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Fact]
    public async Task LowestCanFailOverToOneVerifiedPeerAfterManagedRecoveryFinishes()
    {
        var engine = new Engine();
        var vm = new MainViewModel(engine, new Store(), new Probe(), platform: AppPlatform.Android,
            selectionSettings: new UserSettings { LowestMode = true }, persistSelection: () => { });
        try
        {
            vm.SelectedProfile = vm.Profiles.Single(item => item.Name == "B");
            await vm.ProbeSelectedCommand.ExecuteAsync(null);
            vm.SelectedProfile = vm.Profiles.Single(item => item.Name == "A");
            engine.Status = new(VpnConnectionState.Error, "Synthetic exhausted operation", Probe: Failure());
            vm.ConnectionState = VpnConnectionState.Error;
            await vm.TryManagedFailoverAsync();
            await vm.TryManagedFailoverAsync();
            Assert.Equal(1, engine.Starts);
            Assert.Equal("B", engine.ActiveProfile?.Name);
        }
        finally { await vm.ShutdownAsync(); }
    }
}
