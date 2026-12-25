using System.Net;
using System.Security.Cryptography;
using DiTunnel.Android;
using DiTunnel.App.ViewModels;

namespace DiTunnel.App.Tests;

public sealed partial class UpdateAndDefaultsTests
{
    private const string ApkName = "Di-Tunnel-0.7.7-arm64.apk";
    private const string Url = "https://example.invalid/" + ApkName;
    private static readonly AppRelease Apk = new(new Version(0, 7, 7), Url, Url, Url + ".sha256");
    private static readonly byte[] Package = "synthetic package"u8.ToArray();

    [Fact]
    public async Task CancellingBodyReadCleansOnlyThePartialApkAndAllowsRetry()
    {
        var directory = Directory.CreateTempSubdirectory("dt-update-");
        var handler = new ApkHandler("stall");
        using var client = new HttpClient(handler);
        using var cancel = new CancellationTokenSource();
        try
        {
            var pending = AndroidApkDownload.DownloadAsync(client, directory.FullName, Apk, null, cancel.Token);
            await handler.Stalled.Reading.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Empty(directory.GetFiles());
            var path = await AndroidApkDownload.DownloadAsync(client, directory.FullName, Apk, null, default);
            Assert.Equal(Package, await File.ReadAllBytesAsync(path));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("stall")]
    [InlineData("hash")]
    [InlineData("size")]
    [InlineData("truncated")]
    public async Task FailedApkDownloadReleasesUpdateGateAndRetryVerifiesNewFile(string failure)
    {
        var directory = Directory.CreateTempSubdirectory("dt-update-");
        var handler = new ApkHandler(failure);
        using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 4096 };
        var installer = new TestApkInstaller(client, directory.FullName);
        var settings = new UserSettings { InstallUpdatesAutomatically = true };
        var vm = new MainViewModel(null, new EmptyStore(), selectionSettings: settings);
        Task<string> Update() => UpdateFlow.CheckCoreAsync(vm, true, settings, installer,
            () => Task.FromResult(new ReleaseCheckResult("Update", Apk)), (_, _) => throw new InvalidOperationException());
        try
        {
            await Update().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(installer.Launched);
            Assert.Empty(directory.GetFiles());
            Assert.False(vm.IsBusy);
            if (failure == "stall") Assert.True(handler.Stalled.Cancelled);
            await Update().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Path.Combine(directory.FullName, ApkName), installer.Launched);
            Assert.Equal(Package, await File.ReadAllBytesAsync(installer.Launched!));
            Assert.Single(directory.GetFiles());
            Assert.Equal(2, handler.Requests);
        }
        finally { await vm.ShutdownAsync(); directory.Delete(true); }
    }

    private sealed class TestApkInstaller(HttpClient client, string directory) : IUpdateInstaller
    {
        public string? Launched;
        public Task<string> DownloadAsync(AppRelease release, IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
            AndroidApkDownload.DownloadAsync(client, directory, release, progress, cancellationToken, TimeSpan.FromSeconds(1));
        public Task LaunchAsync(string path) { Launched = path; return Task.CompletedTask; }
    }

    private sealed class ApkHandler(string failure) : HttpMessageHandler
    {
        public int Requests;
        public readonly StalledBody Stalled = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content;
            if (request.RequestUri!.AbsoluteUri == Apk.ChecksumUrl)
                content = new StringContent(Convert.ToHexString(SHA256.HashData(Package)) + "  " + ApkName);
            else
            {
                Assert.Equal(Url, request.RequestUri.AbsoluteUri);
                var first = ++Requests == 1;
                content = first && failure == "stall" ? new StreamContent(Stalled)
                    : new ByteArrayContent(first && failure == "hash" ? "wrong"u8.ToArray() : Package);
                if (first && failure == "size") content.Headers.ContentLength = 513L * 1024 * 1024;
                if (first && failure == "truncated") content.Headers.ContentLength = Package.Length + 1;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class StalledBody() : MemoryStream([1])
    {
        public bool Cancelled;
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { Cancelled = cancellationToken.IsCancellationRequested; }
            return 0;
        }
    }
}
