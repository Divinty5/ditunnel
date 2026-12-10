using Android.App;
using Android.Content;
using Android.OS;
using DiTunnel.App;
using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Platform.Android;
using System.Security.Cryptography;
using System.Text;

namespace DiTunnel.Android;

internal static class VpnQuickControls
{
    public const string ToggleAction = "com.divintyinteractive.ditunnel.control.TOGGLE";
    public const string SelectAction = "com.divintyinteractive.ditunnel.control.SELECT";
    public const string RecoverAction = "com.divintyinteractive.ditunnel.control.RECOVER";
    public static Task RecoverAsync(int requestedProcessId = 0, long boundNetwork = 0) =>
        engine.RecoverConnectionAsync(requestedProcessId, boundNetwork);
    internal static Task WaitForConnectionOperationAsync() => engine.WaitForConnectionOperationAsync();
    internal static bool CanRecoverAfterSystemStop => engine.CanRecoverAfterSystemStop;
    public const string ProfileExtra = "profile_key";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Context context = null!;
    private static AndroidVpnEngine engine = null!;
    private static AndroidProfileStore store = null!;
    private static string? selectedKey;
    private static IReadOnlyList<ImportedProfile>? profiles;
    private static readonly object LatencyGate = new();
    private static CancellationTokenSource? latencyCancellation;
    private static string? latencyProfileKey;
    private static DateTimeOffset? latencyConnectedAt;
    private sealed record LatencyReading(string ProfileKey, DateTimeOffset? ConnectedAt, double? Milliseconds);
    private static LatencyReading? latencyReading;
    internal sealed record Presentation(VpnConnectionState State, VpnConnectionState DisplayState, double? Delay,
        VpnWidgetProfiles.Session? Session);
    private static Presentation? appPresentation;
    private static WakeReceiver? wakeReceiver;
    private static readonly Handler RefreshHandler = new(Looper.MainLooper!);
    private static int refreshQueued;

