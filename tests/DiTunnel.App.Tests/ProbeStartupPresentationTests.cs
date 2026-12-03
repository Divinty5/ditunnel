using System.Globalization;
using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed class ProbeStartupPresentationTests
{
    private sealed class Store(ImportedProfile profile) : IProfileStore
    {
        public IReadOnlyList<ImportedProfile> Load() => [profile];
        public void Save(IEnumerable<ImportedProfile> profiles) { }
    }

    [Theory]
    [InlineData(ReleaseTarget.WindowsX64)]
    [InlineData(ReleaseTarget.AndroidArm64)]
    [InlineData(ReleaseTarget.LinuxX64)]
    public void SlowSetupIsSeparateFromLatencyAndDoesNotSurviveAFailedProbe(ReleaseTarget target)
    {
        var profile = new ImportedProfile("Synthetic", "VLESS", "synthetic", "source", "Source");
        var catalog = new ProfileCatalog(new Store(profile));
        catalog.Load();
        var history = new ProfileProbeHistory(catalog);
        var row = history.CreateRow(profile);
        var platform = target == ReleaseTarget.AndroidArm64 ? "Android" : target == ReleaseTarget.LinuxX64 ? "Linux" : "Windows";
        var success = ProbePolicy.WithAwgHandshake(ProbePolicy.Success(566, "HTTPS", "HTTPS", true, platform: platform), new(true, 8625));
        history.RecordProfileResult(row, success);
        Assert.Contains("566", row.ProbeDisplayText);
        Assert.Contains((8.625).ToString("0.0", CultureInfo.CurrentCulture), row.ProbeDisplayText);
        Assert.Same(LatencyPalette.For(566), row.ProbeBrush);
        Assert.Equal(row.ProbeDisplayText, history.CreateRow(profile).ProbeDisplayText);
        history.RecordProfileResult(row, ProbePolicy.Failure(new TimeoutException(), "Handshake AWG", "HTTPS", 18000, platform));
        Assert.Equal("Handshake AWG · Тайм-аут", row.ProbeDisplayText);
        Assert.Null(row.ProbeStartupMilliseconds);
        Assert.Equal(row.ProbeDisplayText, history.CreateRow(profile).ProbeDisplayText);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("zh-Hans")]
    public void NewDiagnosticTextsTranslateWithoutTouchingValues(string language)
    {
        var report = new AppExitDiagnostics("Android", "0.7.2-hy2.11", DateTimeOffset.UnixEpoch, 5).ToDisplayString();
        Assert.DoesNotMatch("[А-Яа-яЁё]", L.Translate(report, language));
        var template = L.Translate(" · handshake {0:0.0} с", language);
        Assert.DoesNotMatch("[А-Яа-яЁё]", template);
        Assert.Contains("8", string.Format(template, 8.6));
        Assert.DoesNotMatch("[А-Яа-яЁё]", L.Translate("Причина отказа Xray: UnsupportedFlow", language));
    }

    [Fact]
    public void FastFreshHandshakeIsShownButAnEstablishedTunnelHasNoInventedSetupTime()
    {
        var profile = new ImportedProfile("Synthetic", "VLESS", "synthetic", "source", "Source");
        var row = new ServerItemViewModel(profile);
        row.UpdateConnectionProbe(ProbePolicy.WithAwgHandshake(ProbePolicy.Success(500, "HTTPS", "HTTPS", true), new(true, 207)), false);
        Assert.Contains("handshake", row.ProbeDisplayText);
        row.UpdateConnectionProbe(ProbePolicy.Success(500, "HTTPS", "HTTPS", true), false);
        Assert.DoesNotContain("handshake", row.ProbeDisplayText);
        Assert.DoesNotContain("подключение", row.ProbeDisplayText);
        row.UpdateConnectionProbe(ProbePolicy.Success(500, "HTTPS", "HTTPS", true) with { Diagnostics = ProbePolicy.Success(500, "HTTPS", "HTTPS", true).Diagnostics! with { Check = new(2, 2, "synthetic") } }, false);
        Assert.Contains("2", row.ProbeDisplayText);
        row.UpdateConnectionProbe(ProbePolicy.Success(500, "HTTPS", "HTTPS", true), false);
        Assert.DoesNotContain("попыток", row.ProbeDisplayText);
    }
}
