using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;

namespace DiTunnel.App;

/// <summary>Lets the running taskbar group use the window's full state icon.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTaskbarIcon : IDisposable
{
    internal const string ApplicationId = "DiVintyInteractive.DiTunnel";
    private readonly Window window;
    private readonly bool enableShellHook;
    private readonly int mode;
    private readonly uint buttonCreated = RegisterWindowMessage("TaskbarButtonCreated");
    private BackgroundShellWorker? worker;
    private nint handle;
    private bool disposed;
    private int refreshRequested;
    internal static void InitializeProcess(string applicationId = ApplicationId) =>
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(applicationId));

    internal WindowsTaskbarIcon(Window window, bool enableShellHook = true, int mode = 1)
    {
        this.window = window; this.enableShellHook = enableShellHook; this.mode = mode;
        window.Opened += Opened; window.Closed += Closed;
        Win32Properties.AddWndProcHookCallback(window, WindowMessage);
        if (window.IsVisible) Opened(null, EventArgs.Empty);
    }

    internal void Update(WindowIcon icon)
    {
        // No shortcut mutation, relaunch properties, button recreation or overlay.
        if (disposed) return;
        if (!ReferenceEquals(window.Icon, icon)) window.Icon = icon;
        worker?.Signal();
    }

    private void Opened(object? sender, EventArgs args)
    {
        if (disposed || !enableShellHook || worker is not null ||
            !WindowsShellSymbolAbi.SupportsArchitecture(RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture)) return;
        handle = window.TryGetPlatformHandle()?.Handle ?? 0;
        if (handle == 0) return;
        var hwnd = handle;
        // The process AppUserModelID was set before the UI was created.
        // Do not set per-window shell properties or clear them in WM_DESTROY.
        uint attachedProcess = 0;
        var repaired = false;
        var nextAttempt = DateTime.MinValue;
        var failures = 0;
        worker = new BackgroundShellWorker(async cancellation =>
        {
            if (!repaired)
            {
                repaired = true;
                RepairShortcuts();
            }
            cancellation.ThrowIfCancellationRequested();
            var refresh = Interlocked.Exchange(ref refreshRequested, 0) != 0;
            if (refresh) nextAttempt = DateTime.MinValue;
            if (DateTime.UtcNow < nextAttempt) return;
            WindowsShellSymbols.GetWindowThreadProcessId(FindWindow("Shell_TrayWnd", null), out var currentProcess);
            if (currentProcess != 0 && currentProcess == attachedProcess &&
                GetProp(hwnd, "DiTunnel.ShellIcon.Status.v1") == 1)
            {
                if (refresh) PostRefresh();
                return;
            }
            WriteStatus("STAGE_SHELL_ICON_RESOLVING");
            try
            {
                var resolved = await WindowsShellSymbols.ResolveAsync(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                WindowsShellSymbols.GetWindowThreadProcessId(FindWindow("Shell_TrayWnd", null), out currentProcess);
                if (currentProcess != resolved.ProcessId) return;
                if (attachedProcess != 0)
                {
                    DiTunnelShellDetach(hwnd);
                    attachedProcess = 0;
                }
                cancellation.ThrowIfCancellationRequested();
                var symbols = resolved.Value;
                var status = DiTunnelShellAttach(hwnd, mode, ref symbols);
                if (status != 0) throw new System.ComponentModel.Win32Exception(unchecked((int)status));
                attachedProcess = currentProcess;
                failures = 0;
                PostRefresh();
                WriteStatus("STAGE_SHELL_ICON_READY");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception error)
            {
                nextAttempt = DateTime.UtcNow.AddSeconds(RetryDelay(++failures));
                WriteStatus("ERROR_SHELL_ICON_" + error.GetType().Name +
                    (error is System.ComponentModel.Win32Exception native ? $" {native.NativeErrorCode}" : ""));
                Trace.TraceWarning("Unable to enable VPN taskbar icon: {0}", error.Message);
            }
        }, () =>
        {
            // Serialized with attach, even if close occurred while attach was in progress.
            if (attachedProcess == 0) return;
            try { DiTunnelShellDetach(hwnd); }
            catch (Exception error) { Trace.TraceWarning("Unable to detach VPN taskbar icon: {0}", error.Message); }
        }, TimeSpan.FromSeconds(5));
    }
    private void Closed(object? sender, EventArgs args) => Dispose();

    private void PostRefresh() => Dispatcher.UIThread.Post(() =>
    {
        if (disposed) return;
        try { RefreshCurrentIcon(); }
        catch (Exception error) { Trace.TraceWarning("Unable to refresh VPN taskbar icon: {0}", error.Message); }
    });
    private static void RepairShortcuts()
    {
        // One-time recovery of launchers coloured by the previous implementation.
        // State changes never rewrite shortcuts. Custom/foreign icons are preserved.
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        var paths = new List<string> { Path.Combine(programs, "Di-Tunnel", "Di-Tunnel.lnk"), Path.Combine(programs, "Di-Tunnel.lnk") };
        var pinned = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");
        try { if (Directory.Exists(pinned)) paths.AddRange(Directory.EnumerateFiles(pinned, "*.lnk")); }
        catch (Exception error) { Trace.TraceWarning("Unable to enumerate legacy Di-Tunnel launchers: {0}", error.Message); }
        foreach (var path in paths.Where(File.Exists))
        {
            try
            {
                if (WindowsShellShortcut.Repair(path, Path.Combine(UserSettings.DataDirectory, "Icons"), Environment.ProcessPath!))
                    SHChangeNotify(0x2000, 0x0005 | 0x1000, path, 0);
            }
            catch (Exception error) { Trace.TraceWarning("Unable to restore legacy Di-Tunnel launcher: {0}", error.Message); }
        }
    }
    private nint WindowMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == buttonCreated && !disposed)
        {
            Interlocked.Exchange(ref refreshRequested, 1);
            worker?.Signal();
        }
        return 0;
    }
    internal void RefreshCurrentIcon()
    {
        if (window.Icon is not { } current) return;
        using var bytes = new MemoryStream();
        current.Save(bytes); bytes.Position = 0;
        window.Icon = new WindowIcon(bytes);
    }

    internal static int RetryDelay(int attempt) => attempt switch { <= 1 => 5, 2 => 10, 3 => 20, _ => 60 };

    private static void WriteStatus(string stage)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.StateDirectory);
            File.WriteAllText(Path.Combine(AppPaths.StateDirectory, "taskbar-icon.log"), $"{DateTimeOffset.UtcNow:O} {stage}\n");
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        window.Opened -= Opened; window.Closed -= Closed;
        Win32Properties.RemoveWndProcHookCallback(window, WindowMessage);
        worker?.Stop();
        // Never join the shell worker on the UI thread. The existing native
        // watchdog handles a destroyed HWND or process exit.
    }
    [DllImport("DiTunnel.ShellIcon.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    private static extern uint DiTunnelShellAttach(nint window, int mode, ref WindowsShellSymbols.Symbols symbols);
    [DllImport("DiTunnel.ShellIcon.dll", ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    private static extern uint DiTunnelShellDetach(nint window);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SetCurrentProcessExplicitAppUserModelID(string applicationId);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern void SHChangeNotify(uint eventId, uint flags, string item, nint other);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string name, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropertyVariant value);
    private static readonly Guid AppUserModelFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    internal static string? GetShortcutApplicationId(object shortcut)
    {
        var store = (IPropertyStore)shortcut;
        var key = new PropertyKey { Format = AppUserModelFormat, Id = 5 };
        Marshal.ThrowExceptionForHR(store.GetValue(ref key, out var value));
        try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; }
        finally { _ = PropVariantClear(ref value); }
    }
    internal static void SetShortcutApplicationId(object shortcut, string applicationId = ApplicationId)
    {
        var store = (IPropertyStore)shortcut;
        SetString(store, 5, applicationId);
        Marshal.ThrowExceptionForHR(store.Commit());
    }

    private static void SetString(IPropertyStore store, uint id, string? text)
    {
        var key = new PropertyKey { Format = AppUserModelFormat, Id = id };
        var value = text is null ? default : new PropertyVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(text) };
        try { Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value)); }
        finally { Marshal.FreeCoTaskMem(value.Pointer); }
    }


    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PropertyVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropertyVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropertyVariant value);
        [PreserveSig] int Commit();
    }

}