    internal static void FollowPresentation(MainViewModel model)
    {
        void Update()
        {
            var snapshot = new Presentation(model.ConnectionState, model.DisplayConnectionState,
                model.DisplayConnectionState == VpnConnectionState.Connected ? model.DisplayDelay : null,
                VpnWidgetProfiles.SessionFor(model.RunningProfile, model.TunnelConnectedAt));
            if (Interlocked.Exchange(ref appPresentation, snapshot) != snapshot) Refresh();
        }
        model.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(MainViewModel.DisplayConnectionState) or nameof(MainViewModel.ConnectionHint)) Update();
        };
        Update();
    }

    internal static Presentation GetPresentation(VpnStatus current, ImportedProfile? active, bool subscriptionExhausted)
    {
        var session = VpnWidgetProfiles.SessionFor(active, current.ConnectedAt);
        if (Volatile.Read(ref appPresentation) is { } app && app.State == current.State &&
            (current.State != VpnConnectionState.Connected || session is not null && app.Session == session)) return app;

        double? delay = current.State == VpnConnectionState.Connected && active is not null
            ? current.Probe is { } check ? check.Milliseconds : current.DelayMilliseconds : null;
        if (current.State == VpnConnectionState.Connected && active is not null &&
            Volatile.Read(ref latencyReading) is { } reading && reading.ProfileKey == Key(active) && reading.ConnectedAt == current.ConnectedAt)
            delay = reading.Milliseconds;
        var state = ConnectionPalette.DisplayState(current.State, subscriptionExhausted, checking: delay is null);
        return new(current.State, state, state == VpnConnectionState.Connected ? delay : null, session);
    }

    public static void EnsureLatencyMonitoring()
    {
        if (engine.ManagesTunnelHealth) return;
        lock (LatencyGate)
        {
            var status = Status;
            var profile = Volatile.Read(ref appPresentation) is null && status.State == VpnConnectionState.Connected ? engine.ActiveProfile : null;
            var key = profile is null ? null : Key(profile);
            if (key is not null && key == latencyProfileKey && latencyConnectedAt == status.ConnectedAt && latencyCancellation is not null) return;
            latencyCancellation?.Cancel();
            latencyCancellation?.Dispose();
            latencyCancellation = null;
            latencyProfileKey = key;
            latencyConnectedAt = status.ConnectedAt;
            Volatile.Write(ref latencyReading, null);
            if (key is null || !VpnWidgets.HasWidgets(context)) return;
            latencyCancellation = new CancellationTokenSource();
            _ = MeasureLatencyAsync(key, status.ConnectedAt, latencyCancellation.Token);
        }
    }
    private static async Task MeasureLatencyAsync(string key, DateTimeOffset? connectedAt, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(1000, cancellationToken);
            var probe = new AndroidServerProbe(context);
            while (!cancellationToken.IsCancellationRequested && VpnWidgets.HasWidgets(context))
            {
                ServerProbeResult result;
                try { result = await probe.ProbeActiveTunnelAsync(cancellationToken); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    global::Android.Util.Log.Warn("DiTunnelWidgetLatency", error.GetType().Name);
                    result = new(null, "Сервер недоступен");
                }
                cancellationToken.ThrowIfCancellationRequested();
                lock (LatencyGate)
                {
                    if (latencyCancellation?.Token != cancellationToken || Status is not { State: VpnConnectionState.Connected } status || status.ConnectedAt != connectedAt ||
                        engine.ActiveProfile is not { } profile || Key(profile) != key) return;
                    Volatile.Write(ref latencyReading, new LatencyReading(key, connectedAt, result.Milliseconds));
                }
                Refresh();
                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken);
            }
        }
        catch (System.OperationCanceledException) { }
        catch (Exception error) { global::Android.Util.Log.Warn("DiTunnelWidgetLatency", error.GetType().Name); }
        finally
        {
            lock (LatencyGate)
                if (latencyCancellation?.Token == cancellationToken)
                {
                    latencyCancellation.Dispose();
                    latencyCancellation = null;
                    Volatile.Write(ref latencyReading, null);
                }
        }
    }

    public static event Action<ImportedProfile>? SelectionChanged;
    public static event Action? Refreshed;
    public static VpnStatus Status => engine.Status;
    public static bool Busy => Status.State is VpnConnectionState.Connecting or VpnConnectionState.Disconnecting or VpnConnectionState.Reconnecting;
    public static bool Active => Status.State is VpnConnectionState.Connected or VpnConnectionState.Reconnecting;
    public static bool CanToggle => Status.State != VpnConnectionState.Disconnecting;
    internal static ImportedProfile? ActiveProfile => engine.ActiveProfile;
    internal static bool SubscriptionExhausted => IsSubscriptionExhausted(ActiveProfile);
    internal static bool IsSubscriptionExhausted(ImportedProfile? active) => active is not null
        && (Profiles().FirstOrDefault(p => p.Content == active.Content && p.SourceId == active.SourceId)?.Usage
            ?? Profiles().FirstOrDefault(p => p.SourceId == active.SourceId)?.Usage ?? active.Usage)?.IsExhausted(DateTimeOffset.UtcNow) == true;
    public static string StatusText => StatusTextFor(Status.State, SubscriptionExhausted);
    internal static string StatusTextFor(VpnConnectionState state, bool subscriptionExhausted) =>
        L.T(subscriptionExhausted ? "Подписка исчерпана" : VpnStatusText.ForState(state));
    public static string Key(ImportedProfile profile) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.SourceId + "\n" + profile.Content)));

    public static void Initialize(Context owner, AndroidVpnEngine vpnEngine, AndroidProfileStore profileStore)
    {
        context = owner; engine = vpnEngine; store = profileStore;
        selectedKey = owner.GetSharedPreferences("ditunnel_controls", FileCreationMode.Private)?.GetString("selected", null);
        engine.StatusChanged += (_, _) => Refresh();
        UserSettings.ThemeChanged += Refresh;
        AndroidProfileStore.ProfilesChanged += () => { profiles = null; Refresh(); };
        L.Changed += () =>
        {
            Refresh();
            try { engine.RefreshNotification(); }
            catch (Exception error) { global::Android.Util.Log.Warn("DiTunnelControls", error.GetType().Name); }
        };
        wakeReceiver = new WakeReceiver();
        using var wakeFilter = new IntentFilter(Intent.ActionScreenOn);
        wakeFilter.AddAction(Intent.ActionUserPresent);
        wakeFilter.AddAction(PowerManager.ActionDeviceIdleModeChanged);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) context.RegisterReceiver(wakeReceiver, wakeFilter, ReceiverFlags.NotExported);
        else
#pragma warning disable CA1422
            context.RegisterReceiver(wakeReceiver, wakeFilter);
