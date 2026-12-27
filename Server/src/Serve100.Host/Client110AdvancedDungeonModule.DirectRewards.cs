using System.Collections.Immutable;
using System.Security.Cryptography;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110AdvancedDungeonModule
{
    private sealed record DirectRecipient(MeisterScopeMember Member, LocalCommerceOwnerScope Owner, Client110DirectReward? Reward);

    private static bool UsesDirectRewards(uint dungeonId)
        => dungeonId == GaeBolgStageDungeonIds[3] || dungeonId is UnknownForestNormalDungeonId or UnknownForestEvilDungeonId;

    // A failed account write leaves the run available. Its original week and score must survive the next clear/exit.
    private static async ValueTask CommitDirectClearAsync(LocalDungeonState run, MeisterScope scope,
        RouteContext sender, ushort sequence, RuntimeState runtime, uint now, CancellationToken token)
    {
        var state = scope.State;
        uint dungeon = run.Definition!.Id;
        bool gae = dungeon == GaeBolgStageDungeonIds[3];
        if (run.RunId == Guid.Empty)
            throw new InvalidDataException("Missing advanced dungeon clear identity");
        var senderSnapshot = sender.Session.Snapshot;
        if (senderSnapshot.Get<LocalAccountSnapshot>() is not { Selected: { } selected } active
            || !LocalEntryRules.Owns(active, sender.Session.Id) || active.OwnerGuid != run.Owner
            || active.Epoch != run.Epoch || selected.Id != run.CharacterId)
            throw new LocalEntryLeaseException();
        uint score;
        uint created;
        lock (state.SyncRoot)
        {
            if (state.DirectClear is { } prior && prior.Run == run.RunId)
            {
                if (prior.Confirmed) return;
                created = prior.Created;
                score = prior.Score;
            }
            else
            {
                if (gae)
                {
                    AwardGaeBolgStageScoreLocked(state, 3);
                    state.GaeBolgTotalScore = Math.Max(state.GaeBolgTotalScore, 400u);
                }
                score = gae ? state.GaeBolgTotalScore : 0;
                created = now;
                state.DirectClear = (run.RunId, created, score, false);
            }
        }

        var store = runtime.DirectRewardStore;
        var week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(DateTimeOffset.FromUnixTimeSeconds(created));
        var recipients = new List<DirectRecipient>(scope.OnlineMembers.Count);
        // Record every eligible member before the first network write, including bag projections.
        foreach (var member in scope.OnlineMembers)
        {
            var session = member.Peer.Session;
            var snapshot = session.Snapshot;
            if (snapshot.Get<LocalAccountSnapshot>() is not { Selected: { } actor } account
                || actor.Id != member.CharId || !LocalEntryRules.Owns(account, session.Id)
                || snapshot.Get<LocalDungeonState>() is not { } participant || participant.RunId != run.RunId
                || participant.Definition?.Id != dungeon || participant.Owner != account.OwnerGuid
                || participant.Epoch != account.Epoch || participant.CharacterId != actor.Id)
                continue;

            var owner = new LocalCommerceOwnerScope(account.Account, account.OwnerGuid, account.Epoch,
                actor.Id, snapshot.Get<LocalChannelState>()?.SelectionGeneration ?? 0);
            var saved = await store.MutateWeeklyAsync(owner.Account, previous =>
            {
                if (!Client110AdvancedDungeonWeeklyRules.CanReserveDirectReward(previous, week, actor.Id, dungeon, run.RunId))
                    return previous;
                var draw = DrawDirectReward(run.RunId, actor, dungeon, week, created, score, runtime);
                return Client110AdvancedDungeonWeeklyRules.ReserveDirectReward(previous, draw);
            }, token);
            var reward = saved.DirectRewards.SingleOrDefault(r => r.RunId == run.RunId && r.CharacterId == actor.Id);
            if (reward is not null && reward.DungeonId != dungeon)
                throw new InvalidDataException("Advanced reward belongs to another dungeon");
            recipients.Add(new(member, owner, reward));
        }

        if (!recipients.Any(r => r.Member.Peer.Session == sender.Session))
            throw new LocalEntryLeaseException();
        foreach (var entry in recipients)
            if (entry.Reward is { Delivered: false } reward)
                await DeliverDirectRewardAsync(entry.Member.Peer, entry.Member.Peer.Session == sender.Session ? sequence : (ushort)0,
                    entry.Owner, reward, runtime, token);

        byte[] notice;
        byte[]? banner = null;
        lock (state.SyncRoot)
        {
            if (state.DirectClear is not { Confirmed: false } pending || pending.Run != run.RunId)
                return;
            if (gae)
                notice = CompleteGaeBolgLocked(state, score, recipients);
            else
                (notice, banner) = CompleteForestLocked(state, dungeon, recipients, now);
            state.DirectClear = (run.RunId, created, score, true);
        }
        if (gae)
            await BroadcastGaeBolgInfoAsync(scope, sender, sequence, state, now, token, rewardNoticeBefore: notice);
        else
            await BroadcastNoticesAsync(scope, sender, sequence,
            [
                (Client110AdvancedDungeonPackets.UnknownForestClearRewardNoticeOpcode, notice),
                (Client110AdvancedDungeonPackets.UnknownForestInfoNoticeOpcode, banner!)
            ], token);
        if (runtime.AdvancedStore is { } weekly)
            await RefreshWeeklyUsageAsync(scope, sender, sequence, weekly, runtime.Clock(), token);
    }

    private static Client110DirectReward DrawDirectReward(Guid run, LocalCharacter actor, uint dungeon,
        long week, uint created, uint score, RuntimeState runtime)
    {
        if (dungeon != GaeBolgStageDungeonIds[3])
        {
            uint box = dungeon == UnknownForestEvilDungeonId ? UnknownForestEvilRewardBoxId : UnknownForestNormalRewardBoxId;
            return new(run, actor.Id, dungeon, week, created, 0, 0, [new(box, 1)]);
        }
        int tier = score switch { >= 1100 => 3, >= 800 => 2, >= 600 => 1, _ => 0 };
        var cards = runtime.ClearRewards?.Draw(Client110ClearContent.GaeBolg, tier,
            actor.Job, actor.Gameplay.Progression.GrowType, n => (uint)RandomNumberGenerator.GetInt32(checked((int)n)));
        return new(run, actor.Id, dungeon, week, created, score,
            cards is null ? (byte)(tier > 0 ? 1 : 0) : cards.Max(c => c.Gold),
            cards is null ? [.. BuildGaeBolgClearRewards(score).Select(r => new Client110DirectDrop(r.ItemId, r.Count))]
                : [.. cards.Select(c => new Client110DirectDrop(c.Id, checked((uint)c.Count)))]);
    }

    private static async ValueTask FlushPendingDirectRewardsAsync(RouteContext context, ushort sequence,
        RuntimeState runtime, CancellationToken token)
    {
        if (!IsTownOrSpecialLobbyReadyForMail(context)) return;
        var snapshot = context.Session.Snapshot;
        if (snapshot.Get<LocalAccountSnapshot>() is not { Selected: { } actor } account
            || !LocalEntryRules.Owns(account, context.Session.Id)) return;
        var owner = new LocalCommerceOwnerScope(account.Account, account.OwnerGuid, account.Epoch,
            actor.Id, snapshot.Get<LocalChannelState>()?.SelectionGeneration ?? 0);
        var weekly = await runtime.DirectRewardStore.ReadWeeklyAsync(owner.Account, token);
        foreach (var reward in weekly.DirectRewards)
            if (!reward.Delivered && reward.CharacterId == owner.CharacterId)
                await DeliverDirectRewardAsync(context, sequence, owner, reward, runtime, token);
    }

    private static async ValueTask DeliverDirectRewardAsync(RouteContext context, ushort sequence,
        LocalCommerceOwnerScope owner, Client110DirectReward reward, RuntimeState runtime, CancellationToken token)
    {
        if (runtime.ItemTemplates is not { } templates) return;
        bool gae = reward.DungeonId == GaeBolgStageDungeonIds[3];
        var content = gae ? "gaebolg" : "unknownforest";
        string key = $"client110:{content}:{owner.CharacterId}:{reward.RunId:N}";
        var ids = reward.Items.Select(i => i.ItemId).Distinct().ToArray();
        if (runtime.PrepareItems is { } prepare)
            lock (runtime.PrepareLock) prepare(ids);

        var created = DateTimeOffset.FromUnixTimeSeconds(reward.CreatedUnix);
        var rule = Client110LegionPreBakalModule.ResolveContentOptionLevelRule(gae ? "gaebolg" : "seon");
        var attachments = ImmutableArray.CreateBuilder<LocalAssetGrant>();
        int eqIndex = 0;
        foreach (var item in reward.Items)
        {
            if (templates.Get(item.ItemId) is not { } template)
            {
                await context.RecordResultAsync("Client110AdvancedRewardTemplateMissing", $"dungeon={reward.DungeonId}; item={item.ItemId}");
                return;
            }
            bool equipment = template.Kind is LocalItemKind.Weapon or LocalItemKind.Equipment;
            uint limit = equipment ? 1u : Math.Max(1u, template.StackLimit);
            for (uint remaining = item.Count; remaining > 0;)
            {
                uint count = Math.Min(remaining, limit);
                remaining -= count;
                if (equipment)
                {
                    int step = eqIndex++, index = 0;
                    uint seed = DeterministicRollRange($"{key}:q:{step}", 999_999_998u) + 1u;
                    ulong Roll(ulong bound) => bound <= 1 ? 0
                        : DeterministicRollRange($"{key}:opt:{step}:{index++}", (uint)Math.Min(bound, uint.MaxValue)) % bound;
                    attachments.Add(Client110LegionPreBakalModule.BuildDirectRewardGrant(template, count, created,
                        seed, optionLevelRule: rule, random: Roll));
                }
                else
                    attachments.Add(Client110LegionPreBakalModule.BuildDirectRewardGrant(template, count, created));
            }
        }
        string label = reward.DungeonId == UnknownForestEvilDungeonId ? "隐秘之林" : "未知之林";
        var draft = new LocalSystemMailDraft(gae ? "代号：盖波加" : "未知之森",
            gae ? "代号：盖波加通关奖励" : $"{label}通关奖励",
            gae ? $"恭喜完成代号：盖波加作战（总评分：{reward.Score}），请查收能量核心奖励。"
                : $"恭喜通关{label}，请查收森林的生命之息奖励礼盒。", 0, attachments.ToImmutable());
        var prior = context.Session.Snapshot.Get<LocalAssetsSnapshot>();
        var result = await context.Session.SubmitAsync(
            new LocalSystemMailCommand(key, draft, reward.CreatedUnix, PreferDirectBag: true) { ExpectedScope = owner }, token);
        if (result.Outcome is not LocalCommerceOutcome { Result: LocalCommerceStatus.MailDelivered } delivered)
        {
            await context.RecordResultAsync("Client110AdvancedRewardPending", $"dungeon={reward.DungeonId}");
            return;
        }

        // The bag/mail receipt is authoritative if the process stops between these commits.
        await runtime.DirectRewardStore.MutateWeeklyAsync(owner.Account, previous =>
            Client110AdvancedDungeonWeeklyRules.MarkDirectRewardDelivered(previous, owner.CharacterId, reward.RunId), token);
        await Client110LegionPreBakalModule.ProjectDirectRewardDeliveryAsync(context, sequence, prior, delivered, token);
    }
}
