using System.Text.Json.Nodes;
using DiTunnel.Core.Connection;
using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class LibXrayInvocationTests
{
    private const string Success = "{\"success\":true,\"data\":{},\"error\":\"\"}";
    private const string Unsupported = "{\"success\":false,\"data\":null,\"error\":\"unsupported apiVersion\"}";

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void NegotiatesOnceAndUsesTheMatchingStartAndStopContract(int supported)
    {
        var calls = new List<JsonObject>();
        var client = new LibXrayInvocation(request =>
        {
            var root = JsonNode.Parse(request)!.AsObject();
            calls.Add(root);
            return root["apiVersion"]!.GetValue<int>() == supported ? Success : Unsupported;
        });
        const string configuration = "{\"test\":\"synthetic \\\"value\\\"\"}";
        Assert.True(client.Run(configuration));
        Assert.True(client.Stop());
        Assert.True(client.Run(configuration));
        Assert.True(client.Stop());
        var startCalls = calls.Where(call => call["method"]!.GetValue<string>().StartsWith("run")).ToArray();
        Assert.Equal(2, startCalls.Length);
        foreach (var call in startCalls)
        {
            Assert.Equal(supported, call["apiVersion"]!.GetValue<int>());
            Assert.Equal(supported == 3 ? "runXray" : "runXrayFromJson", call["method"]!.GetValue<string>());
            var payload = call["payload"]!.AsObject();
            Assert.Single(payload);
            Assert.Equal(configuration, payload[supported == 3 ? "xrayJson" : "configJSON"]!.GetValue<string>());
        }
        Assert.Equal(supported == 3 ? 1 : 2, calls.Count(call => call["method"]!.GetValue<string>() == "xrayVersion"));
        Assert.All(calls.Where(call => call["method"]!.GetValue<string>() == "stopXray"),
            call => Assert.Equal(supported, call["apiVersion"]!.GetValue<int>()));
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("Android")]
    [InlineData("Linux")]
    public async Task UnsupportedApiIsLocalAndDoesNotTriggerTenNetworkRetries(string platform)
    {
        var client = new LibXrayInvocation(_ => Unsupported);
        var starts = 0;
        var error = await Assert.ThrowsAsync<ProbeFailureException>(() => AndroidConnectionAttempts.RunAsync((_, _) =>
        {
            starts++;
            client.Run("{}");
            return Task.CompletedTask;
        }, (_, _, _) => Task.CompletedTask, default));
        Assert.Equal(1, starts);
        var result = ProbePolicy.Failure(error, "Xray", "Запуск VPN", 5, platform);
        Assert.True(result.IsDeferred);
        Assert.Equal("Xray · Несовместимый API ядра", result.Message);
        Assert.Contains("Тип ошибки: RuntimeApi", result.Diagnostics!.ToDisplayString());
        Assert.Contains("Работа профиля подтверждена: нет", result.Diagnostics.ToDisplayString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not JSON synthetic-secret")]
    [InlineData("[]")]
    [InlineData("{\"success\":\"yes\"}")]
    public void MalformedRepliesDoNotLeakNativeData(string? response)
    {
        var error = Assert.Throws<ProbeFailureException>(() => new LibXrayInvocation(_ => response).Run("{}"));
        Assert.Equal("RuntimeApi", error.ErrorType);
        Assert.DoesNotContain("synthetic-secret", error.ToString());
    }

    [Fact]
    public void RejectedConfigurationDoesNotRetryStartupWithAnotherApi()
    {
        var calls = 0;
        var client = new LibXrayInvocation(_ => ++calls == 1 ? Success
            : "{\"success\":false,\"error\":\"configuration synthetic-secret\"}");
        var error = Assert.Throws<XrayStartupException>(() => client.Run("{}"));
        Assert.Equal(XrayStartupReason.Unknown, error.Reason);
        Assert.DoesNotContain("synthetic-secret", error.ToString());
        Assert.Equal(2, calls);
    }
}
