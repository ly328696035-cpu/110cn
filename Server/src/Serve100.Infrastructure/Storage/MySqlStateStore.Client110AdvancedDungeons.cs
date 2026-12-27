using System.Collections.Immutable;
using System.Data;
using MySqlConnector;
using Serve100.Game;

namespace Serve100.Infrastructure.Storage;

internal sealed partial class MySqlStateStore : IClient110AdvancedDungeonStore
{
    private const string Client110AdvWeeklyPrefix = "client110-adv-weekly:v1:account:";
    private const string Client110NoblessePrefix = "client110-noblesse:v1:account:";
    private const string Client110ElvenmerePrefix = "client110-elvenmere:v1:account:";

    private static string AdvWeeklyKey(string account) => Client110AdvWeeklyPrefix + account;
    private static string NoblesseKey(string account) => Client110NoblessePrefix + account;
    private static string ElvenmereKey(string account) => Client110ElvenmerePrefix + account;

    // Character deletion already owns the same account lock as weekly settlement and board saves.
    private static async Task RemoveAdvancedDungeonCharacterAsync(
        MySqlWriteTransaction write, string account, ushort characterId, CancellationToken token)
    {
        var weekly = await ReadReturnValueAsync<Client110AdvancedDungeonWeeklyState>(
            write.Connection, write.Transaction, AdvWeeklyKey(account), token);
        if (weekly is not null && weekly.PendingRewards(characterId).Any())
            throw new LocalCharacterDeleteBlockedException();

        string key = NoblesseKey(account);
        var board = await ReadReturnValueAsync<Client110NoblessePersistedState>(
            write.Connection, write.Transaction, key, token);
        if (board is null) return;
        var next = board.WithoutCharacter(characterId);
        if (!ReferenceEquals(next, board))
            await SaveReturnValueAsync(write, key, next, token);
    }

    // All callers hold the account and character locks in the admission transaction.
    private static Task EnterAdvancedWeekAsync(MySqlWriteTransaction write, string account,
        long week, ushort characterId, uint dungeonId, CancellationToken token)
        => MutateAdvancedWeekAsync(write, account, previous =>
            Client110AdvancedAdmission.Enter(previous, week, characterId, dungeonId), token);

    private static async Task<Client110AdvancedDungeonWeeklyState> MutateAdvancedWeekAsync(
        MySqlWriteTransaction write, string account,
        Func<Client110AdvancedDungeonWeeklyState, Client110AdvancedDungeonWeeklyState> mutate, CancellationToken token)
    {
        string key = AdvWeeklyKey(account);
        var previous = await ReadReturnValueAsync<Client110AdvancedDungeonWeeklyState>(
            write.Connection, write.Transaction, key, token) ?? Client110AdvancedDungeonWeeklyState.Empty;
        var next = mutate(previous);
        if (!ReferenceEquals(next, previous))
            await SaveReturnValueAsync(write, key, next, token);
        return next;
    }

    Task IClient110AdvancedDungeonStore.EnterUnknownForestAsync(Client110ForestAdmission admission, CancellationToken token)
    {
        admission.Validate();
        return MutatePartyWeeksAsync(admission.Members, (member, previous) => Client110AdvancedAdmission.Enter(
            previous, admission.Week, member.Selected!.Id, admission.DungeonId), admission.IsCurrent, token);
    }

    Task<ImmutableArray<Client110AdvancedDungeonWeeklyState>> IClient110AdvancedDungeonStore.CommitPartyClearsAsync(
        ImmutableArray<LocalAccountSnapshot> members,
        Func<LocalAccountSnapshot, Client110AdvancedDungeonWeeklyState, Client110AdvancedDungeonWeeklyState> apply,
        CancellationToken token)
    {
        Client110AdvancedDungeonWeeklyRules.ValidateParty(members);
        return MutatePartyWeeksAsync(members, apply, null, token);
    }

