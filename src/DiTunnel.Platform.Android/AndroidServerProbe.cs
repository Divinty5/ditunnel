using Android.Content;
using Android.Net;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;
using DiTunnel.Infrastructure.Xray;
using System.Diagnostics;

namespace DiTunnel.Platform.Android;

public sealed class AndroidServerProbe(Context context) : IProgressiveServerProbe, IActiveTunnelProbe
{
    private static readonly SemaphoreSlim XrayProbeGate = new(1, 1);
    private static readonly AdaptiveProbeGate RuntimeGate = new(5);
    private readonly Context context = context.ApplicationContext ?? context;

    public async Task<ServerProbeResult> ProbeAsync(ImportedProfile profile, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast)
        => (await ProbeManyAsync([profile], cancellationToken, mode))[0];

    public Task<IReadOnlyList<ServerProbeResult>> ProbeManyAsync(IReadOnlyList<ImportedProfile> profiles, CancellationToken cancellationToken = default, ServerProbeMode mode = ServerProbeMode.Fast)
        => Task.Run(() => ProbeManyCoreAsync(profiles, null, cancellationToken, mode), cancellationToken);

    public Task<IReadOnlyList<ServerProbeResult>> ProbeManyAsync(IReadOnlyList<ImportedProfile> profiles,
        IProgress<(int Index, ServerProbeResult Result)> progress, CancellationToken cancellationToken, ServerProbeMode mode)
        => Task.Run(() => ProbeManyCoreAsync(profiles, progress, cancellationToken, mode), cancellationToken);

    private async Task<IReadOnlyList<ServerProbeResult>> ProbeManyCoreAsync(IReadOnlyList<ImportedProfile> profiles,
        IProgress<(int Index, ServerProbeResult Result)>? progress, CancellationToken cancellationToken, ServerProbeMode mode)
    {
        AndroidAppDiagnostics.Record(AppDiagnosticEventKind.ProbeBatchStarted, mode == ServerProbeMode.Https ? "HTTPS" : "Fast", profiles.Count);
        try { return await ProbeManyBatchAsync(profiles, progress, cancellationToken, mode); }
        finally { AndroidAppDiagnostics.Record(AppDiagnosticEventKind.ProbeBatchFinished, cancellationToken.IsCancellationRequested ? "Cancelled" : "None", profiles.Count); }
    }

    private async Task<ServerProbeResult> ProbeRuntimeAsync(Func<CancellationToken, Task<ServerProbeResult>> probe, string protocol, CancellationToken token)
        => await RuntimeGate.RunAsync(() => AndroidAppDiagnostics.ReadParallelism(context), async currentToken =>
        {
            AndroidAppDiagnostics.Record(AppDiagnosticEventKind.ProbeStarted, protocol, running: RuntimeGate.Running, limit: AndroidAppDiagnostics.Parallelism);
            try
            {
                var result = await probe(currentToken);
                AppDiagnosticEvents.Record(new(DateTimeOffset.UtcNow, AppDiagnosticEventKind.ProbeFinished, result.Diagnostics?.ErrorType ?? "Unknown",
                    Running: RuntimeGate.Running, Limit: AndroidAppDiagnostics.Parallelism, Stage: result.Diagnostics?.Stage ?? "",
                    DurationMilliseconds: (long)(result.Diagnostics?.DurationMilliseconds ?? 0)));
                return result;
            }
            catch (OperationCanceledException) { AndroidAppDiagnostics.Record(AppDiagnosticEventKind.ProbeFinished, "Cancelled"); throw; }
            catch (Exception error) { AppDiagnosticEvents.Failure(protocol == "AWG" ? "AmneziaWG" : "Xray", error); throw; }
        }, token);

