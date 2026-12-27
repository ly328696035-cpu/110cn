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
    // These are seeking objectives. Their only progress is the material delivered by the
    // member's existing settlement batch, never a second quest increment or a party-wide flag.
    internal static uint QuestMaterial(ILocalQuestCatalog? quests, LocalAccountSnapshot account,
        LocalAssetsSnapshot? assets, uint dungeon, bool qualified)
    {
        if (!qualified || quests is null || account.Selected is not { } character || assets is null
            || assets.Owner != account.OwnerGuid || assets.Epoch != account.Epoch || assets.CharacterId != character.Id)
            return 0;
        uint item = dungeon switch
        {
            100003180 => 10338758u,
            100003185 => 10338759u,
            100003190 => 10338760u,
            100003195 => 10338761u,
            100003200 => 10338762u,
            100003433 => 10350713u,
            _ => 0u
        };
        ushort id = dungeon == 100003433 ? (ushort)22481 : (ushort)21099;
        var state = character.Gameplay.Quests;
        if (item == 0 || !state.Active.TryGetValue(id, out var active) || state.Cleared.GetValueOrDefault(id) != 0
            || quests.Get(id) is not { Client110Verified: true, Kind: LocalQuestKind.Seeking, UnsupportedReason: null } quest
            || active.ObjectiveHash != quest.Hash || active.Remaining.IsDefault || active.Remaining.Length != 1
            || active.Receipts is null || quest.Materials.IsDefaultOrEmpty)
            return 0;
        long required = quest.Materials.Where(row => row.Template == item).Sum(row => (long)row.Count);
        long owned = LocalItemRules.All(assets).Where(row => row.Location == 0 && row.Template.TemplateId == item)
            .Sum(row => (long)row.Count);
        return owned < required ? item : 0;
    }

    private static void AppendQuestMaterial(RuntimeState runtime, LegionPartyMemberContext member, uint dungeon,
        bool qualified, ImmutableArray<(uint, uint)>.Builder items, ref ImmutableArray<LocalClient110OptionLevelRule?> rules)
    {
        uint item = QuestMaterial(runtime.Quests, member.Account, member.Context.Session.Snapshot.Get<LocalAssetsSnapshot>(), dungeon, qualified);
        if (item == 0) return;
        items.Add((item, 1u));
        if (!rules.IsDefault) rules = rules.Add(null);
    }

    private sealed partial class PassThroughSyncWrapper
    {
        private static int NextPendingPhase(int cleared, int[] statuses, short[]? order = null)
        {
            int count = order is null ? statuses.Length : 3;
            for (int offset = 1; offset <= count; offset++)
            {
                int phase = (cleared + offset) % count;
                int boss = order is not null && (uint)order[phase] < (uint)statuses.Length ? order[phase] : phase;
                if (statuses[boss] < 2)
                    return phase;
            }
            throw new InvalidOperationException("Completed legion has no pending phase");
        }

        // 同队成员可能在持久化期间也上报通关。清单按稳定键去重，进度和通知只由原局发布一次。
        private static bool TryPublishSettlementLocked(CharacterContentState state, Guid key, Guid runId, long week)
        {
            if (state.WeekKey != week || (key != Guid.Empty && state.LastSettledRunId == key)
                || (state.ActivePartyRunToken != Guid.Empty && state.ActivePartyRunToken != key))
                return false;
            if (state.UnconfirmedRewards is { } batch && batch.Key == key && batch.RunId == runId)
                state.UnconfirmedRewards = null;
            state.LastSettledRunId = key;
            state.LastSettledDungeonRunId = runId;
            return true;
        }

        private async ValueTask HandleManagedDungeonClearedAsync(
            RouteContext context,
            ushort sequence,
            uint dungeonId,
            LocalDungeonState run,
            LegionPartyScope scope,
            CancellationToken token,
            CombatDelivery? combat = null)
        {
            var notify = await PrepareManagedClearAsync(context, sequence, dungeonId, run, scope, token);
            if (combat is not null)
                await combat.SendAsync();
            if (notify is not null)
                await notify();
        }

        // Keep the original draw and stage for presentation. A failed write must not
        // publish the last kill, and a failed send must not discard the saved rewards.
        private async ValueTask<Func<ValueTask>?> PrepareManagedClearAsync(
            RouteContext context,
            ushort sequence,
            uint dungeonId,
            LocalDungeonState run,
            LegionPartyScope scope,
            CancellationToken token)
        {
            if (scope.IsMultiMemberParty)
            {
                var participants = scope.OnlineMembers.Where(member =>
                    member.Context.Session.Snapshot.Get<LocalDungeonState>() is
                        { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready, Definition: { } definition } current
                    && run.RunId != Guid.Empty && current.RunId == run.RunId && definition.Id == dungeonId
                    && scope.CanDeliver(member)).ToList();
                if (!participants.Any(member => member.Context.Session == context.Session))
                    return null;
                scope = scope with { OnlineMembers = participants };
            }
            var state = scope.AuthoritativeState;
            var settledAt = runtime.Clock();
            Guid settleKey;
            FrozenRewardBatch? replay;
            lock (state.SyncRoot)
            {
                replay = state.UnconfirmedRewards;
                settleKey = state.ActivePartyRunToken != Guid.Empty ? state.ActivePartyRunToken
                    : replay is not null && replay.RunId == run.RunId ? replay.Key : run.RunId;
                if ((settleKey != Guid.Empty && state.LastSettledRunId == settleKey)
                    || (run.RunId != Guid.Empty && state.LastSettledDungeonRunId == run.RunId))
                    return null;
                if (replay is not null && replay.RunId == run.RunId && replay.Key != settleKey)
                    return null;
                if (replay is null || replay.RunId != run.RunId || replay.Week == state.WeekKey)
                    replay = null;
            }

            // 跨周已重置作战卡和阶段。只确认原局首次冻结的清单，不用新周的作战规则重抽或记次。
            if (replay is not null && runtime.PendingMail is not null)
            {
                await replay.SaveAsync(runtime, state, token);
                RememberPartyClear(scope, run.RunId);
                lock (state.SyncRoot)
                {
                    if (ReferenceEquals(state.UnconfirmedRewards, replay))
                        TryPublishSettlementLocked(state, replay.Key, replay.RunId, state.WeekKey);
                }
                await context.RecordResultAsync("Client110LegionPreviousWeekRewardConfirmed", $"dungeon={dungeonId}");
                return null;
            }
            if (runtime.StrictGates)
                foreach (var member in scope.OnlineMembers)
                    await RestoreWeeklyRewardsAsync(runtime, member.Context, member.Account, member.Character, member.OwnState, token);
            var rewards = new List<PlannedReward>(scope.OnlineMembers.Count);
            ulong clearMs = run.ClearElapsedMilliseconds > 0 ? run.ClearElapsedMilliseconds : 60_000ul;

            if (runtime.Catalog.Ispins.IsLegionDungeon(dungeonId))
            {
                Client110IspinsOperationTier tier;
                int clearedPhase;
                bool allFourCleared;
                uint runSeq;
                long weekKey;

                lock (state.SyncRoot)
                {
                    if (state.LastSettledRunId == settleKey && settleKey != Guid.Empty)
                        return null;

                    clearedPhase = runtime.Catalog.Ispins.TryGetDragonByDungeon(dungeonId, out var dragon)
                        ? dragon.DragonIndex
                        : Math.Clamp(state.IspinsPhaseIndex, 0, 3);

                    tier = runtime.Catalog.Ispins.TryGetOperationTier(state.IspinsSelectedOper, out var found)
                        ? found
                        : runtime.Catalog.Ispins.OperationTiers[0];
                    runSeq = state.IspinsRunCounter + 1;
                    weekKey = state.WeekKey;
                }

                // 严格对齐 PVF stolenlandispins.etc + legionsystem.etc (10332470 / 10334098 / 10334659 / 10332483)：
                // 1阶: 分裂龙息60(40+20) + 金绿25 + 炉岩核100；2阶: 分裂54(34+20) + 融合6 + 金绿37 + 炉岩核100；3阶: 分裂48(28+20) + 融合12 + 金绿50 + 炉岩核100
                // 装备(原版×3): 1/2阶 0史诗 + 3.75%(1.25%×3)贴膜；3阶 60%(20%×3)定制史诗 + 3.75%贴膜；全通仅勇者光迹，无保底贴膜
                uint splitBreathCount = tier.TierIndex switch { >= 2 => 48u, 1 => 54u, _ => 60u };
                uint fusedBreathCount = tier.TierIndex switch { >= 2 => 12u, 1 => 6u, _ => 0u };
                uint berylCount = tier.TierIndex switch { >= 2 => 50u, 1 => 37u, _ => 25u };
                int bonusCustomChance = tier.TierIndex >= 2 ? 6_000 : 0;
                string ispinsRunToken = settleKey != Guid.Empty ? settleKey.ToString("N") : runSeq.ToString();

                var basicLists = new List<Client110LegionRewardItem>?[4];
                var additionalLists = new List<Client110LegionRewardItem>?[4];
                byte[] noRewardFlags = [1, 1, 1, 1];
                bool[] goldCardFlags = new bool[4];

                foreach (var member in scope.OnlineMembers)
                {
                    int slot = Math.Clamp((int)member.Slot, 0, 3);
                    noRewardFlags[slot] = 0;

                    string memberSeed = $"ispins:{weekKey}:{clearedPhase}:{runSeq}:{ispinsRunToken}:{member.Account.Account}:{member.Character.Id}";
                    var grantItems = ImmutableArray.CreateBuilder<(uint, uint)>();
                    ImmutableArray<LocalClient110OptionLevelRule?> rules = default;
                    if (runtime.ClearRewards is { } catalog)
                    {
                        int step = 0;
                        var cards = catalog.Draw(Client110ClearContent.Ispins, tier.TierIndex, member.Character.Job,
                            member.Character.Gameplay.Progression.GrowType, bound => DeterministicDraw(memberSeed, step++, bound));
                        grantItems.AddRange(cards.Select(c => (c.Id, (uint)c.Count)));
                        rules = cards.Select(c => c.Rule).ToImmutableArray();
                        (basicLists[slot], additionalLists[slot], goldCardFlags[slot]) = BuildCardDisplay(cards, runtime.ItemTemplates);
                    }
                    else
                    {
                        var (basicEquips, additionalEquips) = RollLegionStageEquipments(
                            runtime.Catalog.EquipmentRewards,
                            runtime.Catalog.EquipmentRewards.IspinsFusions,
                            memberSeed,
                            guaranteedEpics: 0,
                            bonusCustomChancePer10000: bonusCustomChance,
                            fusionChancePer10000: 375,
                            includeGuaranteedFusion: false);

                        var memberBasic = new List<Client110LegionRewardItem>();
                        var memberAdditional = new List<Client110LegionRewardItem>();


                        void AddBasic(uint id, uint cnt)
                        {
                            if (id == 0 || cnt == 0) return;
                            grantItems.Add((id, cnt));
                            memberBasic.Add(new(id, cnt));
                        }
                        void AddAdditional(uint id, uint cnt, ushort goldFlag = 0)
                        {
                            if (id == 0 || cnt == 0) return;
                            grantItems.Add((id, cnt));
                            memberAdditional.Add(new(id, cnt, Field0C: goldFlag));
                        }

                        // 基础材料写入 N2260 独立槽位 {0,1,6,10}（最多 4 项，避免踩入 {2..5,7..9} 合并槽被覆盖）
                        AddBasic(ItemIspinsSplitBreath, splitBreathCount);
                        if (fusedBreathCount > 0) AddBasic(ItemIspinsFusedBreath, fusedBreathCount);
                        AddBasic(ItemBeryl, berylCount);
                        AddBasic(ItemFlawlessCore, 100u);

                        // 勇者光迹一关一个（全通 4 龙共 4 个）+ 定制史诗/融合贴膜放入 N2261 独立槽位并触发金牌(Field0C=1)
                        AddAdditional(runtime.Catalog.Ispins.TotalRewardItemId, 1u);
                        bool gotGoldItem = false;
                        foreach (uint equipId in basicEquips)
                        {
                            AddAdditional(equipId, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        foreach (uint equipId in additionalEquips)
                        {
                            AddAdditional(equipId, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        goldCardFlags[slot] = gotGoldItem;

                        basicLists[slot] = memberBasic;
                        additionalLists[slot] = memberAdditional;
                    }

                    string deliveryKey = $"ispins:{weekKey}:{clearedPhase}:{ispinsRunToken}:{member.Account.Account}:{member.Character.Id}";
                    lock (member.OwnState.SyncRoot)
                    {
                        var usage = member.OwnState.IspinsPhaseRewardUsed;
                        if (runtime.StrictGates && usage[clearedPhase] >= runtime.Catalog.Ispins.WeeklyPhaseRewardLimit
                            && !member.OwnState.IssuedWeeklyRewards.Contains(deliveryKey))
                        {
                            noRewardFlags[slot] = 1;
                            basicLists[slot] = additionalLists[slot] = null;
                            goldCardFlags[slot] = false;
                            continue;
                        }
                        rewards.Add(new(member, new Client110LegionRewardGrant(
                            DeliveryKey: deliveryKey,
                            ContentCode: "ispins",
                            MailSender: "失落之地：伊斯大陆",
                            MailTitle: "伊斯大陆作战通关奖励",
                            MailBody: $"已完成伊斯大陆阶段 {clearedPhase + 1} 作战，请查收通关奖励。",
                            Items: grantItems.ToImmutable()) { FlipRules = rules }, usage, clearedPhase));
                    }
                }

                await PersistRewardBatchAsync(rewards, runtime, state, settleKey, run.RunId, weekKey, settledAt, token);
                lock (state.SyncRoot)
                {
                    if (!TryPublishSettlementLocked(state, settleKey, run.RunId, weekKey))
                        return null;
                    state.IspinsRunCounter = runSeq;
                    state.IspinsDragonStates[clearedPhase] = 2;
                    allFourCleared = state.IspinsDragonStates.All(s => s >= 2);
                    if (allFourCleared)
                    {
                        state.IspinsState = LegionContentStateFinished;
                        state.IspinsSubState = 0;
                        state.IspinsOperPromptArmed = false;
                        state.IspinsOperSelectDeadlineUnix = 0;
                        state.IspinsOperPromptDeliveredSessions.Clear();
                    }
                    else
                    {
                        state.IspinsPhaseIndex = NextPendingPhase(clearedPhase, state.IspinsDragonStates);
                        state.IspinsDragonStates[state.IspinsPhaseIndex] = 1;
                        state.IspinsSelectedOper = -1;
                        state.IspinsSelectedCardId = -1;
                        state.IspinsState = LegionContentStateWaitOperSelect;
                        state.IspinsOperPromptArmed = true;
                        state.IspinsOperSelectDeadlineUnix = 0;
                        state.IspinsOperPromptDeliveredSessions.Clear();
                        state.RollIspinsOperCards();
                    }
                }
                PublishRewards(rewards, runtime, weekKey, scope, run.RunId);

                FinalizeLegionPopupMatrices(
                    basicLists,
                    additionalLists,
                    extraHasSeparatorHeader: true,
                    goldCardFlags,
                    out var basicMatrix,
                    out var additionalMatrix,
                    out bool anyAdditional);

                byte[] n2260 = Client110LegionPreBakalPackets.Notice2260(basicMatrix, clearMs, noRewardFlags);
                byte[] n2261 = Client110LegionPreBakalPackets.Notice2261(anyAdditional, additionalMatrix, noRewardFlags);
                lock (state.SyncRoot)
                {
                    state.LastClearNoticeRunId = settleKey;
                    state.LastBasicRewardNotice = n2260;
                    state.LastAdditionalRewardNotice = n2261;
                    state.LastCloisterOperRewardNotice = null;
                }

                return async () =>
                {
                    await BroadcastNoticesToPartyAsync(scope, context, sequence,
                    [
                        (Client110LegionPreBakalPackets.LegionBasicClearRewardNoticeOpcode, n2260),
                        (Client110LegionPreBakalPackets.LegionAdditionalClearRewardNoticeOpcode, n2261)
                    ], token);
                    await BroadcastLegionPanelsAsync(scope, context, sequence, runtime.Catalog.Ispins.ChannelType, runtime, token);
                    if (allFourCleared)
                        await NotifyContentClearedToPartyAsync(scope, sequence, runtime.Catalog.Ispins.RewardDungeonId, settleKey, 40, token);
                    await context.RecordResultAsync("Client110IspinsCleared", $"dungeon={dungeonId}; phase={clearedPhase}; allCleared={allFourCleared}; members={scope.OnlineMembers.Count}");
                };
            }

            if (runtime.Catalog.DimensionCloister.IsCloisterDungeon(dungeonId))
            {
                Client110CloisterOperationTier tier;
                int clearedBoss;
                int clearedPhase;
                bool allThreeCleared;
                uint runSeq;
                long weekKey;

                lock (state.SyncRoot)
                {
                    if (state.LastSettledRunId == settleKey && settleKey != Guid.Empty)
                        return null;

                    clearedPhase = Math.Clamp(state.CloisterPhaseIndex, 0, 2);
                    if (runtime.Catalog.DimensionCloister.TryGetBossByDungeon(dungeonId, out var boss))
                    {
                        clearedBoss = boss.BossIndex;
                        for (int i = 0; i < 3; i++)
                        {
                            if (state.CloisterWeeklyBossOrder[i] == boss.BossIndex)
                            {
                                clearedPhase = i;
                                break;
                            }
                        }
                    }
                    else
                    {
                        short fallbackBoss = state.CloisterWeeklyBossOrder[clearedPhase];
                        if (fallbackBoss is < 0 or >= 5)
                            fallbackBoss = (short)clearedPhase;
                        clearedBoss = fallbackBoss;
                    }

                    tier = runtime.Catalog.DimensionCloister.TryGetOperationTier(state.CloisterSelectedOper, out var found)
                        ? found
                        : runtime.Catalog.DimensionCloister.OperationTiers[0];
                    runSeq = state.CloisterRunCounter + 1;
                    weekKey = state.WeekKey;
                }

                // 严格对齐 PVF myresdimensioncloister.etc + legionsystem.etc (10338472 / 10338477..10338493)
                uint hazyCount = tier.TierIndex switch { >= 2 => 48u, 1 => 54u, _ => 60u };
                uint radiantCount = tier.TierIndex switch { >= 2 => 12u, 1 => 6u, _ => 0u };
                uint berylCount = tier.TierIndex switch { >= 3 => 116u, 2 => 67u, 1 => 50u, _ => 33u };
                int bonusCustomChance = tier.TierIndex >= 2 ? 6_000 : 0;
                string cloisterRunToken = settleKey != Guid.Empty ? settleKey.ToString("N") : runSeq.ToString();

                var basicLists = new List<Client110LegionRewardItem>?[4];
                var operLists = new List<Client110LegionRewardItem>?[4];
                byte[] noRewardFlags = [1, 1, 1, 1];
                bool[] goldCardFlags = new bool[4];

                foreach (var member in scope.OnlineMembers)
                {
                    int slot = Math.Clamp((int)member.Slot, 0, 3);
                    noRewardFlags[slot] = 0;

                    string memberSeed = $"cloister:{weekKey}:{clearedPhase}:{runSeq}:{cloisterRunToken}:{member.Account.Account}:{member.Character.Id}";
                    var grantItems = ImmutableArray.CreateBuilder<(uint, uint)>();
                    ImmutableArray<LocalClient110OptionLevelRule?> rules = default;
                    if (runtime.ClearRewards is { } catalog)
                    {
                        int step = 0;
                        var cards = catalog.Draw(Client110ClearContent.Cloister, tier.TierIndex, member.Character.Job,
                            member.Character.Gameplay.Progression.GrowType, bound => DeterministicDraw(memberSeed, step++, bound));
                        grantItems.AddRange(cards.Select(c => (c.Id, (uint)c.Count)));
                        rules = cards.Select(c => c.Rule).ToImmutableArray();
                        (basicLists[slot], operLists[slot], goldCardFlags[slot]) = BuildCardDisplay(cards, runtime.ItemTemplates);
                    }
                    else
                    {
                        var (basicEquips, additionalEquips) = RollLegionStageEquipments(
                            runtime.Catalog.EquipmentRewards,
                            runtime.Catalog.EquipmentRewards.CloisterFusions,
                            memberSeed,
                            guaranteedEpics: 0,
                            bonusCustomChancePer10000: bonusCustomChance,
                            fusionChancePer10000: 500,
                            includeGuaranteedFusion: false);

                        var memberBasic = new List<Client110LegionRewardItem>();
                        var memberOper = new List<Client110LegionRewardItem>();


                        void AddBasic(uint id, uint cnt)
                        {
                            if (id == 0 || cnt == 0) return;
                            grantItems.Add((id, cnt));
                            memberBasic.Add(new(id, cnt));
                        }
                        void AddOper(uint id, uint cnt, ushort goldFlag = 0)
                        {
                            if (id == 0 || cnt == 0) return;
                            grantItems.Add((id, cnt));
                            memberOper.Add(new(id, cnt, Field0C: goldFlag));
                        }

                        // 基础材料写入 N2260 独立槽位 {0,1,6,10}（最多 4 项）；勇者光迹(一关一个)与高价值装备/晶体/贴膜写入 N2324
                        AddBasic(ItemCloisterHazyFragment, hazyCount);
                        if (radiantCount > 0)
                            AddBasic(ItemCloisterRadiantFragment, radiantCount);
                        AddBasic(ItemBeryl, berylCount);
                        AddBasic(ItemFlawlessCore, 200u);

                        AddOper(ItemCloisterValorTrace, 1u);
                        bool gotGoldItem = false;
                        if (tier.IsTranscendence && DeterministicDraw($"{memberSeed}:cube", 0, 10_000u) < 7_500u)
                        {
                            AddOper(ItemWarpedCube, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        foreach (uint equipId in basicEquips)
                        {
                            AddOper(equipId, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        foreach (uint equipId in additionalEquips)
                        {
                            AddOper(equipId, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        goldCardFlags[slot] = gotGoldItem;

                        basicLists[slot] = memberBasic;
                        operLists[slot] = memberOper;
                    }

                    string deliveryKey = $"cloister:{weekKey}:{clearedPhase}:{cloisterRunToken}:{member.Account.Account}:{member.Character.Id}";
                    lock (member.OwnState.SyncRoot)
                    {
                        var usage = member.OwnState.CloisterPhaseRewardUsed;
                        if (runtime.StrictGates && usage[clearedPhase] >= runtime.Catalog.DimensionCloister.WeeklyPhaseRewardLimit
                            && !member.OwnState.IssuedWeeklyRewards.Contains(deliveryKey))
                        {
                            noRewardFlags[slot] = 1;
                            basicLists[slot] = operLists[slot] = null;
                            goldCardFlags[slot] = false;
                            continue;
                        }
                        AppendQuestMaterial(runtime, member, dungeonId, tier.IsTranscendence, grantItems, ref rules);
                        rewards.Add(new(member, new Client110LegionRewardGrant(
                            DeliveryKey: deliveryKey,
                            ContentCode: "dimension_cloister",
                            MailSender: "大魔法师的次元回廊",
                            MailTitle: tier.IsTranscendence ? "次元回廊超越难度通关奖励" : "次元回廊通关奖励",
                            MailBody: $"已完成大魔法师的次元回廊阶段 {clearedPhase + 1}（{tier.Name}），请查收奖励。",
                            Items: grantItems.ToImmutable()) { FlipRules = rules }, usage, clearedPhase));
                    }
                }

                await PersistRewardBatchAsync(rewards, runtime, state, settleKey, run.RunId, weekKey, settledAt, token);
                lock (state.SyncRoot)
                {
                    if (!TryPublishSettlementLocked(state, settleKey, run.RunId, weekKey))
                        return null;
                    state.CloisterRunCounter = runSeq;
                    state.CloisterBossStates[clearedBoss] = 2;
                    allThreeCleared = state.AreAllCloisterBossesCleared();
                    if (allThreeCleared)
                    {
                        state.CloisterState = LegionContentStateFinished;
                        state.CloisterSubState = 0;
                        state.CloisterOperPromptArmed = false;
                        state.CloisterOperSelectDeadlineUnix = 0;
                        state.CloisterOperPromptDeliveredSessions.Clear();
                    }
                    else
                    {
                        state.CloisterPhaseIndex = NextPendingPhase(clearedPhase, state.CloisterBossStates, state.CloisterWeeklyBossOrder);
                        short nextBoss = state.CloisterWeeklyBossOrder[state.CloisterPhaseIndex];
                        if (nextBoss is >= 0 and < 5)
                            state.CloisterBossStates[nextBoss] = 1;
                        state.CloisterSelectedOper = -1;
                        state.CloisterSelectedCardId = -1;
                        state.CloisterState = LegionContentStateWaitOperSelect;
                        state.CloisterOperPromptArmed = true;
                        state.CloisterOperSelectDeadlineUnix = 0;
                        state.CloisterOperPromptDeliveredSessions.Clear();
                        state.RollCloisterOperCards();
                    }
                }
                PublishRewards(rewards, runtime, weekKey, scope, run.RunId);

                FinalizeLegionPopupMatrices(
                    basicLists,
                    operLists,
                    extraHasSeparatorHeader: false,
                    goldCardFlags,
                    out var basicMatrix,
                    out var operMatrix,
                    out bool anyOper);

                byte[] n2260 = Client110LegionPreBakalPackets.Notice2260(basicMatrix, clearMs, noRewardFlags);
                byte[] n2324 = Client110LegionPreBakalPackets.Notice2324(anyOper, operMatrix, noRewardFlags);
                lock (state.SyncRoot)
                {
                    state.LastClearNoticeRunId = settleKey;
                    state.LastBasicRewardNotice = n2260;
                    state.LastAdditionalRewardNotice = null;
                    state.LastCloisterOperRewardNotice = n2324;
                }

                return async () =>
                {
                    await BroadcastNoticesToPartyAsync(scope, context, sequence,
                    [
                        (Client110LegionPreBakalPackets.LegionBasicClearRewardNoticeOpcode, n2260),
                        (Client110LegionPreBakalPackets.DimensionCloisterOperationRewardNoticeOpcode, n2324)
                    ], token);
                    await BroadcastLegionPanelsAsync(scope, context, sequence, runtime.Catalog.DimensionCloister.ChannelType, runtime, token);
                    if (allThreeCleared)
                        await NotifyContentClearedToPartyAsync(scope, sequence, runtime.Catalog.DimensionCloister.RewardDungeonId, settleKey, 40, token);
                    await context.RecordResultAsync("Client110CloisterCleared", $"dungeon={dungeonId}; phase={clearedPhase}; tier={tier.Code}; members={scope.OnlineMembers.Count}");
                };
            }

            if (runtime.Catalog.DuskyIsland.IsDuskyDungeon(dungeonId))
            {
                Client110DuskyOperationTier tier;
                int clearedPhase;
                bool allThreeCleared;
                uint runSeq;
                long weekKey;

                lock (state.SyncRoot)
                {
                    if (state.LastSettledRunId == settleKey && settleKey != Guid.Empty)
                        return null;

                    clearedPhase = runtime.Catalog.DuskyIsland.TryGetBossByDungeon(dungeonId, out var boss)
                        ? boss.BossIndex
                        : Math.Clamp(state.DuskyPhaseIndex, 0, 2);

                    tier = runtime.Catalog.DuskyIsland.TryGetOperationTier(state.DuskySelectedOper, out var found)
                        ? found
                        : runtime.Catalog.DuskyIsland.OperationTiers[0];
                    allThreeCleared = state.DuskyBossStates.Where((_, i) => i != clearedPhase).All(s => s >= 2);
                    runSeq = state.DuskyRunCounter + 1;
                    weekKey = state.WeekKey;
                }

                uint settledAura = tier.TierIndex switch { >= 3 => 29u, 2 => 35u, 1 => 37u, _ => 39u };
                uint floatingAura = tier.TierIndex switch { >= 3 => 10u, 2 => 4u, 1 => 2u, _ => 0u };
                uint berylCount = tier.TierIndex switch { >= 3 => 266u, 2 => 167u, 1 => 150u, _ => 134u };
                uint coreCount = tier.TierIndex switch { >= 3 => 366u, 2 => 267u, 1 => 250u, _ => 234u };
                int guaranteedEpics = tier.IsLiberation ? 2 : 1;
                int bonusCustomChance = tier.TierIndex switch { >= 3 => 0, 2 => 10_000, 1 => 6_000, _ => 0 };
                int fusionChance = tier.TierIndex switch { >= 3 => 0, 2 => 1_500, 1 => 300, _ => 0 };
                string duskyRunToken = settleKey != Guid.Empty ? settleKey.ToString("N") : runSeq.ToString();

                var basicLists = new List<Client110LegionRewardItem>?[4];
                var additionalLists = new List<Client110LegionRewardItem>?[4];
                byte[] noRewardFlags = [1, 1, 1, 1];
                bool[] goldCardFlags = new bool[4];

                foreach (var member in scope.OnlineMembers)
                {
                    int slot = Math.Clamp((int)member.Slot, 0, 3);
                    noRewardFlags[slot] = 0;

                    string memberSeed = $"dusky:{weekKey}:{clearedPhase}:{runSeq}:{duskyRunToken}:{member.Account.Account}:{member.Character.Id}";
                    var grantItems = ImmutableArray.CreateBuilder<(uint, uint)>();
                    ImmutableArray<LocalClient110OptionLevelRule?> rules = default;
                    if (runtime.ClearRewards is { } catalog)
                    {
                        int step = 0;
                        var cards = catalog.Draw(Client110ClearContent.Dusky, tier.TierIndex, member.Character.Job,
                            member.Character.Gameplay.Progression.GrowType, bound => DeterministicDraw(memberSeed, step++, bound));
                        grantItems.AddRange(cards.Select(c => (c.Id, (uint)c.Count)));
                        rules = cards.Select(c => c.Rule).ToImmutableArray();
                        (basicLists[slot], additionalLists[slot], goldCardFlags[slot]) = BuildCardDisplay(cards, runtime.ItemTemplates);
                    }
                    else
                    {
                        var (basicEquips, additionalEquips) = RollLegionStageEquipments(
                            runtime.Catalog.EquipmentRewards,
                            runtime.Catalog.EquipmentRewards.DuskyFusions,
                            memberSeed,
                            guaranteedEpics: guaranteedEpics,
                            bonusCustomChancePer10000: bonusCustomChance,
                            fusionChancePer10000: fusionChance,
                            customSharePer10000: tier.IsLiberation ? 6_000 : 3_000,
                            forceFirstCustomEpic: tier.IsLiberation,
                            includeGuaranteedFusion: tier.IsLiberation);

                        var memberBasic = new List<Client110LegionRewardItem>();
                        var memberAdditional = new List<Client110LegionRewardItem>();


                        void AddBasic(uint id, uint cnt)
                        {
                            if (id == 0 || cnt == 0) return;
                            grantItems.Add((id, cnt));
                            memberBasic.Add(new(id, cnt));
                        }
                        void AddAdditional(uint id, uint cnt, ushort goldFlag = 0)
                        {
                            if (id == 0 || cnt == 0) return;
                            grantItems.Add((id, cnt));
                            memberAdditional.Add(new(id, cnt, Field0C: goldFlag));
                        }

                        // 基础材料写入 N2260 独立槽位 {0,1,6,10}（按核心材料优先排序，若溢出则低价值材料让位给装备/贴膜/光迹，邮件仍 100% 全额发放）
                        AddBasic(ItemDuskySettledAura, settledAura);
                        if (floatingAura > 0) AddBasic(ItemDuskyFloatingAura, floatingAura);
                        AddBasic(ItemBeryl, berylCount);
                        AddBasic(ItemFlawlessCore, coreCount);
                        AddBasic(ItemDimFloatingStone, 10u);

                        // 勇者光迹一关一个（全通 3 关共 3 个）+ 装备/定制/贴膜/制胜者奖章放入 N2261 独立槽位
                        AddAdditional(runtime.Catalog.DuskyIsland.TotalRewardItemId, 1u);
                        bool gotGoldItem = false;
                        if (allThreeCleared && tier.IsLiberation)
                        {
                            AddAdditional(ItemDuskyVictorMedal, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        foreach (uint equipId in basicEquips)
                        {
                            bool isHighValue = runtime.Catalog.EquipmentRewards.CustomEpics.Contains(equipId)
                                || runtime.Catalog.EquipmentRewards.DuskyFusions.Contains(equipId)
                                || tier.IsLiberation;
                            AddAdditional(equipId, 1u, goldFlag: isHighValue ? (ushort)1 : (ushort)0);
                            if (isHighValue)
                                gotGoldItem = true;
                        }
                        foreach (uint equipId in additionalEquips)
                        {
                            AddAdditional(equipId, 1u, goldFlag: 1);
                            gotGoldItem = true;
                        }
                        goldCardFlags[slot] = gotGoldItem;

                        basicLists[slot] = memberBasic;
                        additionalLists[slot] = memberAdditional;
                    }

                    string deliveryKey = $"dusky:{weekKey}:{clearedPhase}:{duskyRunToken}:{member.Account.Account}:{member.Character.Id}";
                    lock (member.OwnState.SyncRoot)
                    {
                        var usage = member.OwnState.DuskyPhaseRewardUsed;
                        if (runtime.StrictGates && usage[clearedPhase] >= runtime.Catalog.DuskyIsland.WeeklyPhaseRewardLimit
                            && !member.OwnState.IssuedWeeklyRewards.Contains(deliveryKey))
                        {
                            noRewardFlags[slot] = 1;
                            basicLists[slot] = additionalLists[slot] = null;
                            goldCardFlags[slot] = false;
                            continue;
                        }
                        AppendQuestMaterial(runtime, member, dungeonId, tier.IsLiberation && allThreeCleared, grantItems, ref rules);
                        rewards.Add(new(member, new Client110LegionRewardGrant(
                            DeliveryKey: deliveryKey,
                            ContentCode: "dusky_island",
                            MailSender: "幽暗岛",
                            MailTitle: tier.IsLiberation ? "幽暗岛因果毁灭通关奖励" : "幽暗岛作战通关奖励",
                            MailBody: $"已完成幽暗岛阶段 {clearedPhase + 1}（{tier.Name}），请查收奖励。",
                            Items: grantItems.ToImmutable()) { FlipRules = rules }, usage, clearedPhase));
                    }
                }

                await PersistRewardBatchAsync(rewards, runtime, state, settleKey, run.RunId, weekKey, settledAt, token);
                lock (state.SyncRoot)
                {
                    if (!TryPublishSettlementLocked(state, settleKey, run.RunId, weekKey))
                        return null;
                    state.DuskyRunCounter = runSeq;
                    state.DuskyBossStates[clearedPhase] = 2;
                    if (allThreeCleared)
                    {
                        state.DuskyState = LegionContentStateFinished;
                        state.DuskySubState = 0;
                        state.DuskyOperPromptArmed = false;
                        state.DuskyOperSelectDeadlineUnix = 0;
                        state.DuskyOperPromptDeliveredSessions.Clear();
                    }
                    else
                    {
                        state.DuskyPhaseIndex = NextPendingPhase(clearedPhase, state.DuskyBossStates);
                        state.DuskyBossStates[state.DuskyPhaseIndex] = 1;
                        state.DuskyStageSelectedCards[state.DuskyPhaseIndex] = default;
                        state.DuskySelectedOper = -1;
                        state.DuskySelectedCardId = -1;
                        state.DuskyState = LegionContentStateWaitOperSelect;
                        state.DuskyOperPromptArmed = true;
                        state.DuskyOperSelectDeadlineUnix = 0;
                        state.DuskyOperPromptDeliveredSessions.Clear();
                        state.RollDuskyOperCards(state.DuskyPhaseIndex);
                    }
                }
                PublishRewards(rewards, runtime, weekKey, scope, run.RunId);

                FinalizeLegionPopupMatrices(
                    basicLists,
                    additionalLists,
                    extraHasSeparatorHeader: true,
                    goldCardFlags,
                    out var basicMatrix,
                    out var additionalMatrix,
                    out bool anyAdditional);

                byte[] n2260 = Client110LegionPreBakalPackets.Notice2260(basicMatrix, clearMs, noRewardFlags);
                byte[] n2261 = Client110LegionPreBakalPackets.Notice2261(anyAdditional, additionalMatrix, noRewardFlags);
                lock (state.SyncRoot)
                {
                    state.LastClearNoticeRunId = settleKey;
                    state.LastBasicRewardNotice = n2260;
                    state.LastAdditionalRewardNotice = n2261;
                    state.LastCloisterOperRewardNotice = null;
                }

                return async () =>
                {
                    await BroadcastNoticesToPartyAsync(scope, context, sequence,
                    [
                        (Client110LegionPreBakalPackets.LegionBasicClearRewardNoticeOpcode, n2260),
                        (Client110LegionPreBakalPackets.LegionAdditionalClearRewardNoticeOpcode, n2261)
                    ], token);
                    await BroadcastLegionPanelsAsync(scope, context, sequence, runtime.Catalog.DuskyIsland.ChannelType, runtime, token);
                    if (allThreeCleared)
                        await CreditDumplingPartyAsync(scope, settleKey, 40, token);
                    await context.RecordResultAsync("Client110DuskyCleared", $"dungeon={dungeonId}; phase={clearedPhase}; allCleared={allThreeCleared}; tier={tier.Code}; members={scope.OnlineMembers.Count}");
                };
            }

            if (dungeonId == runtime.Catalog.PreBakal.DungeonId)
            {
                bool grantClearReward = false;
                uint clearSec = (uint)Math.Max(1ul, clearMs / 1000ul);
                uint runSeq;
                long weekKey;

                lock (state.SyncRoot)
                {
                    if (state.LastSettledRunId == settleKey && settleKey != Guid.Empty)
                        return null;

                    runSeq = state.PreBakalRunCounter + 1;
                    weekKey = state.WeekKey;
                    // The managed clear resolves all three dragons. Personal participation is checked below.
                    grantClearReward = !state.PreBakalClearRewardSent
                        && state.PreBakalDragonStates.Length >= runtime.Catalog.PreBakal.MinimumDragonKillsForReward;
                }

                byte[]? n2292 = null;
                if (grantClearReward)
                {
                    string preBakalRunToken = settleKey != Guid.Empty ? settleKey.ToString("N") : runSeq.ToString();
                    var memberRewards = new List<Client110PreBakalMemberReward>(scope.OnlineMembers.Count);

                    foreach (var member in scope.OnlineMembers)
                    {
                        string memberKey = BuildPreBakalMemberKey(member.Account, member.Character);
                        int memberDragonKills;
                        bool hasKillHistory;
                        lock (state.SyncRoot)
                        {
                            memberDragonKills = state.PreBakalMemberDragonKills.GetValueOrDefault(memberKey);
                            hasKillHistory = state.PreBakalMemberDragonKills.Count > 0;
                        }

                        string deliveryKey = $"prebakal:{weekKey}:{preBakalRunToken}:{member.Account.Account}:{member.Character.Id}";
                        bool alreadyClaimedWeekly;
                        lock (member.OwnState.SyncRoot)
                        {
                            alreadyClaimedWeekly = member.OwnState.PreBakalWeeklyRewardClaimed
                                && !member.OwnState.IssuedWeeklyRewards.Contains(deliveryKey);
                        }

                        // 国服严格门禁：本周奖励已领（[max weekly reward count] 1）或个人未参与击杀 >= 2 条龙（[kill boss count for reward] 2）-> NoRewardFlag = 1 不发奖
                        bool ineligible = runtime.StrictGates
                            && (alreadyClaimedWeekly
                                || (hasKillHistory
                                    && memberDragonKills < runtime.Catalog.PreBakal.MinimumDragonKillsForReward));

                        if (ineligible)
                        {
                            memberRewards.Add(new Client110PreBakalMemberReward(
                                MemberSlotIndex: member.Slot,
                                NoRewardFlag: 1,
                                Categories: [null, null, null, null, null, null]));
                            continue;
                        }

                        string memberSeed = $"prebakal:{weekKey}:{runSeq}:{preBakalRunToken}:{member.Account.Account}:{member.Character.Id}";
                        var grantItems = ImmutableArray.CreateBuilder<(uint, uint)>();
                        ImmutableArray<LocalClient110OptionLevelRule?> rules = default;
                        if (runtime.ClearRewards is { } catalog)
                        {
                            int step = 0;
                            var cards = catalog.Draw(Client110ClearContent.PreBakal, 0, member.Character.Job,
                                member.Character.Gameplay.Progression.GrowType, bound => DeterministicDraw(memberSeed, step++, bound));
                            grantItems.AddRange(cards.Select(c => (c.Id, (uint)c.Count)));
                            rules = cards.Select(c => c.Rule).ToImmutableArray();
                        }
                        else
                        {
                            var preBakalEquips = RollPreBakalEquipments(runtime.Catalog.EquipmentRewards, memberSeed);

                            grantItems.Add((runtime.Catalog.PreBakal.ClearRewardBoxItemId, 88u));      // 爆龙王印章 x88 (约巴卡尔普通一半)
                            grantItems.Add((ItemBurningBakalSeal, 14u));                               // 燃烧的爆龙王印章 x14
                            grantItems.Add((runtime.Catalog.PreBakal.ClearRewardMaterialItemId, 33u)); // 龙之业火 x33
                            grantItems.Add((ItemBeryl, 100u));                                         // 金绿柱石 x100
                            foreach (uint equipId in preBakalEquips)
                                grantItems.Add((equipId, 1u));
                        }

                        rewards.Add(new(member, new Client110LegionRewardGrant(
                            DeliveryKey: deliveryKey,
                            ContentCode: "pre_bakal",
                            MailSender: "机械崛起：开战",
                            MailTitle: "机械崛起：开战通关奖励",
                            MailBody: "已成功讨伐三龙并完成机械崛起：开战，请查收通关奖励。",
                            Items: grantItems.ToImmutable()) { FlipRules = rules }));

                        var display = grantItems.Select(i => new Client110PreBakalRewardItem(i.Item1, i.Item2)).ToArray();
                        memberRewards.Add(new Client110PreBakalMemberReward(
                            MemberSlotIndex: member.Slot,
                            NoRewardFlag: 0,
                            Categories: [display.Take(4).ToArray(), display.Skip(4).ToArray(), null, null, null, null]));
                    }

                    n2292 = Client110LegionPreBakalPackets.Notice2292(clearSec, memberRewards);
                }

                await PersistRewardBatchAsync(rewards, runtime, state, settleKey, run.RunId, weekKey, settledAt, token);
                lock (state.SyncRoot)
                {
                    if (!TryPublishSettlementLocked(state, settleKey, run.RunId, weekKey))
                        return null;
                    state.PreBakalRunCounter = runSeq;
                    // 标记三龙全部击杀并清除三龙域（byte[0]=1），地域能量归零，进入胜利演出态 (state=3, subState=1)
                    state.SyncPreBakalProgressFromRun(run, runtime.Catalog.PreBakal);
                    for (int i = 0; i < 3; i++)
                    {
                        state.PreBakalDragonStates[i] = 2;
                        state.PreBakalDragonHp[i] = 0;
                        state.PreBakalLocalGauges[i] = 0;
                        state.MarkPreBakalDragonZoneCleared(i);
                    }

                    state.PreBakalState = PreBakalStateCleared;
                    state.PreBakalSubState = PreBakalSubStateVictory;
                    if (grantClearReward)
                    {
                        state.PreBakalClearRewardSent = true;
                        state.LastClearNoticeRunId = settleKey;
                        state.LastBasicRewardNotice = null;
                        state.LastAdditionalRewardNotice = null;
                        state.LastCloisterOperRewardNotice = null;
                        state.LastPreBakalRewardNotice = n2292;
                    }
                }

                PublishRewards(rewards, runtime, weekKey, scope, run.RunId);
                return async () =>
                {
                    await BroadcastPreBakalPanelsAsync(scope, context, sequence, runtime, token, includeCounts: true, clearRewardN2292: n2292);
                    await NotifyContentClearedToPartyAsync(scope, sequence, runtime.Catalog.PreBakal.DungeonId, settleKey, 60, token);
                    await context.RecordResultAsync("Client110PreBakalCleared", $"clearSec={clearSec}; rewarded={grantClearReward}; members={scope.OnlineMembers.Count}");
                };
            }
            return null;
        }

        private async ValueTask CreditDumplingPartyAsync(LegionPartyScope scope, Guid runId, int count, CancellationToken token)
        {
            if (runtime.Dumplings is not {} store || runId == Guid.Empty) return;
            foreach (var member in scope.OnlineMembers)
            {
                if (!member.Context.Session.Snapshot.Active) continue;
                try
                {
                    await store.CreditCompletionAsync(member.Account, $"managed:{runId:N}", count, token);
                }
                catch (Exception ex) when (ex is LocalEntryLeaseException or LocalEntryPersistenceException)
                {
                    await member.Context.RecordResultAsync("DumplingCreditDeferred", ex.GetType().Name);
                }
            }
        }

        private async ValueTask NotifyContentClearedToPartyAsync(
            LegionPartyScope scope,
            ushort sequence,
            uint clearedDungeonId, Guid runId, int count,
            CancellationToken token)
        {
            await CreditDumplingPartyAsync(scope, runId, count, token);
            var callback = runtime.OnContentCleared;
            if (callback is null || clearedDungeonId == 0u)
                return;

            foreach (var member in scope.OnlineMembers)
            {
                if (!member.Context.Session.Snapshot.Active)
                    continue;
                try
                {
                    await callback(member.Context, sequence, clearedDungeonId, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 单成员活动进度同步失败绝不能阻断军团/开战主结算流程
                }
            }
        }

        private static (List<Client110LegionRewardItem>, List<Client110LegionRewardItem>, bool) BuildCardDisplay(
            Client110FlipItem[] cards, ILocalItemTemplates? templates)
        {
            // 展示时合并重复材料，装备仍逐件保留，发奖始终使用完整抽取结果。
            var visible = cards.GroupBy(c => c.Id).SelectMany(group =>
                templates?.Get(group.Key) is { Kind: LocalItemKind.Stackable }
                    ? new[] { new Client110LegionRewardItem(group.Key, checked((uint)group.Sum(c => (long)c.Count))) }
                    : group.Select(c => new Client110LegionRewardItem(c.Id, c.Count, Field0C: c.Gold))).ToList();
            bool gold = cards.Any(c => c.Gold != 0);
            int split = Math.Min(4, visible.Count - (gold ? 1 : 0));
            return (visible.Take(split).ToList(), visible.Skip(split).ToList(), gold);
        }

        private static void FinalizeLegionPopupMatrices(
            List<Client110LegionRewardItem>?[] basicLists,
            List<Client110LegionRewardItem>?[] extraLists,
            bool extraHasSeparatorHeader,
            ReadOnlySpan<bool> goldCardFlags,
            out IReadOnlyList<Client110LegionRewardItem>?[] basicMatrix,
            out IReadOnlyList<Client110LegionRewardItem>?[] extraMatrix,
            out bool hasAnyExtra)
        {
            hasAnyExtra = false;
            for (int s = 0; s < 4; s++)
            {
                if (extraLists[s] is { Count: > 0 })
                {
                    hasAnyExtra = true;
                    break;
                }
            }

            basicMatrix = new IReadOnlyList<Client110LegionRewardItem>?[4];
            extraMatrix = new IReadOnlyList<Client110LegionRewardItem>?[4];
            int[] independentSlots = Client110LegionPreBakalPackets.BasicIndependentSlotIndices; // {0, 1, 6, 10}
            int maxExtraSlots = extraHasSeparatorHeader ? 10 : 5;

            for (int s = 0; s < 4; s++)
            {
                var b = basicLists[s];
                var e = extraLists[s];
                if (b is null && e is null)
                    continue;

                b ??= [];
                e ??= [];
                // DNF.exe 0x1411c2be2 / 0x1411b9eef / 0x1411bdc60 / 0x1411badab 实证：
                // 1) N2260 仅槽位 {0, 1, 6, 10} 为独立展示槽；槽位 {2..5, 7..9} 会被客户端合并覆盖为 1 个加成槽并错乱累加数量；
                //    严禁写入合并槽后，N2260 精确产出 B (<=4) 个元素，不再产生多余的合并项。
                // 2) N2261 (伊斯/幽暗岛) 在 hasAnyExtra==true 时会额外插入 1 个分隔头 (flag=1)，故安全总展示上限为 B + 1 + E <= 7 (即 B + E <= 6)；
                //    N2324 (次元回廊) 不插分隔头，安全总展示上限为 B + E <= 7 (且 E <= 5)。
                // 3) 优先保留全部额外区高价值奖励（光迹/史诗/定制/贴膜/晶体/奖章），剩余名额全给基础材料；邮件 grantItems 始终 100% 全额发放。
                // 4) 金牌特效 (0x1411bdae0) 由 N2261/N2324 条目的 Field0C != 0 触发，且 0x1411badb5 循环覆写，故金牌时确保最后一项额外奖励 Field0C=1。
                int maxTotalItems = hasAnyExtra && extraHasSeparatorHeader ? 6 : 7;
                if (!hasAnyExtra)
                {
                    if (b.Count > independentSlots.Length)
                        b.RemoveRange(independentSlots.Length, b.Count - independentSlots.Length);
                    e.Clear();
                }
                else
                {
                    int extraCap = Math.Min(maxExtraSlots, maxTotalItems - 1);
                    if (e.Count > extraCap)
                    {
                        // 优先保留尾部高价值装备/贴膜/奖章，必要时保留第 0 项光迹 + 尾部高价值项
                        var kept = new List<Client110LegionRewardItem>(extraCap);
                        kept.Add(e[0]);
                        int tailCount = extraCap - 1;
                        kept.AddRange(e.GetRange(e.Count - tailCount, tailCount));
                        e = kept;
                    }

                    int basicCap = Math.Clamp(maxTotalItems - e.Count, 1, independentSlots.Length);
                    if (b.Count > basicCap)
                        b.RemoveRange(basicCap, b.Count - basicCap);

                    bool isGold = s < goldCardFlags.Length && goldCardFlags[s];
                    if (isGold && e.Count > 0)
                    {
                        // 保证最后一项可见额外奖励带 Field0C=1，避免被 0x1411badb5 后续项覆写回 0
                        e[^1] = e[^1] with { Field0C = 1 };
                    }
                }

                // 精确映射到 N2260 的 11 槽数组，仅填独立槽位 {0, 1, 6, 10}
                var sparseBasic = new Client110LegionRewardItem[11];
                for (int i = 0; i < sparseBasic.Length; i++)
                    sparseBasic[i] = Client110LegionRewardItem.Empty;
                for (int i = 0; i < b.Count && i < independentSlots.Length; i++)
                    sparseBasic[independentSlots[i]] = b[i];

                basicMatrix[s] = sparseBasic;
                extraMatrix[s] = e.ToArray();
            }
        }
    }
}
