using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Infrastructure.Xray;

namespace DiTunnel.Platform.Linux.Network;

public sealed class LinuxVpnCoordinator(Func<ILinuxVpnSession> createSession, Func<TimeSpan, CancellationToken, Task>? wait = null, TimeSpan? healthInterval = null) : IAsyncDisposable
{
    private readonly object gate = new();
    private Operation? active;
    private bool stopping;
    private bool recovering;
    private Operation? switchingFrom;
    private bool switching => switchingFrom is not null;
    private bool retainedProtection;
    public bool ProtectionActive { get { lock (gate) return active?.Session?.IsProtectionActive == true || retainedProtection; } }
    public void RecordRetainedProtection()
    {
        lock (gate) { retainedProtection = true; status = new(VpnConnectionState.Error, "Kill switch сохраняет блокировку. Нажмите «Восстановить сеть» для её снятия."); }
    }
    private VpnStatus status = VpnStatus.Disconnected;
    public VpnStatus Status { get { lock (gate) return status; } }
    public VpnStatus StatusFor(string sender)
    {
        lock (gate) return active is not null && active.Sender != sender
            ? new(VpnConnectionState.Error, "VPN принадлежит другому сеансу приложения.") : status;
    }
    public bool IsIdle { get { lock (gate) return active is null; } }
    public void RecordRecoveryFailure()
    {
        lock (gate) status = new(VpnConnectionState.Error, "Очистка предыдущей сессии не завершена. Нажмите «Восстановить сеть».");
    }
    private sealed class Operation(string sender, Guid id)
    {
        public string Sender { get; } = sender;
        public Guid Id { get; } = id;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILinuxVpnSession? Session { get; set; }
        public ILinuxVpnSession? RetainedProtectionSession { get; set; }
        public string ProfileContent { get; set; } = "";
        public bool ReleaseProtection { get; set; }
        public bool CancelledByClient { get; set; }
        public bool Probing { get; set; }
    }

    public async Task<ServerProbeResult> ProbeActiveTunnelAsync(string sender, Guid id, CancellationToken token)
    {
        Operation operation;
        ILinuxVpnSession session;
        CancellationTokenSource check;
        lock (gate)
        {
            if (active is not { } current || current.Sender != sender || current.Id != id ||
                status.State != VpnConnectionState.Connected || switching || current.Probing || current.Session is not { } running)
                return ProbePolicy.ActiveTunnelDeferred("Linux");
            operation = current;
            session = running;
            check = CancellationTokenSource.CreateLinkedTokenSource(token, operation.Cancellation.Token);
            operation.Probing = true;
        }
        using (check)
        try
        {
            check.CancelAfter(TimeSpan.FromSeconds(8));
            var result = await session.ProbeActiveTunnelAsync(check.Token).ConfigureAwait(false);
            lock (gate)
                return active == operation && !switching && status.State == VpnConnectionState.Connected && !check.IsCancellationRequested
                    ? result : ProbePolicy.ActiveTunnelDeferred("Linux");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ProbePolicy.ActiveTunnelDeferred("Linux"); }
        finally { lock (gate) operation.Probing = false; }
    }

