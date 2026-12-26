using System.Net;
using DiTunnel.App.ViewModels;
using DiTunnel.Core.Connection;
using DiTunnel.Core.Profiles;

namespace DiTunnel.App.Tests;

public sealed class ResourceLifecycleTests
{
    [Fact]
    public async Task ShutdownUnsubscribesAndDisposesEvenIfDisconnectThrows()
    {
        var engine = new FailingEngine();
        var vm = new MainViewModel(engine, new Store());
        Assert.Equal(1, engine.Subscribers);
        var shutdown = vm.ShutdownAsync();
        Assert.Same(shutdown, vm.ShutdownAsync());
        await Assert.ThrowsAsync<IOException>(() => shutdown);
        Assert.Equal(0, engine.Subscribers);
        Assert.Equal(1, engine.Disposed);
        Assert.Equal(1, engine.Disconnects);
    }

    [Fact]
    public async Task ImportReplyAfterShutdownCannotSaveLibrary()
    {
        var store = new Store();
        var handler = new DelayedResponse();
        var vm = new MainViewModel(null, store, subscriptionClient: () => new HttpClient(handler));
        vm.ImportText = "https://example.invalid/synthetic";
        var pending = vm.ImportCommand.ExecuteAsync(null);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await vm.ShutdownAsync();
        Assert.True(handler.ImportToken.IsCancellationRequested);
        handler.Reply.SetResult(new(HttpStatusCode.OK) { Content = new StringContent("hy2://test@192.0.2.1:443#One") });
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(vm.Groups);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task GroupReplacementAndDeletionMaintainUnavailableCount()
    {
        var items = Enumerable.Range(0, 100).Select(i => new ImportedProfile("Server " + i, "VLESS", "a" + i, "a", "A"))
            .Append(new ImportedProfile("Other", "VLESS", "b", "b", "B")).ToArray();
        var vm = new MainViewModel(null, new Store(items));
        try
        {
            vm.SelectedGroup = vm.Groups.Single(g => g.Id == "a");
            vm.Profiles[0].ProbeTimedOut = true;
            vm.Profiles[1].ProbeTimedOut = true;
            vm.Profiles[1].IsProbePending = true;
            Assert.Equal(1, vm.UnavailableProfileCount);
            vm.Profiles[1].IsProbePending = false;
            Assert.Equal(2, vm.UnavailableProfileCount);
            var old = vm.Profiles[0];
            vm.SelectedGroup = vm.Groups.Single(g => g.Id == "b");
            Assert.Equal(0, vm.UnavailableProfileCount);
            old.ProbeTimedOut = false;
            old.ProbeTimedOut = true;
            Assert.Equal(0, vm.UnavailableProfileCount);
        }
        finally { await vm.ShutdownAsync(); }
    }

    private sealed class FailingEngine : IProfileVpnEngine
    {
        public VpnStatus Status => VpnStatus.Disconnected;
        public bool RequiresAdministrator => false;
        public int Subscribers, Disconnects, Disposed;
        public event EventHandler<VpnStatus>? StatusChanged { add => Subscribers++; remove => Subscribers--; }
        public Task ConnectAsync(ImportedProfile profile, CancellationToken token = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken token = default) { Disconnects++; throw new IOException(); }
        public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
    }

    private sealed class Store(params ImportedProfile[] items) : IProfileStore
    {
        public int Saves;
        public IReadOnlyList<ImportedProfile> Load() => items;
        public void Save(IEnumerable<ImportedProfile> profiles) => Saves++;
    }

    private sealed class DelayedResponse : HttpMessageHandler
    {
        public CancellationToken ImportToken;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ImportToken = token;
            Started.TrySetResult();
            return Reply.Task;
        }
    }
}
