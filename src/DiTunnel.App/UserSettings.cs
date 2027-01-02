using System.Text.Json;
using System.Reflection;
using Avalonia;
using Avalonia.Styling;
using DiTunnel.Core.Connection;

namespace DiTunnel.App;

public sealed record WindowPlacement(int X, int Y, double Width, double Height, bool Maximized)
{
    public bool FullScreen { get; init; }
    public bool UsesVisibleFrame { get; init; }
}

public sealed class UserSettings
{
    public static string DataDirectory => AppPaths.DataDirectory;
    private static readonly Lazy<UserSettings> current = new(() => Load(Path.Combine(AppPaths.ConfigDirectory, "settings.json")));
    public static UserSettings Current => current.Value;
    internal static bool IsCurrentLoaded => current.IsValueCreated;
    public string Language { get; set; } = "ru";
    public string Theme { get; set; } = "system";
    public string CloseAction { get; set; } = "ask";
    public bool LinuxBackgroundCloseMigrated { get; set; }
    public bool EnableLinuxBackgroundClose()
    {
        if (LinuxBackgroundCloseMigrated) return false;
        LinuxBackgroundCloseMigrated = true;
        // Earlier Linux versions offered only exit/cancel. Offer the new option once.
        if (CloseAction == "exit") CloseAction = "ask";
        return true;
    }
    public bool LowestMode { get; set; }
    public ServerProbeMode ServerProbeMode { get; set; } = ServerProbeMode.Fast;
    public string? SelectedSourceId { get; set; }
    public Dictionary<string, ServerSelection> SelectedServers { get; set; } = [];
    public SplitTunnelMode SplitTunnelMode { get; set; } = SplitTunnelMode.ProxyAll;
    // Legacy 0.4.2 fields retained for one-way settings migration.
    public List<string> SplitTunnelDomains { get; set; } = [];
    public List<string> SplitTunnelProcesses { get; set; } = [];
    public List<string> BypassSplitTunnelDomains { get; set; } = [];
    public List<string> BypassSplitTunnelProcesses { get; set; } = [];
    public List<string> ProxySelectedSplitTunnelDomains { get; set; } = [];
    public List<string> ProxySelectedSplitTunnelProcesses { get; set; } = [];
    // Android uses package names; Windows uses executable paths for Xray process routing.
    public SplitTunnelPolicy GetSplitTunnelPolicy()
    {
        var domains = SplitTunnelMode == SplitTunnelMode.ProxySelected ? ProxySelectedSplitTunnelDomains : BypassSplitTunnelDomains;
        var processes = SplitTunnelMode == SplitTunnelMode.ProxySelected ? ProxySelectedSplitTunnelProcesses : BypassSplitTunnelProcesses;
        return new(SplitTunnelMode, domains.Select(SplitTunnelPolicy.NormalizeDomain)
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), processes.ToArray());
    }

    public (List<string> Domains, List<string> Processes) GetSplitTunnelRules(SplitTunnelMode mode) => mode == SplitTunnelMode.ProxySelected
        ? (ProxySelectedSplitTunnelDomains, ProxySelectedSplitTunnelProcesses)
        : (BypassSplitTunnelDomains, BypassSplitTunnelProcesses);

    public string NetworkSettingsFingerprint(AppPlatform? platform = null)
    {
        static string Canonical(IEnumerable<string> values, bool ignoreCase) => string.Join('\n', values
            .Select(value => ignoreCase ? value.Trim().ToLowerInvariant() : value.Trim()).Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal));
        var protection = string.Join('|', KillSwitchEnabled, AllowLocalNetwork, BlockAdsEnabled, Ipv4Only, (int)SplitTunnelMode);
        if (BlockAdsEnabled && (platform ?? App.Platform).ReleaseTarget is ReleaseTarget.AndroidArm64 or ReleaseTarget.AndroidArm32)
            protection = string.Join('|', protection, Canonical(ContextAdApplications ?? [], false));
        var rules = GetSplitTunnelPolicy();
        return SplitTunnelMode == SplitTunnelMode.ProxyAll ? protection
            : string.Join('|', protection, Canonical(rules.Domains, true), Canonical(rules.Processes, !(platform ?? App.Platform).CaseSensitiveApplicationPaths));
    }

    public void SetSplitTunnelRules(SplitTunnelMode mode, IEnumerable<string> domains, IEnumerable<string> processes)
    {
        var normalizedDomains = domains.Select(SplitTunnelPolicy.NormalizeDomainForDisplay)
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var normalizedProcesses = processes.ToList();
        if (mode == SplitTunnelMode.ProxySelected)
        {
            ProxySelectedSplitTunnelDomains = normalizedDomains;
            ProxySelectedSplitTunnelProcesses = normalizedProcesses;
        }
        else
        {
            BypassSplitTunnelDomains = normalizedDomains;
            BypassSplitTunnelProcesses = normalizedProcesses;
        }
    }
    public bool KillSwitchEnabled { get; set; }
    public bool RefreshSubscriptionsDirectly { get; set; }
    public bool BlockAdsEnabled { get; set; }
    // Local package names only. Numeric Android UIDs are resolved anew for every VPN session.
    public List<string> ContextAdApplications { get; set; } = [];
    public bool AllowLocalNetwork { get; set; }
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public bool AutoConnect { get; set; }
    public bool Ipv4Only { get; set; } = true;
    public bool CheckForUpdatesAutomatically { get; set; } = true;
    public bool InstallUpdatesAutomatically { get; set; }
    public bool OnlyStableUpdates { get; set; } = true;
    public bool SplitTunnelDefaultsApplied { get; set; }
    private readonly SemaphoreSlim defaultsGate = new(1, 1);

    public bool ApplySplitTunnelDefaults(IEnumerable<InstalledApplication> applications)
    {
        if (SplitTunnelDefaultsApplied) return false;
        SplitTunnelDefaultsApplied = true;
        if (SplitTunnelMode != SplitTunnelMode.ProxyAll) return false;
        BypassSplitTunnelProcesses = BypassSplitTunnelProcesses
            .Concat(ApplicationSelectionPresets.Select(SplitTunnelMode.BypassSelected, applications))
            .Distinct(App.Platform.ApplicationPathComparer).ToList();
        SplitTunnelMode = SplitTunnelMode.BypassSelected;
        return true;
    }

    public async Task<bool> InitializeSplitTunnelDefaultsAsync(Func<Task<IReadOnlyList<InstalledApplication>>> discover)
    {
        await defaultsGate.WaitAsync();
        try
        {
            if (SplitTunnelDefaultsApplied) return false;
            var applications = await discover();
            bool changed = ApplySplitTunnelDefaults(applications);
            Save();
            return changed;
        }
        finally { defaultsGate.Release(); }
    }
    public string? SkippedUpdateVersion { get; set; }
    public ConnectionPolicy GetConnectionPolicy() => new ConnectionPolicy(KillSwitchEnabled, AllowLocalNetwork, StartWithWindows, AutoConnect, Ipv4Only).Normalize();
    public WindowPlacement? Window { get; set; }
    public static string Version => typeof(UserSettings).Assembly
        .GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>()
        .FirstOrDefault(item => item.Key == App.Platform.VersionMetadataKey)?.Value
        ?? typeof(UserSettings).Assembly.GetName().Version?.ToString(3) ?? "0.5.13";

    public static UserSettings Load(string path, bool requireValid = false)
    {
        try
        {
            var settings = JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.UserSettings);
            if (settings is null && requireValid) throw new InvalidDataException("Invalid VPN settings.");
            settings ??= new();
            settings.SelectedServers ??= [];
            settings.ContextAdApplications ??= [];
            if (settings.Language is not ("ru" or "en" or "es" or "zh-Hans")) settings.Language = "ru";
            if (settings.Theme is not ("system" or "dark" or "light")) settings.Theme = "system";
            if (settings.CloseAction is not ("ask" or "hide" or "exit")) settings.CloseAction = "ask";
            if (!Enum.IsDefined(settings.ServerProbeMode)) settings.ServerProbeMode = ServerProbeMode.Fast;
            if (settings.BypassSplitTunnelDomains.Count == 0 && settings.ProxySelectedSplitTunnelDomains.Count == 0
                && settings.BypassSplitTunnelProcesses.Count == 0 && settings.ProxySelectedSplitTunnelProcesses.Count == 0
                && (settings.SplitTunnelDomains.Count > 0 || settings.SplitTunnelProcesses.Count > 0))
                settings.SetSplitTunnelRules(settings.SplitTunnelMode, settings.SplitTunnelDomains, settings.SplitTunnelProcesses);
            return settings;
        }
        catch when (!requireValid) { return new(); }
    }

    public static AndroidVpnNetworkSettings ReadAndroidNetworkSettings(string path)
    {
        // Do not fall back to defaults for an unreadable saved policy: Always-on
        // must not silently change routing or protection after a settings error.
        var settings = Load(path, requireValid: true);
        if (!Enum.IsDefined(settings.SplitTunnelMode)) throw new InvalidDataException("Invalid VPN routing mode.");
        return new(settings.GetSplitTunnelPolicy(), settings.BlockAdsEnabled, settings.Ipv4Only,
            settings.ContextAdApplications.ToArray());
    }

    public void Save(string? path = null)
    {
        path ??= Path.Combine(AppPaths.ConfigDirectory, "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, AppJsonContext.Default.UserSettings));
        File.Move(path + ".tmp", path, true);
    }

    public void ApplyTheme()
    {
        ThemeChanged?.Invoke();
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = Theme switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => app.PlatformSettings is null ? ThemeVariant.Dark : ThemeVariant.Default
        };
    }
    public static event Action? ThemeChanged;
}

