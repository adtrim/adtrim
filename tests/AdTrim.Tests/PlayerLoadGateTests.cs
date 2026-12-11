using AdTrim.Services;
using Xunit;

namespace AdTrim.Tests;

// Two preview players loading at once crashed AMD's driver, so these hold the line: one load at a time, in
// order, and no player that stops, closes or stalls can keep the others from loading.
public sealed class PlayerLoadGateTests
{
    private readonly PlayerLoadGate _gate = new(TimeSpan.FromMinutes(1));
    private readonly object _after = new(), _before = new(), _otherWindow = new();

    private static async Task<bool> Ran(Task load, int milliseconds = 5000)
        => await Task.WhenAny(load, Task.Delay(milliseconds)) == load;

    [Fact]
    public async Task PlayersLoadOneAtATimeInTheOrderTheyAsked()
    {
        TaskCompletionSource before = new(), other = new();
        Assert.True(_gate.Enter(_after, () => Assert.Fail("The first player loads at once")));
        Assert.False(_gate.Enter(_before, before.SetResult));
        Assert.False(_gate.Enter(_otherWindow, other.SetResult));
        Assert.False(await Ran(before.Task, 100));

        _gate.Leave(_after);
        Assert.True(await Ran(before.Task));
        Assert.False(await Ran(other.Task, 100));
        _gate.Leave(_before);
        Assert.True(await Ran(other.Task));
        _gate.Leave(_otherWindow);
        Assert.True(_gate.Enter(_after, () => { }));
    }

    [Fact]
    public async Task OpeningAgainKeepsTheTurnAndReplacesAWaitingLoad()
    {
        Assert.True(_gate.Enter(_after, () => { }));
        Assert.True(_gate.Enter(_after, () => { }));
        int stale = 0;
        var latest = new TaskCompletionSource();
        Assert.False(_gate.Enter(_before, () => stale++));
        Assert.False(_gate.Enter(_before, latest.SetResult));
        _gate.Leave(_after);
        Assert.True(await Ran(latest.Task));
        _gate.Leave(_before);
        Assert.Equal(0, stale);
    }

    [Fact]
    public async Task AStoppedPlayerGivesUpItsPlaceWithoutEndingAnothersTurn()
    {
        int stopped = 0;
        var other = new TaskCompletionSource();
        Assert.True(_gate.Enter(_after, () => { }));
        Assert.False(_gate.Enter(_before, () => stopped++));
        Assert.False(_gate.Enter(_otherWindow, other.SetResult));
        _gate.Leave(_before);
        Assert.False(await Ran(other.Task, 100));
        _gate.Leave(_after);
        Assert.True(await Ran(other.Task));
        Assert.Equal(0, stopped);
    }

    [Fact]
    public async Task ALoadThatNeverFinishesOnlyDelaysTheNext()
    {
        var gate = new PlayerLoadGate(TimeSpan.FromMilliseconds(50));
        var before = new TaskCompletionSource();
        Assert.True(gate.Enter(_after, () => { }));
        gate.Enter(_before, before.SetResult);
        Assert.True(await Ran(before.Task));
    }
}