    private async Task<IReadOnlyList<ServerProbeResult>> ProbeManyBatchAsync(IReadOnlyList<ImportedProfile> profiles,
        IProgress<(int Index, ServerProbeResult Result)>? progress, CancellationToken cancellationToken, ServerProbeMode mode)
    {
        var results = new ServerProbeResult?[profiles.Count];
        void Complete(int index, ServerProbeResult result)
        {
            if (cancellationToken.IsCancellationRequested || results[index] is not null) return;
            results[index] = result;
            progress?.Report((index, result));
        }
        try
        {
            await XrayProbeGate.WaitAsync(cancellationToken);
            try
            {
                if (mode == ServerProbeMode.Https && IsOffline())
                {
                    var offline = ProbePolicy.NetworkUnavailable("HTTPS", 0, "Android");
                    for (var index = 0; index < profiles.Count; index++) Complete(index, offline);
                    cancellationToken.ThrowIfCancellationRequested();
                    return results.Select(result => result!).ToArray();
                }
                var configurations = new XrayProfileConfiguration?[profiles.Count];
                var awgIndexes = new List<int>();
                for (var index = 0; index < profiles.Count; index++)
                {
                    // AWG list probes use a separate helper with no system TUN.
                    // Only missing VPN permission defers an offline check.
                    if (AmneziaWgProfileConverter.IsAmneziaWg(profiles[index]))
                        awgIndexes.Add(index);
                    else
                    {
                        try { configurations[index] = XrayProfileConverter.Convert(profiles[index]); }
                        catch (Exception) when (!cancellationToken.IsCancellationRequested)
                        { Complete(index, ProbeFailure(new AndroidProbeException("Профиль", "Configuration"), "Профиль")); }
                    }
                }
                async Task RunAwgAsync()
                {
                    // AWG is serial and shares the current memory budget with Xray.
                    foreach (var index in awgIndexes)
                        Complete(index, await AndroidProbeFailureIsolation.RunAsync(
                            () => ProbeRuntimeAsync(token => ProbeAmneziaWgAsync(profiles[index], mode, token), "AWG", cancellationToken),
                            error => ProbeFailure(error, "AmneziaWG"), cancellationToken));
                }
                async Task RunXrayAsync()
                {
                var indexes = Enumerable.Range(0, profiles.Count).Where(index => configurations[index] is not null).ToArray();
                var runtimeIndexes = indexes;
                if (mode == ServerProbeMode.Fast)
                {
                    await Parallel.ForEachAsync(indexes.Where(index => configurations[index]!.ServerTransport != KillSwitchTransportProtocol.Udp),
                        new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = cancellationToken },
                        async (index, token) =>
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeout.CancelAfter(TimeSpan.FromSeconds(12));
                            Complete(index, await MeasureTcpProfileAsync(configurations[index]!, timeout.Token, token));
                        });
                    runtimeIndexes = indexes.Where(index => configurations[index]!.ServerTransport == KillSwitchTransportProtocol.Udp).ToArray();
                }
                await Parallel.ForEachAsync(runtimeIndexes,
                    new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = cancellationToken },
                    async (index, token) =>
                    {
                        var watch = Stopwatch.StartNew();
                        Complete(index, await AndroidProbeFailureIsolation.RunAsync(
                            () => ProbeRuntimeAsync(currentToken => AndroidProbeServiceBridge.ProbeAsync(context, profiles[index], currentToken), "Xray", token),
                            error => AndroidProbePolicy.ServiceFailure(error, watch.Elapsed.TotalMilliseconds), token));
                    });
                }
                await Task.WhenAll(RunAwgAsync(), RunXrayAsync());
            }
            finally { XrayProbeGate.Release(); }
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FillMissing(results, AndroidProbePolicy.ServiceFailure(error, 0));
        }
        FillMissing(results, AndroidProbePolicy.ServiceFailure(new InvalidOperationException(), 0));
        return results.Select(result => result!).ToArray();
    }

    private static ServerProbeResult ProbeFailure(Exception error, string stage) => AndroidProbePolicy.Failure(error, stage, "HTTPS", 0);

    private async Task<ServerProbeResult> ProbeAmneziaWgAsync(ImportedProfile profile, ServerProbeMode mode, CancellationToken cancellationToken)
        => mode == ServerProbeMode.Https
            ? await AndroidAwgProbeRetry.RunAsync(token => ProbeAmneziaWgOnceAsync(profile, mode, token), cancellationToken)
            : await ProbeAmneziaWgOnceAsync(profile, mode, cancellationToken);

    private async Task<ServerProbeResult> ProbeAmneziaWgOnceAsync(ImportedProfile profile, ServerProbeMode mode, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var stage = "Профиль";
        if (AndroidVpnRuntimeState.ReadActiveProfile(context)?.Content != profile.Content)
        {
            using var permission = global::Android.Net.VpnService.Prepare(context);
            if (permission is not null) return new(null, "AmneziaWG: сначала предоставьте разрешение на VPN", IsDeferred: true);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(mode == ServerProbeMode.Fast ? 25 : 35));
            try
            {
                var configuration = AmneziaWgProfileConverter.Convert(profile);
                var network = PhysicalNetwork();
                if (network is null) return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");
                stage = "DNS сервера";
                var addresses = await Task.Run(() => network.GetAllByName(configuration.ServerHost), timeout.Token)
                    .WaitAsync(TimeSpan.FromSeconds(8), timeout.Token);
                var address = addresses?.OrderBy(item => item.HostAddress?.Contains(':') == true ? 1 : 0).FirstOrDefault()?.HostAddress;
                if (address is null) throw new AndroidProbeException(stage, "Dns");
                stage = "AmneziaWG";
                // A dedicated probe process cannot stop or replace the active AWG helper.
                // It owns no TUN: only this test traffic goes through its SOCKS/netstack.
                await using var bridge = new AndroidAwgBridgeClient(context, configuration, address, network.NetworkHandle, _ => { }, probe: true);
                await bridge.StartAsync(timeout.Token);
                // An authenticated handshake alone does not verify HTTPS/data forwarding.
                stage = "HTTPS";
                var result = await bridge.ProbeHttpsAsync(timeout.Token);
                if (result.Milliseconds is null && IsOffline())
                    return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");
                return result with { Diagnostics = result.Diagnostics! with { DurationMilliseconds = watch.Elapsed.TotalMilliseconds } };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return stage != "Профиль" && IsOffline() ? ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android")
                    : AndroidProbePolicy.Failure(error, stage, "HTTPS", watch.Elapsed.TotalMilliseconds);
            }
        }
        return mode == ServerProbeMode.Https
            ? await AndroidProbePolicy.RetryTimeoutAsync(() => ProbeActiveTunnelAsync(cancellationToken))
            : await ProbeActiveTunnelAsync(cancellationToken);
    }

    // Bind explicitly to the VPN Network; widget latency must never use a physical network fallback.
    public async Task<ServerProbeResult> ProbeActiveTunnelAsync(CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        Network? network = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsOffline()) return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");
            var manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
            // The STARTED broadcast may precede the system's VPN Network registration.
            for (var attempt = 0; attempt < 6 && network is null; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
#pragma warning disable CA1422
                network = manager?.GetAllNetworks().FirstOrDefault(candidate =>
                    manager.GetNetworkCapabilities(candidate)?.HasTransport(TransportType.Vpn) == true);
#pragma warning restore CA1422
                if (network is null && attempt < 5) await Task.Delay(200, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) { return AndroidProbePolicy.ActiveTunnelResult(ProbeFailure(error, "TUN")); }
        if (network is null) return ProbeFailure(new AndroidProbeException("TUN", "Connection"), "TUN");
        var result = await AndroidProbePolicy.CheckHttpsAsync((target, token) => Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var url = new Java.Net.URL(target.AbsoluteUri);
            using var opened = network.OpenConnection(url, Java.Net.Proxy.NoProxy);
            if (opened is not Java.Net.HttpURLConnection connection) throw new AndroidProbeException("HTTPS", "Internal");
            connection.ConnectTimeout = (int)ProbePolicy.ActiveHttpsAttemptBudget.TotalMilliseconds;
            connection.ReadTimeout = (int)ProbePolicy.ActiveHttpsAttemptBudget.TotalMilliseconds;
            connection.UseCaches = false;
            connection.InstanceFollowRedirects = false;
            var closed = 0;
            void Disconnect()
            {
                if (Interlocked.Exchange(ref closed, 1) != 0) return;
                try { connection.Disconnect(); }
                catch (Java.Lang.Exception) { }
            }
            using var registration = token.Register(Disconnect);
            try
            {
                AndroidProbePolicy.ValidateResponse(target, (int)connection.ResponseCode);
                token.ThrowIfCancellationRequested();
            }
            catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
            finally { Disconnect(); }
        }, token), cancellationToken, ProbePolicy.ActiveHttpsAttemptBudget);
        if (result.Milliseconds is null && IsOffline())
            return ProbePolicy.NetworkUnavailable("HTTPS", watch.Elapsed.TotalMilliseconds, "Android");
        return AndroidProbePolicy.ActiveTunnelResult(result);
    }

    private static void FillMissing(ServerProbeResult?[] results, ServerProbeResult failure)
    {
        for (var index = 0; index < results.Length; index++) results[index] ??= failure;
    }

    private async Task<ServerProbeResult> MeasureTcpProfileAsync(XrayProfileConfiguration configuration,
        CancellationToken timeout, CancellationToken caller)
    {
        var watch = Stopwatch.StartNew();
        return await AndroidProbeFailureIsolation.RunAsync(() => Task.Run(() =>
        {
            var milliseconds = MeasureTcp(configuration.ServerHost, configuration.ServerPort, timeout);
            return AndroidProbePolicy.Success(milliseconds, "TCP", "Подключение к серверу", false);
        }, timeout), error => IsOffline() ? ProbePolicy.NetworkUnavailable("TCP", watch.Elapsed.TotalMilliseconds, "Android")
            : AndroidProbePolicy.Failure(timeout.IsCancellationRequested ? new TimeoutException() : error,
                "Подключение к серверу", "TCP", watch.Elapsed.TotalMilliseconds), caller);
    }

    private double MeasureTcp(string host, int port, CancellationToken cancellationToken)
    {
        var network = PhysicalNetwork() ?? throw new AndroidProbeException("Сеть", "Offline");
        using var socket = network.SocketFactory?.CreateSocket()
            ?? throw new InvalidOperationException("Android не создал сетевой сокет.");
        var closed = 0;
        void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try { socket.Close(); }
            catch (Java.Lang.Exception) { } // Keep the original probe diagnosis.
        }
        using var registration = cancellationToken.Register(Close);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            Java.Net.InetAddress? address;
            try
            {
                address = System.Net.IPAddress.TryParse(host, out var parsed)
                    ? Java.Net.InetAddress.GetByAddress(parsed.GetAddressBytes())
                    : (network.GetAllByName(host) ?? []).FirstOrDefault();
            }
            catch (Exception error) { throw new AndroidProbeException("DNS сервера", AndroidProbePolicy.Classify(error)); }
            if (address is null) throw new AndroidProbeException("DNS сервера", "Dns");
            using (address)
            using (var endpoint = new Java.Net.InetSocketAddress(address, port))
            {
                cancellationToken.ThrowIfCancellationRequested();
                socket.Connect(endpoint, 8000);
                cancellationToken.ThrowIfCancellationRequested();
                return watch.Elapsed.TotalMilliseconds;
            }
        }
        finally { Close(); }
    }

    private Network? PhysicalNetwork() => context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager
        ? AndroidXrayProbeRunner.FindPhysicalNetwork(manager)
        : throw new AndroidProbeException("Служба проверки", "Runtime");

    private bool IsOffline()
    {
        try { return AndroidXrayProbeRunner.IsOffline(context.GetSystemService(Context.ConnectivityService) as ConnectivityManager); }
        catch (Java.Lang.Exception) { return false; }
    }
}
