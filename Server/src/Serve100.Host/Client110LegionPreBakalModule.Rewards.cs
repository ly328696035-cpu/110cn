using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110LegionPreBakalModule
{
    // 只按本周本角色已有的奖励事实恢复严格模式。入场与通关并非一一对应，不由此推算入场次数。
    private static async ValueTask RestoreWeeklyRewardsAsync(RuntimeState runtime, RouteContext context,
        LocalAccountSnapshot account, LocalCharacter character, CharacterContentState own, CancellationToken token)
    {
        if (!runtime.StrictGates || runtime.PendingMail is not { } store)
            return;
        long week;
        lock (own.SyncRoot)
            week = own.WeekKey;

        var pending = await store.ReadPendingMailAsync(account.Account, character.Id, token);
        if (!TryGetCharacter(context, out var current, out var selected) || current.Account != account.Account
            || current.OwnerGuid != account.OwnerGuid || current.Epoch != account.Epoch || selected.Id != character.Id)
            return;

        const string prefix = "direct-reward:";
        var keys = pending.Where(row => row.PreferDirectBag).Select(row => row.DeliveryKey);
        if (context.Session.Snapshot.Get<LocalAssetsSnapshot>() is { } assets
            && assets.CharacterId == character.Id && assets.Owner == account.OwnerGuid && assets.Epoch == account.Epoch)
            keys = keys.Concat(assets.Receipts.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..]));

        string ispins = $"ispins:{week}:", cloister = $"cloister:{week}:", dusky = $"dusky:{week}:", preBakal = $"prebakal:{week}:";
        var issued = keys.Where(k => k.StartsWith(ispins, StringComparison.Ordinal) || k.StartsWith(cloister, StringComparison.Ordinal)
            || k.StartsWith(dusky, StringComparison.Ordinal) || k.StartsWith(preBakal, StringComparison.Ordinal)).ToArray();

        void Restore(string content, ushort[] counts)
        {
            for (int i = 0; i < counts.Length; i++)
            {
                string phase = $"{content}{i}:";
                int used = own.IssuedWeeklyRewards.Count(key => key.StartsWith(phase, StringComparison.Ordinal));
                counts[i] = Math.Max(counts[i], (ushort)Math.Min(used, ushort.MaxValue));
            }
        }

        lock (own.SyncRoot)
        {
            if (own.WeekKey != week) return;
            own.IssuedWeeklyRewards.UnionWith(issued);
            Restore(ispins, own.IspinsPhaseRewardUsed);
            Restore(cloister, own.CloisterPhaseRewardUsed);
            Restore(dusky, own.DuskyPhaseRewardUsed);
            own.PreBakalWeeklyRewardClaimed |= own.IssuedWeeklyRewards.Any(k => k.StartsWith(preBakal, StringComparison.Ordinal));
        }
    }

    private sealed record FrozenRecipient(string Account, ushort CharacterId, CharacterContentState State,
        Client110LegionRewardGrant Grant);

    private sealed record FrozenRewardBatch(Guid Key, Guid RunId, long Week, DateTimeOffset SettledAt,
        ImmutableArray<FrozenRecipient> Recipients)
    {
        // Freeze the draw before looking up templates. If a template is unavailable when
        // the week changes, the original grants and expiration origin must remain intact.
        private ImmutableArray<Client110PendingMail> _rows;

        private bool TryPrepareRows(RuntimeState runtime, out string? reason)
        {
            reason = null;
            if (!_rows.IsDefault) return true;
            var templates = runtime.ItemTemplates ?? throw new InvalidOperationException("Missing legion reward templates");
            var rows = ImmutableArray.CreateBuilder<Client110PendingMail>(Recipients.Length);
            foreach (var recipient in Recipients)
            {
                var grant = recipient.Grant;
                var draft = CreateRewardDraft(grant, templates, runtime, SettledAt, requireAll: true, out var missing);
                if (draft is null)
                {
                    if (missing.Count == 0) throw new InvalidDataException($"Empty {grant.ContentCode} reward");
                    reason = $"Incomplete {grant.ContentCode} reward, missing templates: {string.Join(",", missing)}";
                    return false;
                }
                rows.Add(new(recipient.Account, recipient.CharacterId, grant.DeliveryKey, draft, PreferDirectBag: true));
            }
            ImmutableInterlocked.InterlockedInitialize(ref _rows, rows.MoveToImmutable());
            return true;
        }

        // A failed dispatch can close the connection and retire the roster. Keep the same
        // immutable rows reachable by each recipient until MySQL confirms the whole batch.
        public async ValueTask SaveAsync(RuntimeState runtime, CharacterContentState? active, CancellationToken token,
            RouteContext? town = null)
        {
            try
            {
                var store = runtime.PendingMail ?? throw new InvalidOperationException("Missing legion reward store");
                if (!TryPrepareRows(runtime, out var reason))
                {
                    if (town is null) throw new InvalidDataException(reason);
                    // Keep the original batch for a later town sync without interrupting login.
                    await town.RecordResultAsync("Client110LegionRewardPendingTemplates", reason);
                    return;
                }
                await store.AppendPendingMailAsync(_rows, token);
            }
            catch
            {
                foreach (var recipient in Recipients)
                    lock (recipient.State.SyncRoot)
                        recipient.State.UnconfirmedRewards ??= this;
                throw;
            }

            foreach (var recipient in Recipients)
            {
                var own = recipient.State;
                if (ReferenceEquals(own, active)) continue; // Released with the active run's progression.
                lock (own.SyncRoot)
                    if (ReferenceEquals(own.UnconfirmedRewards, this))
                        own.UnconfirmedRewards = null;
            }
        }
    }


    private sealed record PlannedReward(LegionPartyMemberContext Member, Client110LegionRewardGrant Grant,
        ushort[]? PhaseUsage = null, int Phase = 0);

    private static async ValueTask PersistRewardBatchAsync(
        List<PlannedReward> rewards, RuntimeState runtime, CharacterContentState state,
        Guid key, Guid runId, long week, DateTimeOffset settledAt, CancellationToken token)
    {
        if (runtime.PendingMail is null) return;
        FrozenRewardBatch batch;
        lock (state.SyncRoot)
        {
            if (state.UnconfirmedRewards is not { } prior || prior.Key != key || prior.RunId != runId)
            {
                if (rewards.Count == 0) return;
                state.UnconfirmedRewards = new(key, runId, week, settledAt, rewards.Select(reward =>
                    new FrozenRecipient(reward.Member.Account.Account, reward.Member.Character.Id,
                        reward.Member.OwnState, reward.Grant)).ToImmutableArray());
            }
            batch = state.UnconfirmedRewards;
        }
        await batch.SaveAsync(runtime, state, token);
    }

    // A member can leave the roster while still on the same cleared map. Preserve
    // the dungeon identity on each participant, not the party's operation card or phase.
    private static void RememberPartyClear(LegionPartyScope scope, Guid runId)
    {
        if (scope.Roster is null || runId == Guid.Empty) return;
        foreach (var member in scope.OnlineMembers)
            lock (member.OwnState.SyncRoot)
                member.OwnState.LastSettledDungeonRunId = runId;
    }

    // Only publish usage and the optional in-memory adapter after the whole party has committed.
    private static void PublishRewards(List<PlannedReward> rewards, RuntimeState runtime, long week,
        LegionPartyScope scope, Guid runId)
    {
        RememberPartyClear(scope, runId);
        foreach (var reward in rewards)
        {
            var own = reward.Member.OwnState;
            lock (own.SyncRoot)
            {
                if (runtime.PendingMail is null)
                    own.PendingRewards.Enqueue(reward.Grant);
                if (own.WeekKey != week || (runtime.StrictGates && runtime.PendingMail is not null
                    && !own.IssuedWeeklyRewards.Add(reward.Grant.DeliveryKey)))
                    continue;
                if (reward.PhaseUsage is { } usage)
                    usage[reward.Phase] = runtime.StrictGates ? checked((ushort)(usage[reward.Phase] + 1)) : (ushort)1;
                else
                    own.PreBakalWeeklyRewardClaimed = true;
            }
        }
    }

    private static async ValueTask FlushPendingRewardsIfReadyAsync(
        RouteContext context,
        ushort sequence,
        CharacterContentState state,
        RuntimeState runtime,
        CancellationToken token)
    {
        if (runtime.PendingMail is { } store)
        {
            await Client110PendingMailDelivery.FlushAsync(store, context, sequence, token);
            return;
        }

        // Standalone route adapters with no backing store keep the original deferred delivery contract.
        if (runtime.RewardGranter is null && !Client110PendingMail.Ready(context.Session.Snapshot, context.Session.Id))
            return;

        while (true)
        {
            Client110LegionRewardGrant grant;
            lock (state.SyncRoot)
            {
                if (state.PendingRewards.Count == 0) return;
                grant = state.PendingRewards.Peek();
            }
            bool delivered = runtime.RewardGranter is { } granter
                ? await granter(context, grant, token)
                : runtime.ItemTemplates is not { } templates
                    || await TryDeliverSystemMailAsync(context, sequence, grant, templates, runtime, token);
            if (delivered)
            {
                lock (state.SyncRoot)
                    if (state.PendingRewards.TryPeek(out var current) && ReferenceEquals(current, grant))
                        state.PendingRewards.Dequeue();
            }

            await context.RecordResultAsync("Client110LegionRewardDelivery", JsonSerializer.Serialize(new
            {
                grant.DeliveryKey,
                grant.ContentCode,
                Delivered = delivered,
                ItemCount = grant.Items.Length
            }));
            if (!delivered) return;
        }
    }

    private static LocalSystemMailDraft? CreateRewardDraft(
        Client110LegionRewardGrant grant, ILocalItemTemplates templates, RuntimeState runtime,
        DateTimeOffset now, bool requireAll, out List<uint> missingIds)
    {
        if (runtime.PrepareItems is { } prepare)
        {
            var ids = grant.Items.Where(x => x.ItemId != 0 && x.Count != 0).Select(x => x.ItemId).Distinct().ToArray();
            lock (runtime.PrepareLock)
                prepare(ids);
        }

        var attachments = ImmutableArray.CreateBuilder<LocalAssetGrant>();
        missingIds = [];
        for (int i = 0; i < grant.Items.Length; i++)
        {
            var (itemId, count) = grant.Items[i];
            if (itemId == 0 || count == 0)
                continue;
            if (templates.Get(itemId) is not { } template)
            {
                missingIds.Add(itemId);
                continue;
            }
            uint equipmentQualitySeed = DeterministicQualitySeed(grant.DeliveryKey, i);
            bool isCustomEpic = runtime.Catalog.EquipmentRewards.CustomEpics.Contains(itemId);
            var optionRule = grant.FlipRules.IsDefault
                ? ResolveContentOptionLevelRule(grant.ContentCode, grant.MailTitle, isCustomEpic)
                : grant.FlipRules[i];
            int itemIndex = i, optionStep = 0;
            ulong DeterministicOptionRoll(ulong bound)
                => bound <= 1 ? 0 : DeterministicDraw($"{grant.DeliveryKey}:opt:{itemIndex}", optionStep++, (uint)Math.Min(bound, uint.MaxValue)) % bound;
            attachments.Add(BuildDirectRewardGrant(template, count, now, equipmentQualitySeed, optionRule, random: DeterministicOptionRoll));
        }

        if (attachments.Count == 0 || ((requireAll || !grant.FlipRules.IsDefault) && attachments.Count != grant.Items.Length))
            return null;
        return new(grant.MailSender, grant.MailTitle, grant.MailBody, grant.Gold, attachments.ToImmutable());
    }

    private static async ValueTask<bool> TryDeliverSystemMailAsync(
        RouteContext context, ushort sequence, Client110LegionRewardGrant grant,
        ILocalItemTemplates templates, RuntimeState runtime, CancellationToken token)
    {
        var now = runtime.Clock();
        var draft = CreateRewardDraft(grant, templates, runtime, now, requireAll: false, out var missingIds);
        if (draft is null)
        {
            await context.RecordResultAsync("Client110LegionRewardTemplateMissing", JsonSerializer.Serialize(new
            {
                grant.DeliveryKey,
                grant.ContentCode,
                MissingItemIds = missingIds
            }));
            return false;
        }

        var priorAssets = context.Session.Snapshot.Get<LocalAssetsSnapshot>();
        uint createdUnix = checked((uint)Math.Clamp(now.ToUnixTimeSeconds(), 1, uint.MaxValue));
        var result = await context.Session.SubmitAsync(
            new LocalSystemMailCommand(grant.DeliveryKey, draft, createdUnix, PreferDirectBag: true), token);
        if (result.Outcome is not LocalCommerceOutcome { Result: LocalCommerceStatus.MailDelivered } deliveredOutcome)
            return false;
        await ProjectDirectRewardDeliveryAsync(context, sequence, priorAssets, deliveredOutcome, token);
        return true;
    }

    internal static LocalClient110OptionLevelRule? ResolveContentOptionLevelRule(
        string? contentCode,
        string? mailTitle = null,
        bool isCustomEpic = false)
        => contentCode switch
        {
            // 严格对齐 110CN PVF 原版翻牌 booster [action type] 词条等级规则：
            // 伊斯翻牌：普通/融合 10332481/10344972/10344973 -> gid=10 c0 (55~80, 均58.2)；3阶定制 10334099 -> gid=10 c1 (63~80, 均66.5)
            "ispins" => isCustomEpic
                ? new LocalClient110OptionLevelRule(10, 4, 1)
                : new LocalClient110OptionLevelRule(10, 4, 0),
            // 次元回廊翻牌：普通 10338477..10338493 -> gid=17 c0 (63~80, 均65.0)；定制 10338488/10338500 -> gid=17 c1 (68~80, 均70.5)
            "dimension_cloister" => isCustomEpic
                ? new LocalClient110OptionLevelRule(17, 4, 1)
                : new LocalClient110OptionLevelRule(17, 4, 0),
            // 幽暗岛翻牌：1~3阶 10351588..10351603 -> gid=29 c0 (72~75, 均73.5)；因果毁灭 10351610/10351611 -> gid=31 c0 (75~78, 均76.5)
            "dusky_island" => mailTitle is not null && mailTitle.Contains("因果毁灭", StringComparison.Ordinal)
                ? new LocalClient110OptionLevelRule(31, 4, 0)
                : new LocalClient110OptionLevelRule(29, 4, 0),
            // 机械崛起：开战 -> gid=10 c0 (55~80, 均58.2)
            "pre_bakal" => new LocalClient110OptionLevelRule(10, 4, 0),
            // 巴卡尔攻坚战（普通/困难个人翻牌 10337792..10337796 / 10342638..10342645）-> gid=14 c9 (70~80, 均72.5)
            "bakal_raid_flip" or "bakal_raid_auction" => new LocalClient110OptionLevelRule(14, 4, 9),
            "gaebolg" => new LocalClient110OptionLevelRule(26, 4, 1),       // 盖波加：58~73级
            "noblesse_code" => new LocalClient110OptionLevelRule(28, 4, 1), // 贵族机要：31~56级
            _ => null
        };

    internal static LocalAssetGrant BuildDirectRewardGrant(
        LocalItemTemplate template,
        uint count,
        DateTimeOffset now,
        uint? qualitySeed = null,
        LocalClient110OptionLevelRule? optionLevelRule = null,
        ILocalClient110GrowthCatalog? growth110 = null,
        Func<ulong, ulong>? random = null)
    {
        uint safeCount = Math.Min(count, Math.Max(1u, template.StackLimit));
        // Preserve the original binding and expiry even for deterministic equipment rolls.
        // A rejected template must never become a permanent item through a fallback grant.
        var grant = LocalGiftBoxRules.Grant(template, safeCount, now, qualitySeed);

        if (optionLevelRule is { } rule
            && template.Kind is LocalItemKind.Weapon or LocalItemKind.Equipment
            && (growth110 ?? LocalAssetsModule.Client110GrowthCatalog) is { } growth)
        {
            bool isSeon110 = template.MinimumLevel >= 110;
            if (growth.RollOptionLevel(rule, isSeon110, random) is { } rolledLv
                && LocalClient110GrowthRules.BuildSeededOptions(template, growth, rolledLv) is { } seeded)
            {
                grant = grant with { Attributes = grant.Attributes with { Epic110Options = seeded } };
            }
        }

        return grant;
    }

    internal static uint DeterministicQualitySeed(string deliveryKey, int index)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{deliveryKey}:quality:{index}"), hash);
        uint raw = BinaryPrimitives.ReadUInt32LittleEndian(hash);
        return (raw % 999_999_998u) + 1u;
    }

    internal static uint DeterministicDraw(string seedKey, int step, uint modulus)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{seedKey}:{step}"), hash);
        return BinaryPrimitives.ReadUInt32LittleEndian(hash) % modulus;
    }

    private const uint ItemBeryl = 10327283u;                 // 金绿柱石
    private const uint ItemFlawlessCore = 10327281u;          // 炉岩核
    private const uint ItemWarpedCube = 10336286u;            // 扭曲的次元晶体
    private const uint ItemDimFloatingStone = 10343400u;      // 微光悬浮石
    private const uint ItemIspinsSplitBreath = 10334652u;     // 分裂的四方龙息
    private const uint ItemIspinsFusedBreath = 10334653u;     // 融合的四方龙息
    private const uint ItemCloisterHazyFragment = 10338507u;  // 朦胧的记忆碎片
    private const uint ItemCloisterRadiantFragment = 10338508u; // 耀眼的记忆碎片
    private const uint ItemCloisterValorTrace = 10338517u;    // 勇者光迹 - 大魔法师的次元回廊
    private const uint ItemDuskySettledAura = 10350666u;      // 沉淀的幽紫妖气
    private const uint ItemDuskyFloatingAura = 10350667u;     // 飘浮的幽紫妖气
    private const uint ItemDuskyVictorMedal = 10350728u;      // 制胜者奖章 - 幽暗岛
    private const uint ItemBurningBakalSeal = 10336285u;      // 燃烧的爆龙王印章

    /// <summary>
    /// 按真实 110CN PVF 军团本翻牌结构（稀有装备/定制/贴膜概率 ×3）抽取单阶段翻牌装备与专属融合贴膜：
    /// - 伊斯大陆（stolenlandispins.etc）：1/2阶 0 史诗 + 3.75%(1.25%×3)贴膜；3阶 60%(20%×3)定制史诗 + 3.75%贴膜；全通无保底贴膜；
    /// - 次元回廊（myresdimensioncloister.etc）：1/2阶 0 史诗 + 5%(1.67%×3)贴膜；3/超越阶 60%(20%×3)定制史诗 + 5%贴膜；全通无保底贴膜；
    /// - 幽暗岛（duskyisland.etc）：1阶 必1史诗/0贴膜；2阶 必1史诗 + 60%定制 + 3%(1%×3)贴膜；3阶 必1史诗 + 100%定制 + 15%(5%×3)贴膜；因果毁灭 必2史诗(含定制) + 必1贴膜。
    /// </summary>
    internal static (ImmutableArray<uint> BasicEquips, ImmutableArray<uint> AdditionalEquips) RollLegionStageEquipments(
        Client110LegionEquipmentRewardPool pool,
        ImmutableArray<uint> fusionPool,
        string seedKey,
        int guaranteedEpics,
        int bonusCustomChancePer10000,
        int fusionChancePer10000,
        int customSharePer10000 = 3_000,
        bool forceFirstCustomEpic = false,
        bool includeGuaranteedFusion = false)
    {
        var basic = ImmutableArray.CreateBuilder<uint>(4);
        var additional = ImmutableArray.CreateBuilder<uint>(2);
        int step = 0;

        uint PickEpic(bool forceCustom)
        {
            bool useCustom = !pool.CustomEpics.IsDefaultOrEmpty
                && (forceCustom || pool.FixedEpics.IsDefaultOrEmpty || DeterministicDraw(seedKey, step++, 10_000u) < (uint)customSharePer10000);
            var source = useCustom ? pool.CustomEpics : pool.FixedEpics;
            if (source.IsDefaultOrEmpty)
                return 0u;
            return source[(int)DeterministicDraw(seedKey, step++, (uint)source.Length)];
        }

        uint PickFusion()
        {
            if (fusionPool.IsDefaultOrEmpty)
                return 0u;
            return fusionPool[(int)DeterministicDraw(seedKey, step++, (uint)fusionPool.Length)];
        }

        for (int i = 0; i < guaranteedEpics; i++)
        {
            uint epic = PickEpic(i == 0 && forceFirstCustomEpic);
            if (epic != 0)
                basic.Add(epic);
        }

        if (bonusCustomChancePer10000 >= 10_000
            || (bonusCustomChancePer10000 > 0 && DeterministicDraw(seedKey, step++, 10_000u) < (uint)bonusCustomChancePer10000))
        {
            uint bonusCustom = PickEpic(forceCustom: true);
            if (bonusCustom != 0)
                basic.Add(bonusCustom);
        }

        if (!includeGuaranteedFusion
            && !fusionPool.IsDefaultOrEmpty
            && (fusionChancePer10000 >= 10_000
                || (fusionChancePer10000 > 0 && DeterministicDraw(seedKey, step++, 10_000u) < (uint)fusionChancePer10000)))
        {
            uint bonusFusion = PickFusion();
            if (bonusFusion != 0)
                basic.Add(bonusFusion);
        }

        if (includeGuaranteedFusion)
        {
            uint guaranteedFusion = PickFusion();
            if (guaranteedFusion != 0)
                additional.Add(guaranteedFusion);
        }

        return (basic.ToImmutable(), additional.ToImmutable());
    }

    /// <summary>
    /// 按原版概率 ×3 抽取机械崛起：开战通关翻牌装备：
    /// 必给 1 件 105 史诗 + 50% 追加第 2 件（自定义占比 35%）+ 10% 概率追加 1 件巴卡尔防具融合贴膜。
    /// </summary>
    internal static ImmutableArray<uint> RollPreBakalEquipments(Client110LegionEquipmentRewardPool pool, string seedKey)
    {
        var items = ImmutableArray.CreateBuilder<uint>(3);
        int step = 0;

        uint PickEpic()
        {
            bool useCustom = !pool.CustomEpics.IsDefaultOrEmpty
                && (pool.FixedEpics.IsDefaultOrEmpty || DeterministicDraw(seedKey, step++, 10_000u) < 3_500u);
            var source = useCustom ? pool.CustomEpics : pool.FixedEpics;
            return source.IsDefaultOrEmpty ? 0u : source[(int)DeterministicDraw(seedKey, step++, (uint)source.Length)];
        }

        uint first = PickEpic();
        if (first != 0)
            items.Add(first);

        if (DeterministicDraw(seedKey, step++, 10_000u) < 5_000u)
        {
            uint second = PickEpic();
            if (second != 0)
                items.Add(second);
        }

        if (!pool.BakalFusions.IsDefaultOrEmpty && DeterministicDraw(seedKey, step++, 10_000u) < 1_000u)
            items.Add(pool.BakalFusions[(int)DeterministicDraw(seedKey, step++, (uint)pool.BakalFusions.Length)]);

        return items.ToImmutable();
    }

    internal static async ValueTask ProjectDirectRewardDeliveryAsync(
        RouteContext context,
        ushort sequence,
        LocalAssetsSnapshot? priorAssets,
        LocalCommerceOutcome outcome,
        CancellationToken token)
    {
        if (outcome.Assets is { } assets && (priorAssets is null || !LocalItemRules.SameAssets(priorAssets, assets)))
        {
            var oldBag = priorAssets is null
                ? new Dictionary<ushort, LocalItemAsset>()
                : LocalItemRules.All(priorAssets).Where(r => r.Location == 0 && r.Slot is >= 3 and <= 374).ToDictionary(r => r.Slot);
            var newBag = LocalItemRules.All(assets).Where(r => r.Location == 0 && r.Slot is >= 3 and <= 374).ToDictionary(r => r.Slot);
            var changes = newBag.Values
                .Where(row => !oldBag.TryGetValue(row.Slot, out var old) || !LocalItemRules.Same(old, row))
                .Select(LocalAssetsModule.ItemView)
                .ToArray();
            var cleared = oldBag.Keys.Except(newBag.Keys).ToArray();
            bool goldChanged = priorAssets is null || priorAssets.Gold != assets.Gold;
            if (changes.Length > 0 || cleared.Length > 0 || goldChanged)
            {
                uint? goldU32 = goldChanged
                    ? (assets.Gold <= 0 ? 0u : assets.Gold >= uint.MaxValue ? uint.MaxValue : (uint)assets.Gold)
                    : null;
                await SendNoticeFrameAsync(context, 14, sequence,
                    Client110FestivalItemsPackets.OrdinaryBagDeltaWithWallet188(goldU32, changes, cleared), token);
            }

            await Client110AssetsSkillsModule.ProjectCommonInventoryChange110Async(context, sequence, priorAssets, assets, token);
        }

        if (outcome.MailId != 0 && outcome.Account.Selected is not null)
            await Client110AssetsSkillsModule.ProjectMailbox110Async(context, sequence, outcome.Account, token);
    }
}