public static class WindowLayout
{
    // Coordinates are physical pixels; sizes are Avalonia DIPs. Allow room for the caption.
    public static WindowPlacement Fit(WindowPlacement? saved, PixelRect area, double scaling, bool windows = false)
    {
        scaling = double.IsFinite(scaling) && scaling > 0 ? scaling : 1;
        var maxWidth = Math.Max(1, area.Width / scaling);
        if (windows && saved is null)
        {
            var left = area.X + area.Width / 2;
            return new(left, area.Y, (area.Right - left) / scaling, area.Height / scaling, false) { UsesVisibleFrame = true };
        }
        var caption = windows ? 0 : 40;
        var maxHeight = Math.Max(1, area.Height / scaling - caption);
        var width = saved?.Width ?? maxWidth / 2;
        var height = saved?.Height ?? maxHeight;
        if (!double.IsFinite(width)) width = maxWidth / 2;
        if (!double.IsFinite(height)) height = maxHeight;
        width = Math.Clamp(width, Math.Min(360, maxWidth), maxWidth);
        height = Math.Clamp(height, Math.Min(500, maxHeight), maxHeight);
        var x = saved?.X ?? area.Right - (int)(width * scaling);
        var y = saved?.Y ?? area.Y;
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - (int)Math.Round(width * scaling)));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - (int)Math.Round((height + caption) * scaling)));
        return new(x, y, width, height, saved?.Maximized ?? false)
        {
            FullScreen = saved?.FullScreen == true,
            UsesVisibleFrame = saved?.UsesVisibleFrame == true
        };
    }
}
