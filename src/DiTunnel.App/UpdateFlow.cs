using Avalonia.Controls;
using DiTunnel.App.ViewModels;
using DiTunnel.App.Views;

namespace DiTunnel.App;

public static class UpdateFlow
{
    private static readonly SemaphoreSlim UpdateGate = new(1, 1);
    internal static Func<bool, Task<ReleaseCheckResult>> CheckRelease { get; set; } = onlyStable => ReleaseChecker.CheckAsync(onlyStable);
    internal static string Status { get; private set; } = "";
    internal static event Action? StatusChanged;

    private static void SetStatus(string message)
    {
        Status = message;
        StatusChanged?.Invoke();
    }

    public static Task<string> CheckAsync(ContentControl owner, MainViewModel vm, bool manual, Action? afterLaunch = null) =>
        CheckCoreAsync(vm, manual, UserSettings.Current, App.UpdateInstaller,
            () => CheckRelease(UserSettings.Current.OnlyStableUpdates),
            (release, canInstall) => Dialogs.AskUpdate(owner, release, canInstall), afterLaunch);

    internal static async Task<string> CheckCoreAsync(MainViewModel vm, bool manual, UserSettings settings, IUpdateInstaller? installer,
        Func<Task<ReleaseCheckResult>> check, Func<AppRelease, bool, Task<string?>> prompt, Action? afterLaunch = null)
    {
        if (!UpdateGate.Wait(0)) return "Проверка или установка обновления уже выполняется.";
        try
        {
            var message = installer is null ? "Автообновление недоступно на этой платформе."
                : await RunUpdateAsync(vm, manual, settings, installer, check, prompt, afterLaunch);
            SetStatus(message);
            return message;
        }
        finally { UpdateGate.Release(); }
    }

    private static async Task<string> RunUpdateAsync(MainViewModel vm, bool manual, UserSettings settings, IUpdateInstaller installer,
        Func<Task<ReleaseCheckResult>> check, Func<AppRelease, bool, Task<string?>> prompt, Action? afterLaunch)
    {
        const string checking = "Проверяем обновления…";
        SetStatus(checking);
        if (manual) vm.Notice = checking;
        var result = await check();
        if (result.Release is not { } release) { if (manual) vm.Notice = result.Message; return result.Message; }
        string? action;
        bool canInstall = release.InstallerUrl is not null && release.ChecksumUrl is not null;
        try { action = settings.InstallUpdatesAutomatically && canInstall ? "install" : await prompt(release, canInstall); }
        catch { return vm.Notice = "Не удалось показать предложение обновления. Попробуйте позже."; }
        if (action == "later") return "Напомним об обновлении при следующем запуске.";
        if (action != "install" || !canInstall) return result.Message;
        void Report(string message)
        {
            SetStatus(message);
            vm.Notice = message;
        }
        string path;
        var downloading = true;
        try
        {
            Report("Загружаем обновление…");
            var progress = new Progress<int>(value => { if (downloading) Report($"Загрузка обновления: {value}%"); });
            path = await installer.DownloadAsync(release, progress);
        }
        catch (UpdateInstallException error) { return vm.Notice = error.Message; }
        catch { return vm.Notice = "Не удалось скачать обновление или проверить контрольную сумму."; }
        finally { downloading = false; }
        if (vm.IsBusy) return vm.Notice = "Дождитесь завершения текущей операции и повторите обновление.";
        vm.IsBusy = true;
        try
        {
            Report("Обновление загружено. Отключаем VPN…");
            await vm.DisconnectForUpdateAsync();
            Report("Запускаем установку обновления…");
            await installer.LaunchAsync(path);
            if (afterLaunch is not null)
            {
                await vm.PrepareToCloseAsync(TimeSpan.FromSeconds(8));
                afterLaunch();
            }
        }
        catch (UpdateInstallException error) { return vm.Notice = error.Message; }
        catch { return vm.Notice = "Не удалось запустить обновление. Повторите установку из настроек."; }
        finally { vm.IsBusy = false; }
        return "Установщик обновления запущен.";
    }
}

public sealed class UpdateInstallException(string message) : Exception(message);
