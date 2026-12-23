using Avalonia;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DiTunnel.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--wfp-self-test", StringComparer.OrdinalIgnoreCase) || args.Contains("--cleanup-wfp", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Di-Tunnel.NetworkHost.exe"))
                { UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
                start.ArgumentList.Add(args.Contains("--cleanup-wfp", StringComparer.OrdinalIgnoreCase) ? "--cleanup-wfp" : "--wfp-self-test");
                using var helper = System.Diagnostics.Process.Start(start)!;
                helper.WaitForExit();
                Environment.ExitCode = helper.ExitCode;
            }
            catch { Environment.ExitCode = 3; }
            return;
        }
        try { RunApplication(args); }
        catch (Exception error)
        {
            DiTunnel.Core.Connection.AppDiagnosticEvents.Failure("UI", error);
            Environment.ExitCode = 1;

        }
    }

    private static void RunApplication(string[] args)
    {
        using var instance = new Mutex(true, "DiTunnel.Desktop", out var firstInstance);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, "DiTunnel.ShowWindow");
        if (!firstInstance)
        {
            if (!args.Contains("--autostart", StringComparer.OrdinalIgnoreCase)) show.Set();
            return;
        }
        using var errors = new App.DesktopErrorJournal("Windows");
        App.App.ReadPreviousExitReport = errors.Report;
        using var uiHeartbeat = new App.UiResponsivenessMonitor();
        // Begin only after Avalonia starts dispatching; don't count startup or shutdown as a hang.
        Avalonia.Threading.Dispatcher.UIThread.Post(uiHeartbeat.Start);
        using var identity = WindowsIdentity.GetCurrent();
        var security = new EventWaitHandleSecurity();
        security.AddAccessRule(new(identity.User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            EventWaitHandleRights.Modify, AccessControlType.Allow));
        using var closeForSetup = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset,
            @"Local\DiTunnel.CloseForSetup", out _, security);
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += async (_, _) =>
        {
            if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
                { MainWindow: App.Views.MainWindow mainWindow })
            {
                if (closeForSetup.WaitOne(0)) await mainWindow.ExitAsync();
                else if (show.WaitOne(0)) mainWindow.Restore();
            }
        };
        timer.Start();
        App.App.Platform = App.AppPlatform.Windows;
        App.App.IsAutostartLaunch = args.Contains("--autostart", StringComparer.OrdinalIgnoreCase);
        App.App.SetWindowsAutostart = enabled => App.WindowsAutostart.SetEnabled(enabled, Environment.ProcessPath!);
        App.App.UpdateInstaller = new WindowsUpdateInstaller();
        App.App.CreateMainViewModel = () =>
        {
            var engine = new Platform.Windows.WindowsNetworkClient(
                () => App.UserSettings.Current.GetSplitTunnelPolicy(),
                () => App.UserSettings.Current.GetConnectionPolicy(),
                () => App.UserSettings.Current.BlockAdsEnabled,
                () => App.UserSettings.Current.StrictAdBlockingEnabled);
            return new App.ViewModels.MainViewModel(engine,
                store: new Platform.Windows.WindowsProfileStore(),
                probe: engine, countryResolver: new Platform.Windows.WindowsServerCountryResolver(),
                installedApplicationProvider: new Platform.Windows.WindowsInstalledApplicationProvider(),
                directSubscriptionClient: Platform.Windows.WindowsSubscriptionNetwork.CreateClient);
        };
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        catch (Exception error) { errors.Capture(error); throw; }
        timer.Stop();
        instance.ReleaseMutex();
        errors.Complete();
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<App.App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
    }
}
