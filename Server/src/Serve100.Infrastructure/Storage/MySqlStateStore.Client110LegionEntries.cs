using System.Collections.Immutable;
using System.Data;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : IClient110LegionEntryStore
{
    private static string LegionEntryKey(string account, ushort character)
        => $"client110-legion-entry:v1:{account}:{character}";

    private static async Task<Client110LegionEntries> LoadLegionEntriesAsync(
        MySqlConnection db, MySqlTransaction? tx, string key, long week, CancellationToken token)
        => Client110LegionEntries.ForWeek(await ReadReturnValueAsync<Client110LegionEntries>(db, tx, key, token), week);

    public async Task<Client110LegionEntries> ReadLegionEntriesAsync(
        string account, ushort characterId, long weekKey, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            return await LoadLegionEntriesAsync(db, null, LegionEntryKey(account, characterId), weekKey, token);
        }
        catch (MySqlException error)
        {
            throw new LocalEntryPersistenceException("LegionEntryRead", error);
        }
    }

    // The solo or party cost writer already holds all participant account and character locks.
    private static async Task EnterLegionWeekAsync(MySqlWriteTransaction write, string account, ushort character,
        Client110AdvancedAdmission admission, CancellationToken token)
    {
        string key = LegionEntryKey(account, character);
        var previous = await LoadLegionEntriesAsync(write.Connection, write.Transaction, key,
            Client110LegionEntries.CurrentWeek(admission.At), token);
        await SaveReturnValueAsync(write, key, previous.Enter(admission.Legion!), token);
    }

    // Pre-Bakal has no ticket or fatigue debit. Reserve the whole roster at the actual start.
    public async Task<ImmutableDictionary<ushort, Client110LegionEntries>> EnterPreBakalAsync(
        ImmutableArray<LocalAccountSnapshot> members, Guid attempt, long weekKey, int limit,
        Func<DateTimeOffset> clock, CancellationToken token)
    {
        string roster = Client110LegionEntries.PreBakalRoster(members, attempt, limit);
        MySqlWriteTransaction? write = null;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            foreach (var name in members.Select(m => m.Account).Order(StringComparer.Ordinal))
                await LockLocalAccountAsync(write, name, token);
            foreach (var id in members.Select(m => m.Selected!.Id).Order())
                await LockAssetCharactersAsync(write, id, null, token);
            var counts = ImmutableDictionary.CreateBuilder<ushort, Client110LegionEntries>();
            foreach (var member in members)
            {
                var actual = await ReadLocalSnapshot(write.Connection, write.Transaction, token, member.Account,
                    validateGlobalAssets: false, mailboxCandidates: member.Characters);
                Fence(actual, member);
                if (actual.Selected?.Revision != member.Selected!.Revision)
                    throw new LocalEntryLeaseException();
                string key = LegionEntryKey(member.Account, member.Selected.Id);
                var previous = await LoadLegionEntriesAsync(write.Connection, write.Transaction, key, weekKey, token);
                var next = previous.EnterPreBakal(attempt, roster, limit);
                if (!ReferenceEquals(next, previous))
                    await SaveReturnValueAsync(write, key, next, token);
                counts.Add(member.Selected.Id, next);
            }
            token.ThrowIfCancellationRequested();
            if (Client110LegionEntries.CurrentWeek(clock()) != weekKey)
                throw new InvalidDataException("Pre-Bakal admission crossed a weekly reset");
            write.Commit();
            write.Dispose();
            write = null;
            return counts.ToImmutable();
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            token.ThrowIfCancellationRequested();
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("PreBakalEntry", error);
            throw;
        }
    }
}
