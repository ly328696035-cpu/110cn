using System.Collections.Immutable;
using System.Globalization;

namespace Serve100.Game;

public sealed record Client110NoblesseMail(ushort Recipient, int Batch, LocalSystemMailDraft Draft);

/// <summary>One completed board, including every recipient and every mail batch.</summary>
public sealed record Client110NoblesseDistribution(
    Client110NoblessePersistedState Expected, ImmutableArray<Client110NoblesseMail> Mails, uint Created)
{
    // Old pending distributions reuse the attachment timestamp, not their old weekly bucket.
    public uint SettledAt { get; init; } = Created;

    private int Sequence => checked(Expected.RewardDeliverySequence + 1);

    public string DeliveryKey(Client110NoblesseMail mail)
        => Expected.RewardRunId == Guid.Empty
            ? $"noblesse110:{Expected.ActiveCharacterId}:run:{Expected.RunCounter}:seq:{Sequence}:to:{mail.Recipient}:batch:{mail.Batch}"
            : $"noblesse110:run:{Expected.ActiveCharacterId}:{Expected.RunCounter}:{Expected.RewardRunId:N}"
            + $":seq:{Sequence}:char:{mail.Recipient}:b:{mail.Batch}";

    // A legacy board may have committed only a prefix of recipients. Even a claimed
    // or deleted mail has a durable receipt. Check its original payload before
    // reusing the receipt, and never move a previously delivered batch elsewhere.
    private bool LegacyBatch(string key, ushort recipient, out int batch, out uint created)
    {
        batch = 0;
        created = 0;
        if (Expected.RewardRunId != Guid.Empty) return false;
        string prefix = $"noblesse110:char:{recipient}:ts:";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string[] fields = key[prefix.Length..].Split(':');
        return fields.Length is 3 or 5 && fields[1] == "seq"
            && uint.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out created)
            && fields[2] == Sequence.ToString(CultureInfo.InvariantCulture)
            && (fields.Length == 3 || fields[3] == "b"
                && int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out batch));
    }

    public sealed record Settlement(ImmutableArray<LocalCharacter> Recipients, ushort Actor, long Week, bool AllReceiptsThisWeek)
    {
        public Client110AdvancedDungeonWeeklyState? WeeklyUpdate(Client110AdvancedDungeonWeeklyState? previous)
        {
            const uint id = Client110AdvancedDungeonWeeklyRules.NoblesseBoardFinalDungeonId;
            // 旧版周汇总没有场次。已全部投递时仅补本周可以证明的下限，不把旧周或不明时间的奖励算入本周。
            if (Recipients.IsEmpty && (!AllReceiptsThisWeek
                || Client110AdvancedDungeonWeeklyRules.ReadUsage(previous, Week, Actor, id).RewardUsed > 0))
                return null;
            return Client110AdvancedDungeonWeeklyRules.RecordClearReward(previous, Week, Actor, id);
        }
    }

    public Settlement Plan(LocalAccountSnapshot account, Client110NoblessePersistedState saved)
    {
        // Earlier saves sometimes omit the unused tail of the four reward slots.
        static IEnumerable<Client110NoblessePersistedRewardSlot> Slots(Client110NoblessePersistedState board)
            => board.RewardSlots.Concat(Enumerable.Repeat(new Client110NoblessePersistedRewardSlot(-1, 0), 4)).Take(4);
        if (account.Selected is not { } actor || actor.Id != Expected.ActiveCharacterId
            || saved.ActiveCharacterId != actor.Id || !saved.LastRunSucceeded || !Expected.LastRunSucceeded
            || saved.RewardRunId != Expected.RewardRunId || saved.RunCounter != Expected.RunCounter
            || saved.RewardDeliverySequence != Expected.RewardDeliverySequence || saved.RewardDeliverySequence < 0
            || saved.PendingDeliveryTime != Expected.PendingDeliveryTime
            || !saved.PendingAssignments.AsSpan().SequenceEqual(Expected.PendingAssignments.AsSpan())
            || !saved.PendingAssignments.IsDefaultOrEmpty && saved.PendingDeliveryTime != Created
            || saved.Difficulty != Expected.Difficulty || saved.UsedEnhancedTicket != Expected.UsedEnhancedTicket
            || saved.RewardSlots.Length > 4 || Expected.RewardSlots.Length > 4 || !Slots(saved).SequenceEqual(Slots(Expected))
            || !saved.LootItems.Select(i => (i.ItemId, i.Count)).SequenceEqual(Expected.LootItems.Select(i => (i.ItemId, i.Count)))
            || Mails.IsDefaultOrEmpty || Created == 0)
            throw new InvalidDataException("Noblesse reward board is missing, changed or already consumed");

        var recipients = saved.RewardSlots.Where(s => s.RewardSlotCount > 0 && s.CharacNo is > 0 and <= ushort.MaxValue)
            .Select(s => (ushort)s.CharacNo).Append(actor.Id).ToHashSet();
        if (Mails.Any(m => !recipients.Contains(m.Recipient) || !account.Characters.Any(c => c.Id == m.Recipient)
                || m.Draft.Gold != 0 || m.Draft.Attachments.IsDefaultOrEmpty || m.Draft.Attachments.Length > 24))
            throw new InvalidDataException("Noblesse recipient or attachment batch is invalid");

        static long WeekOf(uint time) => Client110AdvancedDungeonWeeklyRules.CurrentWeek(DateTimeOffset.FromUnixTimeSeconds(time));
        long week = WeekOf(SettledAt);
        bool allReceiptsThisWeek = Expected.RewardRunId == Guid.Empty;
        var changed = ImmutableArray.CreateBuilder<LocalCharacter>();
        foreach (var character in account.Characters.Where(c => recipients.Contains(c.Id)))
        {
            var mailbox = character.Gameplay.Mailbox;
            var batches = Mails.Where(m => m.Recipient == character.Id).OrderBy(m => m.Batch).ToArray();
            var delivered = new HashSet<int>();
            if (Expected.RewardRunId == Guid.Empty)
            {
                // Our pre-upgrade boards used the original actor, run and sequence in the key.
                string prefix = $"noblesse110:{Expected.ActiveCharacterId}:run:{Expected.RunCounter}:seq:{Sequence}:to:{character.Id}:batch:";
                foreach (string key in mailbox.DeliveryReceipts.Keys)
                {
                    if (!LegacyBatch(key, character.Id, out int batch, out uint created)
                        && !(key.StartsWith(prefix, StringComparison.Ordinal)
                            && int.TryParse(key.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out batch)))
                        continue;
                    if (batch >= batches.Length)
                        throw new InvalidDataException("Noblesse legacy delivery cannot be reassigned");
                    _ = LocalMailboxRules.Deliver(character.Id, mailbox, key, batches[batch].Draft, Created);
                    if (created == 0)
                        created = mailbox.Mails.FirstOrDefault(m => m.DeliveryKey == key)?.Created
                            ?? (uint)Math.Max(0, saved.PendingDeliveryTime);
                    allReceiptsThisWeek &= created != 0 && WeekOf(created) == week;
                    delivered.Add(batch);
                }
            }
            for (int i = 0; i < batches.Length; i++)
            {
                var mail = batches[i];
                if (mail.Batch != i)
                    throw new InvalidDataException("Noblesse batches must be consecutive");
                if (!delivered.Contains(i))
                    mailbox = LocalMailboxRules.Deliver(character.Id, mailbox, DeliveryKey(mail), mail.Draft, Created,
                        allowSupportedNew: true).Next;
            }
            if (!ReferenceEquals(character.Gameplay.Mailbox, mailbox))
                changed.Add(character with { Gameplay = character.Gameplay with { Mailbox = mailbox } });
        }
        return new(changed.ToImmutable(), actor.Id, week, allReceiptsThisWeek);
    }

    public Client110NoblessePersistedState Consume(Client110NoblessePersistedState saved)
        => saved with
        {
            RewardDeliverySequence = Sequence, LootItems = [], RewardSlots = [], RoomState = 4,
            StateTimestamp = 0, BoardInitialized = false, ActiveDungeonId = 0, Areas = [],
            LastRunSucceeded = false, UsedEnhancedTicket = false, PendingAssignments = [], PendingDeliveryTime = 0
        };

    public async ValueTask<bool> CommitAsync(GameSession session, IClient110AdvancedDungeonStore store,
        LocalCommerceOwnerScope scope, CancellationToken token)
    {
        try
        {
            await using var reserved = await session.ReserveAsync(token);
            var snapshot = reserved.Snapshot;
            if (snapshot.Get<LocalAccountSnapshot>() is not { } account || !LocalEntryRules.Owns(account, session.Id)
                || !scope.Matches(account, snapshot.Get<LocalChannelState>())) return false;
            var assets = snapshot.Get<LocalAssetsSnapshot>();
            if (assets is null && store is ILocalAssetsStore assetStore)
                assets = await assetStore.ReadAssetsAsync(account, token);
            if (assets is null) return false;
            LocalAssetsRules.Validate(assets, account);
            using var prepared = await store.PrepareNoblesseRewardsAsync(account, assets, this, token);
            var outcome = new LocalCommerceOutcome(LocalCommerceStatus.MailDelivered,
                prepared.ProposedAccount, prepared.ProposedAssets, Apply: true);
            return SessionCoordination.TryCommit([reserved], [new CommandEffect("NoblesseRewards", outcome)], () =>
            {
                try { prepared.Commit(); return true; }
                catch (LocalEntryPersistenceException error) when (error.Phase == "NoblesseBoardChanged") { return false; }
            }, token) is not null;
        }
        catch (Exception error) when (session.UncertainCommit is null
            && error is LocalEntryPersistenceException or LocalEntryLeaseException or InvalidDataException)
        {
            return false;
        }
    }
}
