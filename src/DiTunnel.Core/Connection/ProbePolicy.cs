using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;

namespace DiTunnel.Core.Connection;

public class ProbeFailureException(string stage, string errorType, string? message = null) : InvalidOperationException(message ?? ProbePolicy.ShortFailure(errorType, stage))
{
    public ProbeDiagnostics? Diagnostics { get; init; }
    public string Stage { get; } = stage;
    public string ErrorType { get; } = errorType;
}

// Common result vocabulary and control targets; platform-specific routing stays in each backend.
public static class ProbePolicy
{
    public const string NetworkChangedMessage = "Сеть изменилась. Восстанавливаем VPN…";

    public static ServerProbeResult WithAwgHandshake(ServerProbeResult result, ProbeHandshakeDiagnostics? handshake) =>
        handshake is null || result.Diagnostics is not { } diagnostics ? result
            : result with { Diagnostics = diagnostics with { AwgHandshake = handshake } };
    public static ServerProbeResult WithConnectionAttempt(ServerProbeResult result, int attempt, int limit) =>
        result.Diagnostics is not { } diagnostics ? result : result with
        {
            Diagnostics = diagnostics with { Connection = new(attempt, limit) }
        };

    public static ServerProbeResult WithProfileContext(ServerProbeResult result, DiTunnel.Core.Profiles.ImportedProfile profile) =>
        result.Diagnostics is not { } diagnostics ? result : result with
        {
            Diagnostics = diagnostics with { ProfileName = profile.DisplayName, SubscriptionName = profile.SourceName }
        };

    public static ServerProbeResult WithSocketDiagnostics(ServerProbeResult result, ProbeSocketDiagnostics sockets)
    {
        if (result.Diagnostics is not { } diagnostics) return result;
        if (!diagnostics.ProfileConfirmed && diagnostics.ErrorType != "Offline" && (sockets.ProtectionFailures > 0 || sockets.BindingFailures > 0))
        {
            var stage = sockets.ProtectionFailures > 0 ? "Защита сокета" : "Привязка сокета";
            var failure = Failure(new ProbeFailureException(stage, "Connection"), stage, diagnostics.Method,
                diagnostics.DurationMilliseconds, diagnostics.Platform);
            result = failure with { IsDeferred = true, Diagnostics = diagnostics with
                { Stage = stage, ErrorType = "Connection", ProfileConfirmed = false, TransportConfirmed = null } };
        }
        return result with { Diagnostics = result.Diagnostics! with { Sockets = sockets } };
    }

