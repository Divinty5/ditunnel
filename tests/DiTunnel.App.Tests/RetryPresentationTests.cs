using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed class RetryPresentationTests
{
    private sealed class Store : IProfileStore
    {
        internal static readonly ImportedProfile A = new("Server A", "VLESS", "synthetic-a", "a", "Subscription A");
        internal static readonly ImportedProfile B = new("Server B", "VLESS", "synthetic-b", "b", "Subscription B");
        public IReadOnlyList<ImportedProfile> Load() => [A, B];
        public void Save(IEnumerable<ImportedProfile> profiles) { }
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task EachFailedRetryReplacesTheGreenLatencyAndKeepsItsOwnReport(string name)
    {
        var platform = name == "Android" ? AppPlatform.Android : name == "Linux" ? AppPlatform.Linux : AppPlatform.Windows;
        var vm = new MainViewModel(null, new Store(), platform: platform,
            selectionSettings: new UserSettings { SelectedSourceId = "a" }, persistSelection: () => { });
        try
        {
            vm.ApplyEngineStatus(new(VpnConnectionState.Connected, "VPN подключён", Probe: ProbePolicy.Success(19, "HTTPS", "HTTPS", true)), Store.A);
            foreach (var attempt in new[] { 1, 4, 10 })
            {
                var failure = ProbePolicy.WithConnectionAttempt(ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000, name), attempt, 10);
                vm.ApplyEngineStatus(new(VpnConnectionState.Reconnecting, failure.Message, Probe: failure), Store.A);
                Assert.Equal("HTTPS · Тайм-аут", vm.Profiles.Single().ProbeDisplayText);
                Assert.Contains($"Попытка подключения: {attempt} из 10", vm.DiagnosticText);
                Assert.DoesNotContain("19 мс", vm.Profiles.Single().ProbeDisplayText);
                Assert.Equal(VpnStatusText.ForState(VpnConnectionState.Reconnecting), vm.StatusText);
            }
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "b");
            Assert.Equal("Не проверен", vm.Profiles.Single().ProbeDisplayText);
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "a");
            Assert.Equal("HTTPS · Тайм-аут", vm.Profiles.Single().ProbeDisplayText);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Fact]
    public async Task RestoredActiveRowUsesTheCountryOfTheMatchingVisibleRow()
    {
        var vm = new MainViewModel(null, new Store(), platform: AppPlatform.Android,
            selectionSettings: new UserSettings { SelectedSourceId = "a" }, persistSelection: () => { });
        try
        {
            vm.ApplyEngineStatus(new(VpnConnectionState.Connected), Store.A);
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "b");
            vm.Profiles.Single().CountryCode = "US";
            Assert.Null(vm.DisplayCountryCode);
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "a");
            vm.Profiles.Single().CountryCode = "SE";
            vm.ApplyEngineStatus(new(VpnConnectionState.Connected), Store.A);
            Assert.Equal("SE", vm.DisplayCountryCode);
            Assert.Equal("Server A", vm.SelectedName);
        }
        finally { await vm.ShutdownAsync(); }
    }
}
