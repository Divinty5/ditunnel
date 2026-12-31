using System.Runtime.InteropServices;

namespace DiTunnel.App;

public enum ReleaseTarget { WindowsX64, AndroidArm64, LinuxX64, WindowsX86, AndroidArm32 }

// Presentation capabilities describe what this build can expose. Actual network
// protection continues to come from IProfileVpnEngine.IsNetworkProtectionActive.
public sealed record AppPlatform(
    ReleaseTarget ReleaseTarget,
    string VersionMetadataKey,
    string RuntimeDescription,
    string ProfileStorageDescription,
    bool SupportsKillSwitch,
    bool SupportsHideToTray,
    bool CaseSensitiveApplicationPaths,
    bool SupportsAdvancedNetworkSettings = true)
{
    public static AppPlatform Windows { get; } = new(ReleaseTarget.WindowsX64, "WindowsVersion",
        "Windows TUN · Xray-core",
        "Профили сохраняются на этом компьютере и защищены вашей учётной записью Windows.", true, true, false);
    public static AppPlatform Android { get; } = new(ReleaseTarget.AndroidArm64, "AndroidVersion",
        "Android VPN · Xray-core",
        "Профили сохраняются только на этом устройстве и защищены Android Keystore.", false, false, false);
    public static AppPlatform Linux { get; } = new(ReleaseTarget.LinuxX64, "LinuxVersion",
        "Linux TUN · Xray-core",
        "Профили зашифрованы на этом компьютере. Ключ хранится в системном хранилище Secret Service.", true, false, true, true);
    public static AppPlatform Detect() => OperatingSystem.IsAndroid() ? Android
        : OperatingSystem.IsLinux() ? Linux : Windows;

    // ReleaseTarget describes platform capabilities for existing UI code. The
    // package target is determined by the running binary, not the hardware
    // architecture (a 64-bit CPU can be running a 32-bit OS/process).
    public ReleaseTarget UpdateTarget => ResolveUpdateTarget(ReleaseTarget, RuntimeInformation.ProcessArchitecture);
    public static ReleaseTarget ResolveUpdateTarget(ReleaseTarget platform, Architecture architecture) =>
        (platform, architecture) switch
        {
            (ReleaseTarget.WindowsX64, Architecture.X86) => ReleaseTarget.WindowsX86,
            (ReleaseTarget.AndroidArm64, Architecture.Arm) => ReleaseTarget.AndroidArm32,
            _ => platform
        };

    public bool SupportsBackgroundWindow => SupportsHideToTray || ReleaseTarget == ReleaseTarget.LinuxX64;

    public StringComparer ApplicationPathComparer => CaseSensitiveApplicationPaths
        ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}
