namespace AdTrim.Services;

/// <summary>
/// Lets one preview player load at a time, across both panes and every window. Loading creates the player's
/// Direct3D video output, and AMD's driver crashes the process when two are created at once. The turn ends
/// when the player shows its first frame, stops, fails or is disposed.
/// </summary>
public sealed class PlayerLoadGate(TimeSpan limit)
{
    // A load that never reaches a frame, as on a stalled network share, must not hold up the others for good.
    public static PlayerLoadGate Shared { get; } = new(TimeSpan.FromSeconds(10));

    private readonly object _lock = new();
    private readonly LinkedList<(object Player, Action Load)> _waiting = new();
    private object? _loading;
    private Timer? _timer;

    /// <summary>Takes the turn if it is free or already this player's and returns true: the caller loads now.
    /// Otherwise <paramref name="load"/> runs on a pool thread when the turn comes, in place of any earlier request.</summary>
    public bool Enter(object player, Action load)
    {
        lock (_lock)
        {
            Forget(player);
            if (_loading is not null && !ReferenceEquals(_loading, player))
            {
                _waiting.AddLast((player, load));
                return false;
            }
            Begin(player);
            return true;
        }
    }

    /// <summary>Ends this player's turn, or withdraws its request if it is still waiting.</summary>
    public void Leave(object player)
    {
        lock (_lock)
        {
            Forget(player);
            if (!ReferenceEquals(_loading, player)) return;
            _timer?.Dispose();
            _timer = null;
            _loading = null;
            if (_waiting.First is not { } next) return;
            _waiting.RemoveFirst();
            Begin(next.Value.Player);
            // Players call in holding their own locks, so another player's load never runs on this thread.
            Task.Run(next.Value.Load);
        }
    }

    private void Begin(object player)
    {
        _loading = player;
        _timer?.Dispose();
        Timer? timer = null;
        timer = new Timer(_ =>
        {
            // A timer that fired as its turn ended must not cut the next turn short.
            lock (_lock)
                if (ReferenceEquals(_timer, timer)) Leave(player);
        });
        _timer = timer;
        timer.Change(limit, Timeout.InfiniteTimeSpan);
    }

    private void Forget(object player)
    {
        for (var node = _waiting.First; node is not null; node = node.Next)
            if (ReferenceEquals(node.Value.Player, player)) { _waiting.Remove(node); return; }
    }
}
