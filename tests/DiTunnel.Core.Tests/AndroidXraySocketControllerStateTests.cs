using DiTunnel.Platform.Android;

namespace DiTunnel.Core.Tests;

public sealed class AndroidXraySocketControllerStateTests
{
    [Fact]
    public void ReusedProcessRegistersOnceAndOnlyBindsCurrentSession()
    {
        var state = new AndroidXraySocketControllerState();
        int dialers = 0, listeners = 0, oldBinds = 0, newBinds = 0;
        var old = state.Open(_ => true, _ => { oldBinds++; return true; }, () => dialers++, () => listeners++);
        Assert.True(state.ProtectFd(12));
        Assert.Throws<InvalidOperationException>(() => state.Open(_ => true, _ => true, () => dialers++, () => listeners++));
        state.Close(old, true);
        Assert.False(state.ProtectFd(12));
        var current = state.Open(_ => true, _ => { newBinds++; return true; }, () => dialers++, () => listeners++);
        state.Close(old, false);
        Assert.True(state.ProtectFd(12));
        Assert.Equal(1, oldBinds);
        Assert.Equal(1, newBinds);
        Assert.Equal(1, dialers);
        Assert.Equal(1, listeners);
        state.Close(current, true);
        Assert.False(state.ProtectFd(12));
    }

    [Fact]
    public void FailedCleanupDoesNotAllowAnotherNativeSession()
    {
        var state = new AndroidXraySocketControllerState();
        var tracker = state.Open(_ => true, _ => true, () => { }, () => { });
        state.Close(tracker, false);
        Assert.False(state.ProtectFd(12));
        Assert.Throws<InvalidOperationException>(() => state.Open(_ => true, _ => true, () => { }, () => { }));
    }

    [Fact]
    public void FailedPartialRegistrationIsNeverRepeated()
    {
        var state = new AndroidXraySocketControllerState();
        int count = 0;
        Assert.Throws<IOException>(() => state.Open(_ => true, _ => true, () => count++, () => throw new IOException()));
        Assert.False(state.ProtectFd(12));
        Assert.Throws<InvalidOperationException>(() => state.Open(_ => true, _ => true, () => count++, () => { }));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ClosingWaitsForInFlightCallbackAndProtectFailureDoesNotBind()
    {
        var state = new AndroidXraySocketControllerState();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int binds = 0;
        var tracker = state.Open(_ => { entered.Set(); return release.Wait(TimeSpan.FromSeconds(5)) && false; },
            _ => { binds++; return true; }, () => { }, () => { });
        var callback = Task.Run(() => state.ProtectFd(12));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var close = Task.Run(() => state.Close(tracker, true));
            await Task.Delay(20);
            Assert.False(close.IsCompleted);
            release.Set();
            Assert.False(await callback);
            await close;
            Assert.Equal(0, binds);
            Assert.False(state.ProtectFd(12));
        }
        finally { release.Set(); }
    }
}