    // The primary matches the desktop HTTPS check. The independent fallback also tests DNS.
    public static readonly Uri Primary = new("https://1.1.1.1/cdn-cgi/trace");
    public static readonly Uri Fallback = new("https://www.gstatic.com/generate_204");
    public static readonly Uri TransportControl = new("http://www.gstatic.com/generate_204");
    public static TimeSpan ActiveHttpsAttemptBudget { get; } = TimeSpan.FromSeconds(5);
    public static ServerProbeResult ActiveTunnelDeferred(string platform) => new(null,
        "Проверка через туннель недоступна", IsDeferred: true,
        Diagnostics: new("HTTPS", "TUN", "Unconfirmed", 0, false, VersionFor(platform), Platform: platform));
    public static ServerProbeResult NetworkUnavailable(string method, double milliseconds, string platform) =>
        Failure(new ProbeFailureException("Сеть", "Offline"), "Сеть", method, milliseconds, platform);
    public static string VersionFor(string platform) => typeof(ProbePolicy).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key == platform + "Version")?.Value ?? "unknown";

    public static ServerProbeResult Success(double milliseconds, string method, string stage, bool confirmed,
        string attempts = "", string platform = "Android") => new(milliseconds,
            $"{method} · {milliseconds:F0} мс",
            Diagnostics: new(method, stage, "None", milliseconds, confirmed, VersionFor(platform), attempts, platform));

    public static ServerProbeResult Failure(Exception error, string stage, string method, double milliseconds, string platform = "Android")
    {
        var kind = Classify(error);
        if (stage == "HTTPS" && kind is "Tls" or "Dns") stage = kind == "Tls" ? "TLS" : "DNS контрольного адреса";
        if (error is ProbeFailureException known) { stage = known.Stage; kind = known.ErrorType; }
        if (stage is "Профиль" or "Profile" && error is InvalidOperationException) kind = "Configuration";
        if (stage is "AmneziaWG" or "Xray" && kind == "Internal") kind = "Runtime";
        var attempts = (error as ProbeFailureException)?.Diagnostics?.Attempts ?? "";
        return new(null, ShortFailure(kind, stage), IsDeferred: kind is "Offline" or "RuntimeApi" or "RuntimeAssets",
            Diagnostics: new(method, stage, kind, milliseconds, false, VersionFor(platform), attempts, platform,
                AwgHandshake: (error as ProbeFailureException)?.Diagnostics?.AwgHandshake,
                ServiceExitReason: (error as ProbeFailureException)?.Diagnostics?.ServiceExitReason,
                XrayFailure: (error as XrayStartupException)?.Reason ?? (error as ProbeFailureException)?.Diagnostics?.XrayFailure));
    }

    public static string ShortFailure(string kind, string stage)
    {
        if (kind == "ServiceStopped" && stage == "Служба проверки") return "Сбой проверки";
        var reason = kind switch
        {
            "Timeout" => "Тайм-аут",
            "Dns" => "Ошибка DNS",
            "Tls" => "Ошибка TLS",
            "Connection" => "Ошибка соединения",
            "ControlService" => "Ошибка контрольного сайта",
            "Configuration" => "Ошибка конфигурации",
            "Runtime" => "Ошибка запуска",
            "RuntimeApi" => "Несовместимый API ядра",
            "RuntimeAssets" => "Нет файлов ядра",
            "Offline" => "Нет подключения к интернету",
            "ServiceStopped" => "Связь со службой потеряна",
            _ => "Ошибка проверки"
        };
        var label = stage switch
        {
            "DNS сервера" => "DNS сервера",
            "DNS контрольного адреса" => "DNS теста",
            "Подключение к серверу" => "Соединение",
            "Профиль" => "Профиль",
            "Служба проверки" => "Служба проверки",
            "Защита сокета" => "Защита сокета",
            "Привязка сокета" => "Привязка сокета",
            "Транспорт AWG" => "Транспорт AWG",
            "AmneziaWG" => "AmneziaWG",
            "Handshake AWG" => "Handshake AWG",
            "HTTPS" or "HTTP" or "TLS" or "TUN" or "Xray" => stage,
            _ => ""
        };
        return label.Length == 0 || reason.Contains(label, StringComparison.OrdinalIgnoreCase) ? reason : $"{label} · {reason}";
    }

    public static string Classify(Exception error)
    {
        // Match known types only; native/Java messages can contain credentials and server addresses.
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is ProbeFailureException known) return known.ErrorType;
            if (current is SocketException { SocketErrorCode: SocketError.NetworkDown }) return "Offline";
            if (current is AuthenticationException || current.GetType().Name.Contains("SSL", StringComparison.Ordinal)) return "Tls";
            if (current is TimeoutException or OperationCanceledException or SocketException { SocketErrorCode: SocketError.TimedOut }
                || current.GetType().Name == "SocketTimeoutException") return "Timeout";
            if (current is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }
                || current.GetType().Name == "UnknownHostException") return "Dns";
            if (current is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }) return "Dns";
            if (current is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }) return "Tls";
        }
        return error switch
        {
            HttpRequestException { StatusCode: not null } => "ControlService",
            SocketException or IOException or HttpRequestException => "Connection",
            FormatException or NotSupportedException => "Configuration",
            _ when error.GetType().Name is "ConnectException" or "NoRouteToHostException" or "SocketException" ||
                error.GetType().FullName is "Java.IO.IOException" => "Connection",
            _ => "Internal"
        };
    }

    public static void ValidateResponse(Uri target, int status)
    {
        if (status != (target == Fallback ? 204 : 200))
            throw new ProbeFailureException("HTTPS", "ControlService");
    }

    public static string TunnelMessage(ServerProbeResult result) =>
        (result.Diagnostics?.ProfileConfirmed == true ? "VPN подключён." : $"Туннель запущен. {result.Message}")
        + "\n" + result.Diagnostics?.ToDisplayString();

    // One budget per site. Start the independent fallback after a short head start,
    // rather than waiting for two full sequential timeouts on every dead profile.
    public static async Task<ServerProbeResult> CheckHttpsAsync(Func<Uri, CancellationToken, Task> request,
        CancellationToken cancellationToken, TimeSpan? attemptBudget = null, string platform = "Android",
        IReadOnlyList<Uri>? targets = null)
    {
        targets ??= [Primary, Fallback];
        if (targets.Count is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(targets));
        var total = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        async Task<ServerProbeResult> Attempt(Uri target)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(attemptBudget ?? TimeSpan.FromSeconds(3));
            var watch = Stopwatch.StartNew();
            ServerProbeResult result;
            try
            {
                await request(target, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                result = Success(watch.Elapsed.TotalMilliseconds, "HTTPS", "HTTPS", true, platform: platform);
            }
            catch (Exception error)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result = Failure(timeout.IsCancellationRequested ? new TimeoutException() : error,
                    "HTTPS", "HTTPS", watch.Elapsed.TotalMilliseconds, platform);
                if (stop.IsCancellationRequested)
                    result = result with { Diagnostics = result.Diagnostics! with { ErrorType = "Superseded" } };
            }
            return result with { Diagnostics = result.Diagnostics! with
            {
                Attempts = $"{target.Host}: {result.Diagnostics.ErrorType} ({watch.Elapsed.TotalMilliseconds:F0} мс)"
            } };
        }
        var primary = Attempt(targets[0]);
        if (targets.Count == 1) return await primary;
        using var headStart = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Task.WhenAny(primary, Task.Delay(TimeSpan.FromMilliseconds(600), headStart.Token));
        cancellationToken.ThrowIfCancellationRequested();
        if (primary.IsCompletedSuccessfully && primary.Result.Milliseconds is not null)
        {
            headStart.Cancel();
            return primary.Result;
        }
        headStart.Cancel();
        var fallback = Attempt(targets[1]);
        var remaining = new List<Task<ServerProbeResult>> { primary, fallback };
        ServerProbeResult? winner = null;
        while (remaining.Count > 0)
        {
            var completed = await Task.WhenAny(remaining);
            remaining.Remove(completed);
            var result = await completed;
            if (result.Milliseconds is not null) { winner = result; stop.Cancel(); break; }
        }
        // Both real request implementations honour cancellation and close their sockets.
        var attempts = await Task.WhenAll(primary, fallback);
        cancellationToken.ThrowIfCancellationRequested();
        winner ??= attempts.FirstOrDefault(item => item.Diagnostics!.ErrorType == "Offline")
            ?? attempts.FirstOrDefault(item => item.Diagnostics!.ErrorType is "Tls" or "Dns" or "ControlService")
            ?? attempts.FirstOrDefault(item => item.Diagnostics!.ErrorType == "Timeout")
            ?? attempts.FirstOrDefault(item => item.Diagnostics!.ErrorType == "Connection")
            ?? attempts[0];
        return winner with { Diagnostics = winner.Diagnostics! with
        {
            DurationMilliseconds = total.Elapsed.TotalMilliseconds,
            Attempts = string.Join("\n", attempts.Select(item => item.Diagnostics!.Attempts))
        } };
    }

    public static async Task<ServerProbeResult> CheckHttpClientAsync(HttpClient http, CancellationToken token, string platform = "Android",
        TimeSpan? attemptBudget = null) =>
        await CheckHttpsAsync(async (target, cancellation) =>
        {
            using var response = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellation);
            ValidateResponse(target, (int)response.StatusCode);
        }, token, attemptBudget, platform);

    // The caller must route every request through this profile's scoped proxy.
    // A real HTTP reply then proves data forwarding even when inner HTTPS fails.
    // A failed HTTP check is inconclusive about the native transport handshake.
    public static async Task<ServerProbeResult> CheckProfileHttpClientAsync(HttpClient http, CancellationToken token,
        string platform = "Android", TimeSpan? attemptBudget = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var watch = Stopwatch.StartNew();
        async Task<ServerProbeResult> Transport()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(attemptBudget ?? ActiveHttpsAttemptBudget);
            try
            {
                using var response = await http.GetAsync(TransportControl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode != HttpStatusCode.NoContent) throw new ProbeFailureException("HTTP", "ControlService");
                timeout.Token.ThrowIfCancellationRequested();
                return Success(watch.Elapsed.TotalMilliseconds, "HTTP", "HTTP", false, platform: platform);
            }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                var failure = Failure(timeout.IsCancellationRequested ? new TimeoutException() : error,
                    "HTTP", "HTTP", watch.Elapsed.TotalMilliseconds, platform);
                return stop.IsCancellationRequested
                    ? failure with { Diagnostics = failure.Diagnostics! with { ErrorType = "Superseded" } } : failure;
            }
        }
        var transport = Transport();
        ServerProbeResult result;
        ServerProbeResult forwarding;
        try
        {
            result = await CheckHttpClientAsync(http, token, platform, attemptBudget);
            if (result.Diagnostics?.ProfileConfirmed == true) stop.Cancel();
            forwarding = await transport;
        }
        finally
        {
            stop.Cancel();
            try { await transport; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
        return result with { Diagnostics = result.Diagnostics! with
        {
            DurationMilliseconds = watch.Elapsed.TotalMilliseconds,
            TransportConfirmed = result.Diagnostics!.ProfileConfirmed || forwarding.Milliseconds is not null,
            Attempts = $"HTTP через профиль: {forwarding.Diagnostics!.ErrorType} ({forwarding.Diagnostics.DurationMilliseconds:F0} мс)\n" + result.Diagnostics.Attempts
        } };
    }
}