    public async Task<ServerProbeResult?> TryProbeActiveProfileAsync(string sender, ImportedProfile profile, ServerProbeMode mode, CancellationToken token)
    {
        if (!AmneziaWgProfileConverter.IsAmneziaWg(profile)) return null;
        Operation operation;
        CancellationTokenSource check;
        lock (gate)
        {
            if (active is not { } current || current.Sender != sender || current.ProfileContent != profile.Content || status.State != VpnConnectionState.Connected) return null;
            operation = current;
            check = CancellationTokenSource.CreateLinkedTokenSource(token, operation.Cancellation.Token);
        }
        using var ownedCheck = check;
        var acquired = false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ILinuxVpnSession session;
            while (true)
            {
                check.Token.ThrowIfCancellationRequested();
                lock (gate)
                {
                    if (active != operation || switching || status.State != VpnConnectionState.Connected || operation.Session is null)
                        return ProbePolicy.ActiveTunnelDeferred("Linux");
                    if (!operation.Probing)
                    {
                        operation.Probing = acquired = true;
                        session = operation.Session;
                        break;
                    }
                }
                await Task.Delay(50, check.Token).ConfigureAwait(false);
            }
            var result = await session.ProbeProfileAsync(mode, check.Token).ConfigureAwait(false);
            check.Token.ThrowIfCancellationRequested();
            lock (gate) return active == operation && !switching && status.State == VpnConnectionState.Connected
                ? result ?? ProbePolicy.ActiveTunnelDeferred("Linux") : ProbePolicy.ActiveTunnelDeferred("Linux");
        }
        catch (Exception) when (check.IsCancellationRequested && !token.IsCancellationRequested) { return ProbePolicy.ActiveTunnelDeferred("Linux"); }
        catch (Exception error) when (!token.IsCancellationRequested)
        { return ProbePolicy.Failure(error, "Xray", mode == ServerProbeMode.Https ? "HTTPS" : "TLS", watch.Elapsed.TotalMilliseconds, "Linux"); }
        finally { if (acquired) lock (gate) operation.Probing = false; }
    }

    public Task ConnectAsync(string sender, Guid id, ImportedProfile profile, Func<CancellationToken, Task<bool>> authorize, LinuxVpnPolicy? policy = null)
    {
        Operation operation;
        lock (gate)
        {
            if (stopping || recovering || switching || active is not null) throw new InvalidOperationException("Сетевая служба уже обслуживает сессию VPN.");
            active = operation = new(sender, id) { ProfileContent = profile.Content };
            status = new(VpnConnectionState.Connecting);
        }
        // Reserve ownership synchronously, before authorization can yield.
        _ = RunAsync(operation, profile, authorize, policy ?? LinuxVpnPolicy.Default);
        return operation.Ready.Task;
    }

    public async Task SwitchAsync(string sender, Guid id, ImportedProfile profile,
        Func<CancellationToken, Task<bool>> authorize, LinuxVpnPolicy policy)
    {
        Operation operation;
        CancellationToken ownerToken;
        ILinuxVpnSession session;
        lock (gate)
        {
            operation = active ?? throw new InvalidOperationException("Нет активной сессии VPN.");
            if (operation.Sender != sender || operation.Id != id) throw new UnauthorizedAccessException();
            if (stopping || recovering || switching || status.State != VpnConnectionState.Connected ||
                !operation.Ready.Task.IsCompletedSuccessfully) throw new InvalidOperationException();
            ownerToken = operation.Cancellation.Token;
            session = operation.Session ?? throw new InvalidOperationException();
            switchingFrom = operation;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            if (!await authorize(timeout.Token).ConfigureAwait(false)) throw new UnauthorizedAccessException();
            timeout.Token.ThrowIfCancellationRequested();
            await session.PrepareAsync(profile, policy, timeout.Token).ConfigureAwait(false);
            lock (gate)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (active != operation || operation.Session != session || status.State != VpnConnectionState.Connected)
                    throw new InvalidOperationException("Предыдущая сессия завершилась.");
                // Keep the old kernel firewall and ownership journal throughout teardown.
                operation.ReleaseProtection = false;
                operation.Cancellation.Cancel();
            }
            await operation.Completed.Task.ConfigureAwait(false);
            Operation next;
            lock (gate)
            {
                if (stopping || recovering || active is not null || operation.CancelledByClient) throw new OperationCanceledException();
                active = next = new(sender, id) { ProfileContent = profile.Content };
                status = new(VpnConnectionState.Reconnecting);
            }
            _ = RunAsync(next, profile, authorize, policy);
            await next.Ready.Task.ConfigureAwait(false);
        }
        finally { lock (gate) switchingFrom = null; }
    }

    private async Task RunAsync(Operation operation, ImportedProfile profile, Func<CancellationToken, Task<bool>> authorize, LinuxVpnPolicy policy)
    {
        Exception? failure = null;
        var history = new ConnectionAttemptHistory();
        var attempt = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Cancellation.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            if (!await authorize(deadline.Token).ConfigureAwait(false)) throw new UnauthorizedAccessException();
            deadline.Token.ThrowIfCancellationRequested();
            async Task EstablishAsync()
            {
            await ConnectionAttempts.RunAsync(async (number, cancellation) =>
            {
                attempt = number;
                var attemptWatch = System.Diagnostics.Stopwatch.StartNew();
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                startup.CancelAfter(TimeSpan.FromSeconds(90));
                operation.Session = createSession();
                try
                {
                    await operation.Session.StartAsync(profile, policy, startup.Token).ConfigureAwait(false);
                    var result = await operation.Session.VerifyStartupAsync(startup.Token).ConfigureAwait(false);
                    result = history.Record(result, number);
                    if (!result.IsDeferred) ConnectionAttempts.RequireVerified(result);
                    lock (gate) { retainedProtection = false; status = new(VpnConnectionState.Connected,
                        result.Diagnostics?.ProfileConfirmed == true ? "VPN подключён." : "Туннель запущен. Проверка через туннель недоступна.",
                        ConnectedAt: DateTimeOffset.UtcNow, DelayMilliseconds: result.Milliseconds, Probe: result); }
                }
                catch (Exception error)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var result = history.Record(ProbePolicy.Failure(error, operation.Session.StartupStage, "HTTPS", (error as ProbeFailureException)?.Diagnostics?.DurationMilliseconds ?? attemptWatch.Elapsed.TotalMilliseconds, "Linux"), number);
                    // Await owned route/DNS cleanup before a fresh session; retained
                    // firewall ownership is adopted by StartAsync on the next attempt.
                    lock (gate) retainedProtection |= operation.Session.IsProtectionActive;
                    await operation.Session.DisposeAsync().ConfigureAwait(false);
                    if (operation.Session.IsProtectionActive) operation.RetainedProtectionSession = operation.Session;
                    operation.Session = null;
                    throw new ProbeFailureException(result.Diagnostics!.Stage, result.Diagnostics.ErrorType) { Diagnostics = result.Diagnostics };
                }
            }, async (schedule, error, cancellation) =>
            {
                lock (gate) status = new(VpnConnectionState.Connecting, $"Подключаем VPN, попытка {schedule.Attempt} из {ConnectionAttempts.MaximumAttempts}…");
                if (schedule.Attempt > 1) await (wait ?? Task.Delay)(schedule.Delay, cancellation).ConfigureAwait(false);
            }, operation.Cancellation.Token).ConfigureAwait(false);
            }
            await EstablishAsync();
            operation.Ready.TrySetResult();
            while (true)
            {
                var recovery = await WaitForRecoveryAsync(operation.Session!, operation.Cancellation.Token,
                    token => ProbeActiveTunnelAsync(operation.Sender, operation.Id, token), delay =>
                    { lock (gate) if (active == operation && status.State == VpnConnectionState.Connected) status = status with { DelayMilliseconds = delay }; },
                    healthInterval ?? TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                lock (gate) { retainedProtection |= operation.Session!.IsProtectionActive; status = new(VpnConnectionState.Reconnecting, "Восстанавливаем VPN…", Probe: recovery); }
                await operation.Session!.DisposeAsync().ConfigureAwait(false);
                if (operation.Session.IsProtectionActive) operation.RetainedProtectionSession = operation.Session;
                operation.Session = null;
                history = new ConnectionAttemptHistory();
                attempt = 0;
                await EstablishAsync();
            }
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            var cleanupFailed = false;
            lock (gate) status = new(VpnConnectionState.Disconnecting);
            operation.Cancellation.Cancel();
            try
            {
                if (operation.Session is not null)
                {
                    await operation.Session.DisposeAsync().ConfigureAwait(false);
                }
                // A failed retry can leave no live session, but the disposed owner still
                // owns the retained firewall. Release exactly that owner on explicit disconnect.
                if (operation.ReleaseProtection)
                {
                    var protectionOwner = operation.Session?.IsProtectionActive == true
                        ? operation.Session : operation.RetainedProtectionSession ?? operation.Session;
                    if (protectionOwner is not null) await protectionOwner.ReleaseProtectionAsync().ConfigureAwait(false);
                    lock (gate) retainedProtection = false;
                    operation.RetainedProtectionSession = null;
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                lock (gate) status = new(VpnConnectionState.Error, "Очистка сети не завершена. Нажмите «Восстановить сеть».");
                // Retain ownership and session for retry; never acknowledge successful cleanup.
                operation.Ready.TrySetException(new InvalidOperationException("Не удалось завершить подключение и очистить сеть."));
                operation.Completed.TrySetException(new InvalidOperationException("Очистка сети не завершена."));
                _ = operation.Completed.Task.Exception;
                cleanupFailed = true;
            }
            if (!cleanupFailed)
            {
            var diagnosticResult = failure is null ? null : history.Record(ProbePolicy.Failure(failure,
                operation.Session?.StartupStage ?? "Авторизация polkit", "HTTPS", (failure as ProbeFailureException)?.Diagnostics?.DurationMilliseconds ?? watch.Elapsed.TotalMilliseconds, "Linux"), Math.Max(1, attempt));
            var diagnostics = diagnosticResult?.Diagnostics;
            lock (gate)
            {
                active = null;
                retainedProtection |= operation.Session?.IsProtectionActive == true;
                var message = retainedProtection ? "Kill switch сохраняет блокировку. Нажмите «Восстановить сеть» для её снятия."
                    : "Подключение VPN завершилось с ошибкой; собственные сетевые объекты очищены.";
                status = !retainedProtection && failure is null ? VpnStatus.Disconnected : new(VpnConnectionState.Error,
                    diagnostics is null ? message : (failure is ConnectionAttemptsExhaustedException ? failure.Message : diagnosticResult!.Message) + "\n" + message, Probe: diagnosticResult);
            }
            if (failure is null) operation.Ready.TrySetCanceled();
            else operation.Ready.TrySetException(new InvalidOperationException("Не удалось подключить VPN. Проверьте профиль, права и доступность службы."));
            operation.Completed.TrySetResult();
            operation.Cancellation.Dispose();
            }
        }
    }

    private static async Task<ServerProbeResult> WaitForRecoveryAsync(ILinuxVpnSession session, CancellationToken token, Func<CancellationToken, Task<ServerProbeResult>> probe, Action<double> observeDelay, TimeSpan interval)
    {
        using var health = CancellationTokenSource.CreateLinkedTokenSource(token);
        var exited = session.WaitForExitAsync(health.Token);
        try
        {
            var failures = 0;
            while (true)
            {
                if (await Task.WhenAny(exited, Task.Delay(interval, health.Token)).ConfigureAwait(false) == exited)
                {
                    token.ThrowIfCancellationRequested();
                    return ProbePolicy.Failure(new ProbeFailureException("Служба VPN", "ServiceStopped"), "Служба VPN", "HTTPS", 0, "Linux");
                }
                token.ThrowIfCancellationRequested();
                using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                check.CancelAfter(TimeSpan.FromSeconds(8));
                ServerProbeResult result;
                try { result = await probe(check.Token).ConfigureAwait(false); }
                catch (Exception error) when (!token.IsCancellationRequested) { result = ProbePolicy.Failure(error, "HTTPS", "HTTPS", 8000, "Linux"); }
                if (result.IsDeferred) continue;
                if (ConnectionAttempts.IsVerified(result)) observeDelay(result.Milliseconds!.Value);
                failures = ConnectionAttempts.IsVerified(result) ? 0 : failures + 1;
                if (failures >= 2) return result;
            }
        }
        finally
        {
            health.Cancel();
            try { await exited.ConfigureAwait(false); } catch (Exception) when (!token.IsCancellationRequested) { }
        }
    }

    public async Task DisconnectAsync(string sender, Guid id)
    {
        Operation? operation;
        lock (gate)
        {
            operation = active ?? switchingFrom;
            if (operation is null) return;
            if (operation.Sender != sender || operation.Id != id) throw new UnauthorizedAccessException();
            // A failed Connect reply must not let automatic client cleanup release a retained KS.
            operation.CancelledByClient = true;
            if (active is null) return;
            operation.ReleaseProtection = operation.Ready.Task.IsCompletedSuccessfully;
            status = new(VpnConnectionState.Disconnecting);
            operation.Cancellation.Cancel();
        }
        await operation.Completed.Task.ConfigureAwait(false);
    }

    public async Task RestoreAsync(string sender, bool authorizedRecovery = false)
    {
        Operation? operation;
        lock (gate)
        {
            operation = active;
            if (operation is null) { status = VpnStatus.Disconnected; return; }
            if (operation.Sender != sender && !(authorizedRecovery && operation.Completed.Task.IsCompleted)) throw new UnauthorizedAccessException();
            operation.Cancellation.Cancel();
        }
        try { await operation.Completed.Task.ConfigureAwait(false); } catch { }
        lock (gate) if (active != operation) return;
        if (operation.Session is not null)
        {
            await operation.Session.DisposeAsync().ConfigureAwait(false);
        }
        var protectionOwner = operation.Session?.IsProtectionActive == true
            ? operation.Session : operation.RetainedProtectionSession ?? operation.Session;
        if (protectionOwner is not null) await protectionOwner.ReleaseProtectionAsync().ConfigureAwait(false);
        lock (gate) { if (active == operation) active = null; retainedProtection = false; status = VpnStatus.Disconnected; }
        operation.Cancellation.Dispose();
    }

    public async Task SenderDisconnectedAsync(string sender)
    {
        Operation? operation;
        lock (gate)
        {
            // The old session may already have cleared active while SwitchAsync
            // is still awaiting Completed. A vanished owner cannot start a successor.
            operation = active ?? switchingFrom;
            if (operation?.Sender != sender) return;
            operation.CancelledByClient = true;
            if (active is null) return;
            operation.Cancellation.Cancel();
        }
        try { await operation.Completed.Task.ConfigureAwait(false); }
        catch { /* Retained error state allows an authorized recovery on the next UI launch. */ }
    }

    public async Task RecoverAsync(string sender, Func<CancellationToken, Task<bool>> authorize, Func<Task> recover)
    {
        lock (gate)
        {
            if (stopping || recovering || switching) throw new InvalidOperationException();
            recovering = true;
        }
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            if (!await authorize(deadline.Token).ConfigureAwait(false)) throw new UnauthorizedAccessException();
            await RestoreAsync(sender, authorizedRecovery: true).ConfigureAwait(false);
            await recover().ConfigureAwait(false);
            lock (gate) { retainedProtection = false; status = VpnStatus.Disconnected; }
        }
        catch (UnauthorizedAccessException) { throw; }
        catch
        {
            lock (gate) status = new(VpnConnectionState.Error, "Очистка сети не завершена. Нажмите «Восстановить сеть».");
            throw;
        }
        finally { lock (gate) recovering = false; }
    }

    public async ValueTask DisposeAsync()
    {
        Operation? operation;
        lock (gate) { stopping = true; operation = active; }
        if (operation is not null) { operation.Cancellation.Cancel(); try { await operation.Completed.Task.ConfigureAwait(false); } catch { } }
    }
}
