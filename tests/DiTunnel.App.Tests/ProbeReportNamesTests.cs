using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed class ProbeReportNamesTests
{
    private sealed class Store : IProfileStore
    {
        internal static readonly ImportedProfile First = new("Profile A", "VLESS", "synthetic-a", "a", "Subscription A");
        internal static readonly ImportedProfile Second = new("Profile B", "VLESS", "synthetic-b", "b", "Subscription B");
        public IReadOnlyList<ImportedProfile> Load() => [First, Second];
        public void Save(IEnumerable<ImportedProfile> profiles) { }
    }

    private sealed class HoldingProbe : IServerProbe
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ServerProbeResult> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ServerProbeResult> ProbeAsync(ImportedProfile profile, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast)
        { Started.TrySetResult(); return Completed.Task.WaitAsync(cancellationToken); }
    }

    [Theory]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task SelectionChangesWhileProbeIsPendingDoNotRelabelItsReport(ReleaseTarget target)
    {
        var probe = new HoldingProbe();
        var platform = target == ReleaseTarget.AndroidArm64 ? AppPlatform.Android : target == ReleaseTarget.LinuxX64 ? AppPlatform.Linux : AppPlatform.Windows;
        var vm = new MainViewModel(null, new Store(), probe, platform: platform,
            selectionSettings: new UserSettings { SelectedSourceId = "a" }, persistSelection: () => { });
        try
        {
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "a");
            var checking = vm.ProbeSelectedCommand.ExecuteAsync(null);
            await probe.Started.Task;
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "b");
            probe.Completed.SetResult(ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000));
            await checking;
            Assert.Contains("Профиль: Profile A\nПодписка: Subscription A", vm.DiagnosticText);
            Assert.DoesNotContain("Профиль: Profile B", vm.DiagnosticText);
            Assert.DoesNotContain("Подписка: Subscription B", vm.DiagnosticText);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task ConnectionFailureAfterSuccessKeepsActualProfileAndSubscription(ReleaseTarget target)
    {
        var platform = target == ReleaseTarget.AndroidArm64 ? AppPlatform.Android : target == ReleaseTarget.LinuxX64 ? AppPlatform.Linux : AppPlatform.Windows;
        var vm = new MainViewModel(null, new Store(), platform: platform,
            selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            vm.ApplyEngineStatus(new(VpnConnectionState.Connected, "VPN подключён", Probe: ProbePolicy.Success(7, "HTTPS", "HTTPS", true)), Store.First);
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "b");
            vm.ApplyEngineStatus(new(VpnConnectionState.Error, "HTTPS · Тайм-аут",
                Probe: ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000)), Store.First);
            Assert.Contains("Профиль: Profile A\nПодписка: Subscription A", vm.DiagnosticText);
            Assert.Contains("Тип ошибки: Timeout", vm.DiagnosticText);
            Assert.DoesNotContain("Тип ошибки: None", vm.DiagnosticText);
            Assert.DoesNotContain("Профиль: Profile B", vm.DiagnosticText);
        }
        finally { await vm.ShutdownAsync(); }
    }
}