#pragma warning restore CA1422
    }
    public static IReadOnlyList<ImportedProfile> Profiles()
    {
        try { return profiles ??= store.Load(); }
        catch { return []; } // Never overwrite unreadable encrypted profiles.
    }
    public static ImportedProfile? Selected => Profiles().FirstOrDefault(p => Key(p) == selectedKey)
        ?? Profiles().FirstOrDefault(p => p.SourceId == UserSettings.Current.SelectedSourceId) ?? Profiles().FirstOrDefault();
    internal static ImportedProfile? WidgetProfile(VpnConnectionState state, ImportedProfile? active)
        => VpnWidgetProfiles.Displayed(state, active, () => Selected);

    public static void SelectFromApp(ImportedProfile? profile)
    {
        if (profile is null) return;
        selectedKey = Key(profile);
        using var preferences = context.GetSharedPreferences("ditunnel_controls", FileCreationMode.Private);
        using var editor = preferences?.Edit();
        editor?.PutString("selected", selectedKey)?.Apply();
        Refresh();
    }
    public static bool NeedsActivity => !Active && (Selected is null || global::Android.Net.VpnService.Prepare(context) is not null);
    public static Intent ActivityIntent(string action = ToggleAction) => new Intent(context, typeof(MainActivity))
        .SetAction(action).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
    public static PendingIntent ActivityPendingIntent(string action = ToggleAction) => PendingIntent.GetActivity(context, 1701,
        ActivityIntent(action), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    public static async Task ExecuteAsync(string? action, string? profileKey = null)
    {
        // The original connect command owns Gate while it retries. STOP must
        // cancel it before acquiring that gate, just like DisconnectAsync does.
        if (action == ToggleAction && Status.State is VpnConnectionState.Connecting or VpnConnectionState.Reconnecting)
        {
            try { await engine.DisconnectAsync(); }
            catch { ShowMessage("Не удалось отключить VPN; повторите отключение."); }
            finally { Refresh(); }
            return;
        }
        if (!await Gate.WaitAsync(0)) return;
        try
        {
            if (action == SelectAction || action == ToggleAction && !Active)
                await UserSettings.Current.InitializeSplitTunnelDefaultsAsync(() =>
                    new AndroidInstalledApplicationProvider(context).GetInstalledApplicationsAsync());
            if (action == SelectAction)
            {
                // PendingIntent carries an identifier, never credentials. Validate against the encrypted store.
                if (Busy || WidgetProfile(Status.State, ActiveProfile) is not { } displayed) return;
                var profile = Profiles().FirstOrDefault(p => p.SourceId == displayed.SourceId && Key(p) == profileKey);
                if (profile is null) return;
                SelectFromApp(profile);
                UserSettings.Current.SelectedSourceId = profile.SourceId;
                UserSettings.Current.Save();
                SelectionChanged?.Invoke(profile);
                if (Active && !VpnWidgetProfiles.SameProfile(ActiveProfile, profile)) await engine.SwitchAsync(profile);
            }
            else if (action == ToggleAction)
            {
                if (!CanToggle) return;
                if (Active) await engine.DisconnectAsync();
                else if (Selected is { } profile) await engine.ConnectAsync(profile);
                else ShowMessage("Сначала выберите сервер.");
            }
        }
        catch (Exception error)
        {
            ShowMessage(error is InvalidOperationException or NotSupportedException or FormatException or TimeoutException
                ? error.Message : "Не удалось изменить VPN-подключение.");
        }
        finally { Gate.Release(); Refresh(); }
    }
    private static void ShowMessage(string text) => new Handler(Looper.MainLooper!).Post(() =>
        global::Android.Widget.Toast.MakeText(context, L.T(text), global::Android.Widget.ToastLength.Long)?.Show());
    public static void Refresh()
    {
        // Engine callbacks, probes and the activity can all request a refresh.
        if (Interlocked.Exchange(ref refreshQueued, 1) == 0) RefreshHandler.Post(RefreshOnMainThread);
    }

    private static void RefreshOnMainThread()
    {
        Interlocked.Exchange(ref refreshQueued, 0);
        engine.RefreshRuntimeState();
        try { Refreshed?.Invoke(); }
        catch (Exception error) { global::Android.Util.Log.Warn("DiTunnelControls", error.GetType().Name); }
        // Launcher/system UI failures must never break profile saving or VPN state transitions.
        try { VpnWidgets.Refresh(context); }
        catch (Exception error) { global::Android.Util.Log.Warn("DiTunnelControls", error.GetType().Name); }
        try { VpnControlsRefreshScheduler.Update(context); }
        catch (Exception error) { global::Android.Util.Log.Warn("DiTunnelControls", error.GetType().Name); }
    }

    private sealed class WakeReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? owner, Intent? intent)
        {
            Refresh();
            if (CanRecoverAfterSystemStop) _ = RecoverAsync();
        }
    }
}

[BroadcastReceiver(Name = "com.divintyinteractive.ditunnel.VpnControlReceiver", Exported = false)]
public sealed class VpnControlReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action is not (VpnQuickControls.ToggleAction or VpnQuickControls.SelectAction)) return;
        if (context is not null) VpnControlService.Dispatch(context, intent.Action, intent.GetStringExtra(VpnQuickControls.ProfileExtra));
    }
}
