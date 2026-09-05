using VoicePipe.Audio;
using Xunit;

namespace VoicePipe.Tests;

public sealed class CallbackOwnershipTests
{
    [Fact]
    public async Task Handover_WaitsForAdmittedCallback_ThenRejectsOldOwner()
    {
        var ownership = new CallbackOwnership<object>();
        var oldOwner = new object();
        var newOwner = new object();
        ownership.Handover(oldOwner, () => { });
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var callback = Task.Run(() => ownership.TryRun(oldOwner, () =>
        {
            entered.Set();
            release.Wait();
        }));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        var handover = Task.Run(() => ownership.Handover(newOwner, () => { }));
        await Task.Delay(30);
        Assert.False(handover.IsCompleted);
        release.Set();
        Assert.True(await callback);
        await handover;

        Assert.False(ownership.TryRun(oldOwner, () => throw new Xunit.Sdk.XunitException("stale callback ran")));
        Assert.True(ownership.TryRun(newOwner, () => { }));
    }

    [Fact]
    public void Revoke_RejectsCallbackBeforeSharedReset()
    {
        var ownership = new CallbackOwnership<object>();
        var owner = new object();
        bool resetAfterRevocation = false;
        ownership.Handover(owner, () => { });
        ownership.Handover(null, () => resetAfterRevocation = true);

        Assert.True(resetAfterRevocation);
        Assert.False(ownership.TryRun(owner, () => { }));
    }
}