    private async Task<ImmutableArray<Client110AdvancedDungeonWeeklyState>> MutatePartyWeeksAsync(
        ImmutableArray<LocalAccountSnapshot> members,
        Func<LocalAccountSnapshot, Client110AdvancedDungeonWeeklyState, Client110AdvancedDungeonWeeklyState> apply,
        Func<bool>? isCurrent, CancellationToken token)
    {
        MySqlWriteTransaction? write = null;
        bool committing = false;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            foreach (var member in members.OrderBy(a => a.Account, StringComparer.Ordinal))
                await LockLocalAccountAsync(write, member.Account, token);
            foreach (var member in members)
                if (!await IsLocalEntryCurrentAsync(write.Connection, write.Transaction, member, token))
                    throw new LocalEntryLeaseException();

            var states = ImmutableArray.CreateBuilder<Client110AdvancedDungeonWeeklyState>(members.Length);
            foreach (var member in members)
                states.Add(await MutateAdvancedWeekAsync(write, member.Account, previous => apply(member, previous), token));
            token.ThrowIfCancellationRequested();
            if (isCurrent?.Invoke() == false) throw new LocalEntryLeaseException();
            write.Commit(() => committing = true);
            write.Dispose();
            write = null;
            return states.MoveToImmutable();
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            if (!committing && error is MySqlException)
                throw new LocalEntryPersistenceException(isCurrent is null ? "AdvancedPartyClear" : "UnknownForestEntry", error);
            throw;
        }
    }

    async ValueTask<IPreparedLocalAssetsWrite> IClient110AdvancedDungeonStore.PrepareSoloEntryAsync(
        ILocalAssetsStore assetsStore, LocalAccountSnapshot account, LocalAssetsSnapshot before, LocalCharacter character,
        LocalAssetsSnapshot next, Client110AdvancedAdmission admission, LocalChannelTownScene? scene, CancellationToken token)
    {
        if (!ReferenceEquals(this, assetsStore) || account.Selected?.Id != character.Id)
            throw new LocalEntryLeaseException();
        MySqlWriteTransaction? write = null;
        IPreparedLocalAssetsWrite? paid = null;
        bool coreStarted = false;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            await LockLocalAccountAsync(write, account.Account, token);
            await LockAssetCharactersAsync(write, character.Id, null, token);
            var saved = admission.Board is null ? null :
                await ReadReturnValueAsync<Client110NoblessePersistedState>(write.Connection, write.Transaction,
                    NoblesseKey(account.Account), token) ?? Client110NoblessePersistedState.Empty;
            admission.ValidateBoard(account, saved);
            coreStarted = true;
            paid = await PrepareGameplayChangeCore(account, before, character, next, null, token,
                sharedWrite: write, deathScope: DeathReadScope.Full, townScene: scene);
            if (admission.Legion is not null)
                await EnterLegionWeekAsync(write, account.Account, character.Id, admission, token);
            else
                await EnterAdvancedWeekAsync(write, account.Account, admission.Week, character.Id, admission.DungeonId, token);
            if (admission.Board is { } board)
                await SaveReturnValueAsync(write, NoblesseKey(account.Account), board, token);
            token.ThrowIfCancellationRequested();
            return paid;
        }
        catch (Exception error)
        {
            if (paid is not null) paid.Dispose();
            else if (!coreStarted) DisposeFailedLocalWrite(write, error);
            token.ThrowIfCancellationRequested();
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("AdvancedSoloEntry", error);
            throw;
        }
    }

    async Task<Client110AdvancedDungeonWeeklyState> IClient110AdvancedDungeonStore.ReadWeeklyAsync(string account, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken: token);
            var state = await ReadReturnValueAsync<Client110AdvancedDungeonWeeklyState>(db, tx, AdvWeeklyKey(account), token);
            await tx.CommitAsync(token);
            return state ?? Client110AdvancedDungeonWeeklyState.Empty;
        }
        catch (MySqlException error)
        {
            throw new LocalEntryPersistenceException("Client110AdvWeeklyRead", error);
        }
    }

    async Task<Client110AdvancedDungeonWeeklyState> IClient110AdvancedDungeonStore.MutateWeeklyAsync(
        string account,
        Func<Client110AdvancedDungeonWeeklyState, Client110AdvancedDungeonWeeklyState> mutate,
        CancellationToken token)
    {
        MySqlWriteTransaction? write = null;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            await LockLocalAccountAsync(write, account, token);
            var next = await MutateAdvancedWeekAsync(write, account, mutate, token);
            write.Commit();
            write.Dispose();
            write = null;
            return next;
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("Client110AdvWeeklyWrite", error);
            throw;
        }
    }

    async Task<Client110NoblessePersistedState> IClient110AdvancedDungeonStore.ReadNoblesseAsync(string account, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken: token);
            var state = await ReadReturnValueAsync<Client110NoblessePersistedState>(db, tx, NoblesseKey(account), token);
            await tx.CommitAsync(token);
            return state ?? Client110NoblessePersistedState.Empty;
        }
        catch (MySqlException error)
        {
            throw new LocalEntryPersistenceException("Client110NoblesseRead", error);
        }
    }

    async Task<Client110NoblessePersistedState> IClient110AdvancedDungeonStore.MutateNoblesseAsync(
        string account,
        Func<Client110NoblessePersistedState, Client110NoblessePersistedState> mutate,
        CancellationToken token)
    {
        MySqlWriteTransaction? write = null;
        bool committing = false;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            await LockLocalAccountAsync(write, account, token);
            var previous = await ReadReturnValueAsync<Client110NoblessePersistedState>(
                write.Connection, write.Transaction, NoblesseKey(account), token)
                ?? Client110NoblessePersistedState.Empty;
            var next = mutate(previous);
            if (!ReferenceEquals(next, previous))
                await SaveReturnValueAsync(write, NoblesseKey(account), next, token);
            write.Commit(() => committing = true);
            write.Dispose();
            write = null;
            return next;
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            // Only a failure before COMMIT is a confirmed rejection. Preserve a lost reply verbatim.
            if (!committing && error is MySqlException or IOException)
                throw new LocalEntryPersistenceException("Client110NoblesseWrite", error);
            throw;
        }
    }

    async Task<Client110ElvenmerePersistedState> IClient110AdvancedDungeonStore.ReadElvenmereAsync(string account, CancellationToken token)
    {
        try
        {
            await using var db = await _factory.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken: token);
            var state = await ReadReturnValueAsync<Client110ElvenmerePersistedState>(db, tx, ElvenmereKey(account), token);
            await tx.CommitAsync(token);
            return state ?? Client110ElvenmerePersistedState.Empty;
        }
        catch (MySqlException error)
        {
            throw new LocalEntryPersistenceException("Client110ElvenmereRead", error);
        }
    }

    async Task<Client110ElvenmerePersistedState> IClient110AdvancedDungeonStore.MutateElvenmereAsync(
        string account,
        Func<Client110ElvenmerePersistedState, Client110ElvenmerePersistedState> mutate,
        CancellationToken token)
    {
        MySqlWriteTransaction? write = null;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            await LockLocalAccountAsync(write, account, token);
            var previous = await ReadReturnValueAsync<Client110ElvenmerePersistedState>(
                write.Connection, write.Transaction, ElvenmereKey(account), token)
                ?? Client110ElvenmerePersistedState.Empty;
            var next = mutate(previous);
            if (!ReferenceEquals(next, previous))
                await SaveReturnValueAsync(write, ElvenmereKey(account), next, token);
            write.Commit();
            write.Dispose();
            write = null;
            return next;
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("Client110ElvenmereWrite", error);
            throw;
        }
    }

    async Task<LocalAssetsSnapshot?> IClient110AdvancedDungeonStore.ReadAccountCharacterAssetsAsync(
        string account,
        ushort characterId,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(account) || characterId == 0)
            return null;
        try
        {
            await using var db = await _factory.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, isReadOnly: true, cancellationToken: token);
            var snapshot = await ReadLocalSnapshot(db, tx, token, account, validateGlobalAssets: false);
            var target = snapshot.Characters.FirstOrDefault(c => c.Id == characterId);
            if (target is null)
            {
                await tx.CommitAsync(token);
                return null;
            }
            var scoped = snapshot with { Selected = target };
            var assets = await ReadAssets(db, tx, scoped, token);
            await tx.CommitAsync(token);
            return assets;
        }
        catch (MySqlException error)
        {
            throw new LocalEntryPersistenceException("Client110AdvCharacterAssetsRead", error);
        }
    }

    async ValueTask<IPreparedLocalAssetsWrite> IClient110AdvancedDungeonStore.PrepareNoblesseRewardsAsync(
        LocalAccountSnapshot account, LocalAssetsSnapshot assets,
        Client110NoblesseDistribution distribution, CancellationToken token)
    {
        MySqlWriteTransaction? write = null;
        try
        {
            write = await _lease.BeginWriteAsync(token, IsolationLevel.RepeatableRead);
            await LockLocalAccountAsync(write, account.Account, token);
            if (account.Selected is not { } actor || !LocalEntryRules.Owns(account, account.OwnerGuid))
                throw new LocalEntryLeaseException();
            foreach (ushort id in distribution.Mails.Select(m => m.Recipient).Append(actor.Id).Distinct().Order())
                await LockAssetCharactersAsync(write, id, null, token);
            var current = await ReadSocialLocked(write, new LocalSocialParticipant(account, assets), token);
            string boardKey = NoblesseKey(account.Account);
            string weeklyKey = AdvWeeklyKey(account.Account);
            var board = await ReadReturnValueAsync<Client110NoblessePersistedState>(
                write.Connection, write.Transaction, boardKey, token) ?? Client110NoblessePersistedState.Empty;
            var weekly = await ReadReturnValueAsync<Client110AdvancedDungeonWeeklyState>(
                write.Connection, write.Transaction, weeklyKey, token);
            var allocated = new HashSet<Guid>();
            Guid Allocate()
            {
                Guid id;
                do { id = Guid.NewGuid(); } while (!allocated.Add(id));
                return id;
            }

            // Keep the actual selected actor throughout. An offline recipient only
            // changes its own profile, never the active actor's bag or wallet.
            var settlement = distribution.Plan(current.Account, board);
            foreach (var recipient in settlement.Recipients.OrderBy(c => c.Id))
            {
                var change = new LocalSocialCharacterChange(recipient, current.Assets);
                ValidateSocialChange(current, change);
                var next = MaterializeSocial(current, change, Allocate);
                await SaveSocialCharacter(write, current.Account, next.Character, next.Participant.Assets, token);
                current = next.Participant;
            }
            await RegisterAssetUidsAsync(write, allocated, token);
            await SaveReturnValueAsync(write, boardKey, distribution.Consume(board), token);
            if (settlement.WeeklyUpdate(weekly) is { } updated)
                await SaveReturnValueAsync(write, weeklyKey, updated, token);
            var saved = await ReadLocalSnapshot(write.Connection, write.Transaction, token, account.Account,
                validateGlobalAssets: false);
            await VerifySocialSaved(write, current, saved, token);
            await ValidateRelatedAssetIdentitiesAsync(write.Connection, write.Transaction, saved, new(allocated, []), token);
            token.ThrowIfCancellationRequested();
            return new AssetsWrite(write, current.Account, current.Assets!);
        }
        catch (Exception error)
        {
            DisposeFailedLocalWrite(write, error);
            token.ThrowIfCancellationRequested();
            if (error is MySqlException)
                throw new LocalEntryPersistenceException("Client110NoblesseRewardsPrepare", error);
            throw;
        }
    }
}
