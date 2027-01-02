using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using DiTunnel.App.ViewModels;
using DiTunnel.Platform.Android;

namespace DiTunnel.Android;

[Application]
public sealed class AndroidApp : AvaloniaAndroidApplication<App.App>
{
    private MainViewModel? mainViewModel;
    public AndroidApp(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        // Run in helper processes too, before their service starts concurrent checks.
        AndroidNativeStartup.Prepare();
        // Application constructors run before Android attaches the Context. Profile paths,
        // Keystore and system services become available in OnCreate.
        AndroidLocalization.Translate = text => App.L.Translate(text,
            App.UserSettings.Load(Path.Combine(App.UserSettings.DataDirectory, "settings.json")).Language);
        AndroidVpnResumePolicyProvider.ReadCurrent = () => App.UserSettings.ReadAndroidNetworkSettings(
            Path.Combine(App.AppPaths.ConfigDirectory, "settings.json"));
        // VpnService and probes have isolated processes. Only the UI process owns the
        // engine facade, widget controller and selected profile. VpnService owns
        // background restoration, including when this process is not running.
        if (AndroidProcessIdentity.CurrentName != PackageName) return;
        AndroidNativeStartup.Prepare(() =>
        {
            // Only the UI uses Skia; do not load its renderer into native probe workers.
            using var bitmap = new SkiaSharp.SKBitmap(1, 1);
        });
        try { AndroidAppExitReport.Initialize(this); } catch { } // Optional diagnostics must never prevent startup.
        App.App.ReadPreviousExitReport = () => AndroidAppExitReport.Previous;
        AndroidLocaleCoordinator.Initialize(this);
        App.App.Platform = App.AppPlatform.Android;
        App.QrScanner.ScanAsync = QrScannerCoordinator.Instance.ScanAsync;
        App.App.UpdateInstaller = new AndroidUpdateInstaller(this);
        var engine = new AndroidVpnEngine(
            this,
            VpnPermissionCoordinator.Instance,
            () => App.UserSettings.Current.GetSplitTunnelPolicy(),
            () => App.UserSettings.Current.BlockAdsEnabled,
            () => App.UserSettings.Current.Ipv4Only,
            () => App.UserSettings.Current.ContextAdApplications);
        var store = new AndroidProfileStore(this);
        VpnQuickControls.Initialize(this, engine, store);
        App.App.CreateMainViewModel = () =>
        {
            if (mainViewModel is not null) return mainViewModel;
            var model = new MainViewModel(engine, store: store,
            probe: new AndroidServerProbe(this),
            countryResolver: new AndroidServerCountryResolver(this),
            installedApplicationProvider: new AndroidInstalledApplicationProvider(this),
            directSubscriptionClient: () => AndroidSubscriptionNetwork.CreateClient(this),
            subscriptionClient: () => AndroidSubscriptionNetwork.CreateRoutedClient(this));
            var restoring = VpnQuickControls.Selected;
            // Quick controls can fall back to another group when this subscription has no servers.
            if (restoring is not null && !model.IsSelectedSubscriptionEmpty)
            {
                model.SelectedGroup = model.Groups.FirstOrDefault(group => group.Id == restoring.SourceId) ?? model.SelectedGroup;
                model.SelectedProfile = model.Profiles.FirstOrDefault(row => VpnQuickControls.Key(row.Profile) == VpnQuickControls.Key(restoring)) ?? model.SelectedProfile;
            }
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(model.SelectedProfile)) VpnQuickControls.SelectFromApp(model.SelectedProfile?.Profile);
            };
            VpnQuickControls.SelectionChanged += profile => global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                model.SelectedGroup = model.Groups.FirstOrDefault(group => group.Id == profile.SourceId) ?? model.SelectedGroup;
                model.SelectedProfile = model.Profiles.FirstOrDefault(row => VpnQuickControls.Key(row.Profile) == VpnQuickControls.Key(profile)) ?? model.SelectedProfile;
            });
            VpnQuickControls.SelectFromApp(model.SelectedProfile?.Profile);
            VpnQuickControls.FollowPresentation(model);
            return mainViewModel = model;
        };
        base.OnCreate();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .LogToTrace();
    }
    public override void OnTrimMemory(global::Android.Content.TrimMemory level)
    {
        if (DiTunnel.Core.Connection.AppDiagnosticEvents.Observer is not null) AndroidAppDiagnostics.MemoryWarning((int)level);
        base.OnTrimMemory(level);
    }
    public override void OnLowMemory()
    {
        if (DiTunnel.Core.Connection.AppDiagnosticEvents.Observer is not null) AndroidAppDiagnostics.MemoryWarning(80);
        base.OnLowMemory();
    }
    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (AndroidProcessIdentity.CurrentName == PackageName) VpnQuickControls.Refresh();
    }
}
