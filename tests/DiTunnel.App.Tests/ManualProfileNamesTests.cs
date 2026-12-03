using System.Security.Authentication;
using DiTunnel.App.ViewModels;
using DiTunnel.Core.Profiles;
using DiTunnel.Core.Connection;

namespace DiTunnel.App.Tests;

public sealed class ManualProfileNamesTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    public void AwgCounterReportIsTranslatedWithoutChangingNumbers(string language)
    {
        var translated = L.Translate("UDP AWG: отправлено 7, получено 0, ошибок отправки 1\nСмен UDP-сокета AWG: 2\n1. Handshake AWG: Timeout; смен UDP-сокета AWG: 2", language);
        Assert.DoesNotMatch("[А-Яа-яЁё]", translated);
        Assert.Contains("7", translated);
        Assert.Contains("0", translated);
        Assert.Contains("1", translated);
    }
    private sealed class Store : IProfileStore
    {
        public ProfileLibrary Library { get; set; } = new([], []);
        public bool FailSave { get; set; }
        public IReadOnlyList<ImportedProfile> Load() => Library.Profiles;
        public ProfileLibrary LoadLibrary() => Library;
        public void Save(IEnumerable<ImportedProfile> profiles) => SaveLibrary(new(profiles.ToArray(), []));
        public void SaveLibrary(ProfileLibrary library)
        {
            if (FailSave) throw new IOException("Synthetic storage failure");
            Library = library;
        }
    }

    private static ImportedProfile Profile(string id, string source, string? url = null) =>
        new("ExampleClient", "VLESS", "synthetic", id, source, url);

    [Fact]
    public void MigrationRenamesOnlySingleManualDefaultGroupsAndPreservesIdentity()
    {
        var profiles = new[] { Profile("a", "Ручной профиль 6"), Profile("b", "Ручной профиль 7"),
            Profile("custom", "My name"), Profile("https", "Ручной профиль 8", "https://example.test/sub"),
            Profile("legacy", "Ручной профиль 9"), Profile("multiple", "Ручной профиль 10"),
            Profile("multiple", "Ручной профиль 10") with { Content = "second" } };
        var original = new ProfileLibrary(profiles, [new("empty", "Профиль ExampleClient", "https://example.test/empty")]);
        var migrated = ManualProfileNames.Migrate(original);
        Assert.Equal("Профиль ExampleClient 2", migrated.Profiles[0].SourceName);
        Assert.Equal("Профиль ExampleClient 3", migrated.Profiles[1].SourceName);
        Assert.Equal(profiles.Skip(2), migrated.Profiles.Skip(2));
        Assert.Equal(original.EmptySubscriptions, migrated.EmptySubscriptions);
        Assert.Equal(profiles.Select(p => (p.SourceId, p.Content)), migrated.Profiles.Select(p => (p.SourceId, p.Content)));
        Assert.Same(migrated, ManualProfileNames.Migrate(migrated));
    }

    [Fact]
    public void MigrationSaveFailureKeepsTheOriginalLibraryAvailable()
    {
        var store = new Store { Library = new([Profile("a", "Ручной профиль 2")], []), FailSave = true };
        var catalog = new ProfileCatalog(store);
        catalog.Load();
        Assert.Same(store.Library, catalog.Library);
        Assert.Equal("Ручной профиль 2", catalog.Library.Profiles.Single().SourceName);
    }

    [Theory]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task RepeatedManualImportsUseProfileTitleAndNumberOnlyDuplicates(ReleaseTarget target)
    {
        var store = new Store();
        var vm = new MainViewModel(null, store, platform: PlatformFor(target),
            selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            for (var i = 0; i < 3; i++)
            {
                vm.ImportText = "vless://00000000-0000-0000-0000-000000000001@example.test:443#ExampleClient";
                await vm.ImportCommand.ExecuteAsync(null);
            }
            Assert.Equal(new[] { "Профиль ExampleClient", "Профиль ExampleClient 2", "Профиль ExampleClient 3" }, store.Library.Profiles.Select(p => p.SourceName));
        }
        finally { await vm.ShutdownAsync(); }
    }

    private sealed class BadCertificate : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Synthetic TLS failure", new AuthenticationException());
    }

    [Theory]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task RestoredConnectionUsesMigratedTitleForItsOwnProfile(ReleaseTarget target)
    {
        var old = Profile("a", "Ручной профиль 6");
        var other = Profile("b", "Other subscription") with { Name = "Other profile", Content = "other" };
        var store = new Store { Library = new([old, other], []) };
        var vm = new MainViewModel(null, store, platform: PlatformFor(target),
            selectionSettings: new UserSettings(), persistSelection: () => { });
        try
        {
            vm.SelectedGroup = vm.Groups.Single(group => group.Id == "b");
            vm.ApplyEngineStatus(new(VpnConnectionState.Connected, "VPN подключён",
                Probe: ProbePolicy.Success(5, "HTTPS", "HTTPS", true)), old);
            vm.ApplyEngineStatus(new(VpnConnectionState.Error, "HTTPS · Тайм-аут",
                Probe: ProbePolicy.Failure(new TimeoutException(), "HTTPS", "HTTPS", 5000)), old);
            Assert.Contains("Подписка: Профиль ExampleClient", vm.DiagnosticText);
            Assert.Contains("Тип ошибки: Timeout", vm.DiagnosticText);
            Assert.DoesNotContain("Other subscription", vm.DiagnosticText);
            Assert.DoesNotContain("Ручной профиль", vm.DiagnosticText);
        }
        finally { await vm.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public async Task CertificateFailureExplainsTheProblemAndKeepsExistingProfiles(ReleaseTarget target)
    {
        var store = new Store { Library = new([Profile("existing", "Existing")], []) };
        var original = store.Library;
        using var handler = new BadCertificate();
        var vm = new MainViewModel(null, store, platform: PlatformFor(target),
            selectionSettings: new UserSettings(), persistSelection: () => { },
            subscriptionClient: () => new HttpClient(handler, disposeHandler: false));
        try
        {
            vm.ImportText = "https://example.test/private-path";
            await vm.ImportCommand.ExecuteAsync(null);
            Assert.Contains("сертификат подписки не прошёл проверку", vm.ImportMessage);
            Assert.DoesNotContain("private-path", vm.ImportMessage);
            Assert.Same(original, store.Library);
        }
        finally { await vm.ShutdownAsync(); }
    }

    private static AppPlatform PlatformFor(ReleaseTarget target) => target switch
    {
        ReleaseTarget.AndroidArm64 => AppPlatform.Android,
        ReleaseTarget.LinuxX64 => AppPlatform.Linux,
        _ => AppPlatform.Windows
    };
}
