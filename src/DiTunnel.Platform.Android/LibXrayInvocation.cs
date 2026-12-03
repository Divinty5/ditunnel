using System.Text.Json;
using System.Text.Json.Nodes;
using DiTunnel.Core.Connection;

namespace DiTunnel.Platform.Android;

// The Java Invoke signature is stable, but the JSON contract differs between
// libXray 26.7.28 (v1) and 26.11.9 (v3). Negotiate with a read-only request.
internal sealed class LibXrayInvocation(Func<string, string?> invoke)
{
    private readonly Lazy<int> apiVersion = new(() => DetectVersion(invoke));

    internal bool Run(string configuration)
    {
        var version = apiVersion.Value;
        var response = Call(invoke, version, version == 3 ? "runXray" : "runXrayFromJson",
            new JsonObject { [version == 3 ? "xrayJson" : "configJSON"] = configuration });
        if (!response.Success) throw new XrayStartupException(XrayStartupFailure.Classify(response.Error));
        return true;
    }

    internal bool Stop() => Call(invoke, apiVersion.Value, "stopXray", new()).Success;

    private static int DetectVersion(Func<string, string?> invoke)
    {
        var response = Call(invoke, 3, "xrayVersion", new(), allowVersionMismatch: true);
        if (response.Success) return 3;
        if (response.Error != "unsupported apiVersion") throw ContractFailure();
        if (!Call(invoke, 1, "xrayVersion", new()).Success) throw ContractFailure();
        return 1;
    }

    private static (bool Success, string? Error) Call(Func<string, string?> invoke, int version,
        string method, JsonObject payload, bool allowVersionMismatch = false)
    {
        var request = new JsonObject { ["apiVersion"] = version, ["method"] = method, ["payload"] = payload };
        try
        {
            var raw = invoke(request.ToJsonString());
            if (string.IsNullOrWhiteSpace(raw)) throw ContractFailure();
            using var response = JsonDocument.Parse(raw);
            var root = response.RootElement;
            if (!root.TryGetProperty("success", out var success) || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw ContractFailure();
            var error = root.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!success.GetBoolean() && (error == "unknown method" || error == "unsupported apiVersion" && !allowVersionMismatch))
                throw ContractFailure();
            // Native errors may contain profile secrets. Never include them in an exception or report.
            return (success.GetBoolean(), error);
        }
        catch (JsonException) { throw ContractFailure(); }
        catch (InvalidOperationException error) when (error is not ProbeFailureException) { throw ContractFailure(); }
    }

    private static ProbeFailureException ContractFailure() => new("Xray", "RuntimeApi");
}
