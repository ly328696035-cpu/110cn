using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : ILocalEliteSquadStore
{
    public ValueTask<IPreparedLocalEntryWrite> PrepareEliteSquadAsync(LocalAccountSnapshot account, LocalEliteGroup group,
        CancellationToken token)
        => PrepareLocalWriteAsync(async write =>
        {
            var actual = await ReadLocalSnapshot(write.Connection, write.Transaction, token, account.Account, false);
            Fence(actual, account);
            if (!LocalEliteSquadRules.CanSave(actual) || actual.Selected!.Revision != account.Selected!.Revision)
                throw new LocalEntryLeaseException();

            // Resolve the IDs again under the parent row lock. A stale roster must
            // not introduce another account's character or resurrect a deleted slot.
            var groups = (actual.Adventure.EliteSquads ?? ImmutableDictionary<int, LocalEliteGroup>.Empty)
                .SetItem(group.Group, group);
            LocalEliteSquadRules.Validate(groups);
            foreach (var member in group.Members)
            {
                if (member is not null && (!actual.Characters.Any(c => c.Id == member.Character)
                    || !account.Characters.Any(c => c.Id == member.Character)))
                    throw new LocalEntryLeaseException();
            }
            var next = actual.Adventure with { EliteSquads = groups };
            if (!actual.Adventure.Same(next))
            {
                try { await SaveAdventureAsync(write, account.Account, next, token); }
                catch (InvalidDataException error) { throw new LocalEntryPersistenceException("EliteSquad", error); }
            }
            return account with { Adventure = next };
        }, token, account.Account);
}
