using System.Collections.Immutable;
using System.Data;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : IClient110PendingMailStore
{
    private const string PendingMailPrefix = "client110-pending-mail:v1:";
    private static string PendingMailKey(string account, ushort id) => $"{PendingMailPrefix}{id}:{account}";

    public async Task<ImmutableArray<Client110PendingMail>> ReadPendingMailAsync(string account, ushort characterId, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            return await ReadPendingMailAsync(db, null, account, characterId, token);
        }
        catch (MySqlException error) { throw new LocalEntryPersistenceException("ReadPendingMail", error); }
    }

    private static async Task<ImmutableArray<Client110PendingMail>> ReadPendingMailAsync(MySqlConnection db, MySqlTransaction? tx,
        string account, ushort id, CancellationToken token)
    {
        var rows = await ReadReturnValueAsync<Client110PendingMail[]>(db, tx, PendingMailKey(account, id), token) ?? [];
        if (rows.Any(row => row.Account != account || row.CharacterId != id) ||
            rows.DistinctBy(row => row.DeliveryKey).Count() != rows.Length)
            throw new InvalidDataException("Pending mail contains an inconsistent recipient or duplicate reward");
        return [.. rows];
    }

    // All writers, including character deletion, hold the account first. No other
    // recipient's published gameplay snapshot is edited by the issuing transaction.
    private static async Task LockPendingMailRecipientsAsync(MySqlWriteTransaction write, ImmutableArray<Client110PendingMail> rows,
        CancellationToken token)
    {
        foreach (string name in rows.Select(row => row.Account).Distinct().Order(StringComparer.Ordinal))
            await LockLocalAccountAsync(write, name, token);
        foreach (var owner in rows.Select(row => (row.Account, row.CharacterId)).Distinct().OrderBy(owner => owner.CharacterId))
        {
            using var query = LocalCommand(write, "SELECT id FROM local_entry_characters WHERE id=@id AND account=@account FOR UPDATE");
            query.Parameters.AddWithValue("@id", owner.CharacterId);
            query.Parameters.AddWithValue("@account", owner.Account);
            if (await query.ExecuteScalarAsync(token) is null) throw new LocalEntryLeaseException();
        }
    }

    public async Task AppendPendingMailAsync(IEnumerable<Client110PendingMail> rows, CancellationToken token)
    {
        var batch = rows.Select(row => row.Freeze()).ToImmutableArray();
        if (batch.IsEmpty) return;
        if (batch.Any(row => row.DeliveryKey.StartsWith("bakal-raid:", StringComparison.Ordinal)))
            throw new InvalidDataException("Bakal auction rewards must be issued with the buyer debit");
        using var write = await _lease.BeginWriteAsync(token, IsolationLevel.ReadCommitted);
        await LockPendingMailRecipientsAsync(write, batch, token);
        await QueuePendingMailAsync(write, batch, standalone: true, token);
        write.Commit();
    }

    private static async Task QueuePendingMailAsync(MySqlWriteTransaction write, ImmutableArray<Client110PendingMail> rows,
        bool standalone, CancellationToken token)
    {
        foreach (var owner in rows.GroupBy(row => (row.Account, row.CharacterId)))
        {
            var (account, id) = owner.Key;
            var pending = await ReadPendingMailAsync(write.Connection, write.Transaction, account, id, token);
            var next = pending.ToBuilder();
            foreach (var row in owner)
            {
                // Standalone grants have no payment receipt. Retain their issue
                // fingerprint past delivery so a lost COMMIT reply cannot requeue them.
                if (standalone)
                {
                    string key = $"{PendingMailPrefix}issued:{id}:{account}:{row.DeliveryKey}";
                    var issued = await ReadReturnValueAsync<string>(write.Connection, write.Transaction, key, token);
                    string fingerprint = row.Fingerprint();
                    if (issued is not null)
                    {
                        if (issued != fingerprint) throw new InvalidDataException("Reward key already issued with another payload");
                        continue;
                    }
                    await SaveReturnValueAsync(write, key, fingerprint, token);
                }
                if (next.Any(entry => entry.DeliveryKey == row.DeliveryKey))
                    throw new InvalidDataException("Duplicate pending delivery key");
                next.Add(row);
            }
            if (next.Count != pending.Length)
                await SaveReturnValueAsync(write, PendingMailKey(account, id), next.ToImmutable(), token);
        }
    }

    public async ValueTask<IPreparedLocalAssetsWrite> PreparePendingMailAsync(LocalAccountSnapshot account,
        LocalAssetsSnapshot before, LocalCharacter character, LocalAssetsSnapshot next, LocalCommerceCommand command,
        LocalChannelTownScene? townScene, CancellationToken token)
    {
        var owner = account.Selected ?? throw new LocalEntryLeaseException();
        ImmutableArray<Client110PendingMail> rows;
        if (command is LocalGoldDebitCommand debit)
        {
            string key = $"gold-debit:{debit.DeliveryKey}";
            if (before.Receipts.ContainsKey(key) || !next.Receipts.TryGetValue(key, out var receipt)
                || receipt.Result != Client110AuctionMail.Manifest(debit, account) || next.Gold != before.Gold - debit.Amount
                || !LocalItemRules.SameProfile(character.Gameplay, owner.Gameplay))
                throw new InvalidDataException("Auction mail is missing the matching gold debit");
            rows = debit.AuctionMail.Select(row => row.Freeze()).ToImmutableArray();
        }
        else if (command is LocalSystemMailCommand { PendingMail: { } row } delivery &&
            row.Account == account.Account && row.CharacterId == owner.Id && row.DeliveryKey == delivery.DeliveryKey &&
            row.PreferDirectBag == delivery.PreferDirectBag && row.Draft == delivery.Draft &&
            (row.PreferDirectBag ? next.Receipts.ContainsKey($"direct-reward:{row.DeliveryKey}") :
                character.Gameplay.Mailbox.DeliveryReceipts.ContainsKey(row.DeliveryKey)))
            rows = [row];
        else throw new InvalidDataException("Pending reward requires its exact owner and delivery receipt");

        var write = await _lease.BeginWriteAsync(token, IsolationLevel.ReadCommitted);
        bool coreStarted = false;
        IPreparedLocalAssetsWrite? prepared = null;
        try
        {
            await LockPendingMailRecipientsAsync(write, rows, token);
            coreStarted = true;
            prepared = await PrepareGameplayChangeCore(account, before, character, next, null, token,
                sharedWrite: write, townScene: townScene);
            if (command is LocalGoldDebitCommand)
                await QueuePendingMailAsync(write, rows, standalone: false, token);
            else
            {
                var pending = await ReadPendingMailAsync(write.Connection, write.Transaction, account.Account, owner.Id, token);
                var entry = pending.SingleOrDefault(entry => entry.DeliveryKey == rows[0].DeliveryKey);
                if (entry is null || entry.Fingerprint() != rows[0].Fingerprint())
                    throw new InvalidDataException("Pending reward was consumed or its contents changed");
                await SaveReturnValueAsync(write, PendingMailKey(account.Account, owner.Id), pending.Remove(entry), token);
            }
            return prepared;
        }
        catch (Exception error)
        {
            if (prepared is not null) prepared.Dispose();
            else if (!coreStarted) DisposeFailedLocalWrite(write, error);
            if (error is MySqlException) throw new LocalEntryPersistenceException("PreparePendingMail", error);
            throw;
        }
    }
}
