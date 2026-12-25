using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;

namespace DiTunnel.App.Views;

public partial class MainWindow : Window
{
    private bool canClose, closing, exitStarted, ready;
    private TrayIcon? tray;
    private readonly IDisposable? connectionIcon;
    private readonly ContentControl pageHost;
    private WindowPlacement? normal;
    private WindowState lastWindowState;
    private PixelRect? hiddenWindowBounds;
    private readonly DispatcherTimer trayTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private NativeMenuItem? trayStatus, showItem, connectItem, exitItem;
    // The shell integration runs independently of the UI.
    public MainWindow() : this(enableShellHook: true) { }
    internal MainWindow(bool enableShellHook) : this(enableShellHook, OperatingSystem.IsWindows()) { }
    internal MainWindow(bool enableShellHook, bool useManagedCaption)
    {
        InitializeComponent();
        pageHost = Content is ApplicationShell shell ? shell.NavigationHost : this;
        if (useManagedCaption) WindowsWindowChrome.Apply(this);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) connectionIcon = new VpnWindowIconIndicator(this, enableShellHook);
        PropertyChanged += (_, e) => { if (e.Property == IconProperty && tray is not null) tray.Icon = Icon; };
        ActualThemeVariantChanged += (_, _) =>
        {
            UpdateTitleBarTheme();
            Dispatcher.UIThread.Post(UpdateTitleBarTheme);
        };
        Opened += async (_, _) =>
        {
            UpdateTitleBarTheme();
            if (ready) { RestoreHiddenWindowBounds(); return; }
            var saved = UserSettings.Current.Window;
            var screen = saved is null ? Screens.Primary : Screens.ScreenFromPoint(new PixelPoint(saved.X, saved.Y)) ?? Screens.Primary;
            if (screen is not null)
            {
                normal = WindowLayout.Fit(saved, screen.WorkingArea, screen.Scaling, windows: OperatingSystem.IsWindows());
                MinWidth = Math.Min(360, normal.Width); MinHeight = Math.Min(500, normal.Height);
                Width = normal.Width; Height = normal.Height; Position = new PixelPoint(normal.X, normal.Y);
                if (OperatingSystem.IsWindows() && normal.UsesVisibleFrame && TryGetPlatformHandle() is { } handle)
                    WindowsWindowBounds.RestoreVisible(handle.Handle, new PixelRect(normal.X, normal.Y,
                        (int)Math.Round(normal.Width * screen.Scaling), (int)Math.Round(normal.Height * screen.Scaling)));
                lastWindowState = RestoreWindowState(normal, OperatingSystem.IsWindows());
                if (!App.ShouldStartMinimized) WindowState = lastWindowState;
            }
            ready = true; SetupTray();
            if (App.ShouldStartMinimized && tray is not null) Hide();
            if (DataContext is MainViewModel settingsModel) await settingsModel.InitializeSplitDefaultsAsync();
            if (DataContext is MainViewModel vm) await vm.RefreshSubscriptionsOnStartupAsync();
            await CheckForUpdatesAsync(false);
        };
        PositionChanged += (_, _) => RememberNormal();
        Activated += (_, _) => UpdateTitleBarTheme();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized)
            {
                if (ready) lastWindowState = WindowState;
                Dispatcher.UIThread.Post(UpdateTitleBarTheme);
            }
        };
        SizeChanged += (_, _) => RememberNormal();
        Closing += async (_, e) =>
        {
            if (canClose) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            var action = UserSettings.Current.CloseAction;
            if (action == "hide" && !App.Platform.SupportsBackgroundWindow) action = "ask";
            if (action == "ask") action = await Dialogs.AskClose(this);
            if (exitStarted) return;
            if (action == "hide" && App.Platform.SupportsHideToTray && tray is not null)
            {
                SavePlacement();
                hiddenWindowBounds = null;
                if (OperatingSystem.IsWindows() && WindowState == WindowState.Normal && TryGetPlatformHandle() is { } platform)
                    hiddenWindowBounds = WindowsWindowBounds.Capture(platform.Handle);
                Hide(); closing = false; return;
            }
            if (action == "hide" && App.Platform.ReleaseTarget == ReleaseTarget.LinuxX64)
            {
                // Remain reachable from GNOME's dock without requiring a tray host.
                SavePlacement(); WindowState = WindowState.Minimized; closing = false; return;
            }
            if (action == "hide" && DataContext is MainViewModel model) model.Notice = "Трей недоступен. Выберите «Выйти» в настройках.";
            if (action == "exit") await ExitAsync();
            else closing = false;
        };
        Closed += (_, _) =>
        {
            L.Changed -= LanguageChanged;
            try { DisposeTray(); }
            finally { connectionIcon?.Dispose(); }
        };
        L.Changed += LanguageChanged;
    }
    // Windows deliberately has no fullscreen caption button. Legacy persisted
    // fullscreen must not make the caption controls inaccessible on restart.
    internal static WindowState RestoreWindowState(WindowPlacement placement, bool windows) =>
        placement.FullScreen ? (windows ? WindowState.Maximized : WindowState.FullScreen)
        : placement.Maximized ? WindowState.Maximized : WindowState.Normal;

    private void UpdateTitleBarTheme() => DesktopWindowStyle.Update(this);

    private void LanguageChanged()
    {
        if (DataContext is MainViewModel vm) vm.RefreshLanguage();
        UpdateTray();
    }
    private void RememberNormal()
    {
        if (!ready || !IsVisible || WindowState != WindowState.Normal) return;
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle &&
            WindowsWindowBounds.CaptureVisible(handle.Handle) is { } frame)
            normal = new(frame.X, frame.Y, frame.Width / RenderScaling, frame.Height / RenderScaling, false) { UsesVisibleFrame = true };
        else
            normal = new(Position.X, Position.Y, Bounds.Width, Bounds.Height, false);
    }
    private void SavePlacement()
    {
        RememberNormal();
        if (normal is null) return;
        var state = WindowState == WindowState.Minimized ? lastWindowState : WindowState;
        UserSettings.Current.Window = normal with { Maximized = state == WindowState.Maximized, FullScreen = state == WindowState.FullScreen };
        try { UserSettings.Current.Save(); }
        catch { if (DataContext is MainViewModel vm) vm.Notice = "Не удалось сохранить настройки."; }
    }
    private void SetupTray()
    {
        // Linux tray availability needs a real host check before Hide is enabled.
        if (!App.Platform.SupportsHideToTray) return;
        try
        {
            trayStatus = new NativeMenuItem { IsEnabled = false };
            showItem = new NativeMenuItem(); showItem.Click += (_, _) => Restore();
            connectItem = new NativeMenuItem(); connectItem.Click += (_, _) =>
            {
                Restore();
                if (DataContext is MainViewModel vm && vm.CanConnect) vm.ConnectCommand.Execute(null);
            };
            exitItem = new NativeMenuItem(); exitItem.Click += async (_, _) => { if (!closing) { closing = true; await ExitAsync(); } };
            // Keep the handle even if a native property setter fails during setup.
            tray = new TrayIcon();
            tray.Icon = Icon;
            tray.Menu = new NativeMenu { Items = { trayStatus, new NativeMenuItemSeparator(), showItem, connectItem, exitItem } };
            tray.Clicked += (_, _) => Restore();
            UpdateTray();
            tray.IsVisible = true;
            trayTimer.Tick += (_, _) => UpdateTray();
            trayTimer.Start();
        }
        catch (Exception error)
        {
            RecordTrayFailure(error);
            DisposeTray();
        }
    }

    private void DisposeTray()
    {
        trayTimer.Stop();
        var icon = tray;
        tray = null;
        try { icon?.Dispose(); }
        catch (Exception error) { RecordTrayFailure(error); }
    }

    internal static void RecordTrayFailure(Exception error) => AppDiagnosticEvents.Failure("Tray", error);
    public void Restore()
    {
        Show(); if (WindowState == WindowState.Minimized) WindowState = lastWindowState;
        RestoreHiddenWindowBounds();
        Activate();
    }
    private void RestoreHiddenWindowBounds()
    {
        if (OperatingSystem.IsWindows() && hiddenWindowBounds is { } bounds && WindowState == WindowState.Normal && TryGetPlatformHandle() is { } platform)
        {
            WindowsWindowBounds.Restore(platform.Handle, bounds);
            hiddenWindowBounds = null;
        }
    }
    private void UpdateTray()
    {
        if (tray is null || DataContext is not MainViewModel vm) return;
        var disconnected = vm.ConnectionState == DiTunnel.Core.Connection.VpnConnectionState.Disconnected;
        var status = disconnected
            ? L.T("Нажмите для подключения")
            : L.T(vm.StatusText) + "\n" + vm.SelectedName + "\n" + L.T("Последняя проверка:") + " " + L.T(vm.DisplayProfileProbeText);
        var tooltip = "Di-Tunnel — " + status;
        tooltip = tooltip[..Math.Min(127, tooltip.Length)];
        // Avoid sending unchanged native tray/menu properties every second.
        if (tray.ToolTipText != tooltip) tray.ToolTipText = tooltip;
        SetMenuHeader(trayStatus!, status.Replace('\n', ' '));
        SetMenuHeader(showItem!, L.T("Открыть Di-Tunnel"));
        SetMenuHeader(connectItem!, L.T(vm.PowerText));
        if (connectItem!.IsEnabled != vm.CanConnect) connectItem.IsEnabled = vm.CanConnect;
        SetMenuHeader(exitItem!, L.T("Выйти"));
    }
    private static void SetMenuHeader(NativeMenuItem item, string header)
    {
        if (item.Header != header) item.Header = header;
    }

    public async Task ExitAsync()
    {
        if (exitStarted) return;
        exitStarted = true;
        closing = true;
        SavePlacement(); IsEnabled = false;
        if (DataContext is MainViewModel vm) await vm.PrepareToCloseAsync(TimeSpan.FromSeconds(8));
        canClose = true; Close();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
    }

    public async Task<string> CheckForUpdatesAsync(bool manual)
    {
        if (DataContext is not MainViewModel vm) return "Автообновление недоступно на этой платформе.";
        return await UpdateFlow.CheckAsync(pageHost, vm, manual, () =>
        {
            canClose = true;
            SavePlacement();
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown();
            else Close();
        });
    }
}
