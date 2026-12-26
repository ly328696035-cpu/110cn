using System.Data;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : IClient110DungeonAndLifeStore, IClient110FarmStore
{
    private const string Client110DungeonAndLifePrefix = "client110-dnl:v1:account:";
    private static string DungeonAndLifeAccountKey(string account) => Client110DungeonAndLifePrefix + account;

    async Task<Client110DungeonAndLifeState> IClient110DungeonAndLifeStore.ReadAsync(string account, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken: token);
            var state = await ReadReturnValueAsync<Client110DungeonAndLifeState>(db, tx, DungeonAndLifeAccountKey(account), token);
            await tx.CommitAsync(token);
            return state ?? Client110DungeonAndLifeState.Empty;
        }
        catch (MySqlException error)
        {
            throw new LocalEntryPersistenceException("Client110DungeonAndLifeRead", error);
        }
    }

    public async ValueTask<(IPreparedLocalAssetsWrite Write, Client110FarmResult Result)?> PrepareFarmAsync(
        LocalAccountSnapshot account, LocalAssetsSnapshot assets, Client110FarmCommand command,
        Client110FarmCatalogSnapshot catalog, long now, CancellationToken token)
    {
        if (account.Selected is not { } character || !LocalEntryRules.Owns(account, account.OwnerGuid))
            return null;
        MySqlWriteTransaction? write = null;
        IPreparedLocalAssetsWrite? prepared = null;
        try
        {
            write = await BeginLocalAccountWriteAsync(token, account.Account);
            await LockAssetCharactersAsync(write, character.Id, null, token);
            string key = DungeonAndLifeAccountKey(account.Account);
            var previous = await ReadReturnValueAsync<Client110DungeonAndLifeState>(
                write.Connection, write.Transaction, key, token) ?? Client110DungeonAndLifeState.Empty;
            var plan = Client110FarmRules.Plan(account, assets, previous, command, catalog, now);
            if (plan is null)
            {
                write.Dispose();
                return null;
            }

            // The shared asset writer rechecks owner and inventory under these same locks.
            // It owns the transaction from this point, including on prepare failure.
            // Cancelling a crop is a validated asset no-op and keeps the bag revision.
            var shared = write;
            write = null;
            prepared = await PrepareGameplayChangeCore(account, assets, character, plan.Assets,
                null, token, sharedWrite: shared, deathScope: DeathReadScope.Full);
            if (!ReferenceEquals(previous, plan.Next))
                await SaveReturnValueAsync(shared, key, plan.Next, token);
            token.ThrowIfCancellationRequested();
            return (prepared, plan);
        }
        catch (Exception error)
        {
            if (prepared is not null) prepared.Dispose();
            else if (write is not null) DisposeFailedLocalWrite(write, error);
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("Client110FarmPrepare", error);
            throw;
        }
    }

    async Task<bool> IClient110DungeonAndLifeStore.TryMutateAsync(
        LocalAccountSnapshot account,
        Func<Client110DungeonAndLifeState, Client110DungeonAndLifeState?> mutate,
        CancellationToken token)
    {
        if (account.Selected is not { } selected || !LocalEntryRules.Owns(account, account.OwnerGuid))
            return false;
        MySqlWriteTransaction? write = null;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            using var owner = LocalCommand(write, """
                SELECT 1 FROM local_entry_accounts WHERE account=@account AND owner=@owner
                AND epoch=@epoch AND phase=@phase AND selected_id=@character FOR UPDATE
                """);
            AddLocalExpected(owner, account);
            owner.Parameters.AddWithValue("@character", selected.Id);
            bool accepted = await owner.ExecuteScalarAsync(token) is not null;
            if (accepted)
            {
                string key = DungeonAndLifeAccountKey(account.Account);
                var previous = await ReadReturnValueAsync<Client110DungeonAndLifeState>(
                    write.Connection, write.Transaction, key, token) ?? Client110DungeonAndLifeState.Empty;
                var next = mutate(previous);
                accepted = next is not null;
                if (next is not null && !ReferenceEquals(next, previous))
                    await SaveReturnValueAsync(write, key, next, token);
            }
            write.Commit();
            write.Dispose();
            write = null;
            return accepted;
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("Client110DungeonAndLifeWrite", error);
            throw;
        }
    }
}
