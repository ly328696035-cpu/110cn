namespace Serve100.Game;

// The transaction owns the prepared write until either publication or cancellation.
// Deadlines are effective Unix seconds after applying the configured item policy.
internal static class LocalItemCommit
{
    internal static IPreparedCommandEffect Prepare(IPreparedLocalAssetsWrite write, CommandEffect success,
        CommandEffect rollback, long? deadline, Func<DateTimeOffset>? clock)
        => PrepareSeconds(write, success, rollback, deadline, clock is null ? null : () => clock().ToUnixTimeSeconds());

    internal static IPreparedCommandEffect PrepareSeconds(IPreparedLocalAssetsWrite write, CommandEffect success,
        CommandEffect rollback, long? deadline, Func<long>? clock)
    {
        var prepared = new LocalDungeonPreparedEffect(write, success, rollback);
        return deadline is { } end ? new TimedWrite(prepared, rollback, end, clock) : prepared;
    }

    private sealed class TimedWrite(IPreparedCommandEffect prepared, CommandEffect rollback, long deadline,
        Func<long>? clock) : IPreparedCommandEffect
    {
        public CommandEffect Success => prepared.Success;
        public CommandEffect? Commit()
        {
            if ((clock?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()) < deadline)
                return prepared.Commit();
            Dispose();
            return rollback;
        }

        public void Dispose() => prepared.Dispose();
    }
}
