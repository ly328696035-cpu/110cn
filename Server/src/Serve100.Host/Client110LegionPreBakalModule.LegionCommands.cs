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
    // -------------------------------------------------------------------------
    // Dedicated Legion Handlers (C2042 / C2043 / C2044 / C2045 / C2046 / C2079 / C2058)
    // -------------------------------------------------------------------------

    private sealed partial class LegionCommandHandler(RuntimeState runtime) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            if (!TryGetCharacter(context, out var account, out var character))
            {
                await SendAckFrameAsync(context, packet.Opcode, packet.Sequence,
                    Client110LegionPreBakalPackets.WrapClass1AckFailure(4), token);
                return new("Client110LegionNoCharacter");
            }

            int channelType = ResolveActiveChannelType(context);
            var scope = ResolvePartyScope(runtime, context, account, character);
            var ownState = runtime.GetOrCreateState(account.Account, character.Id);

            return packet.Opcode switch
            {
                Client110LegionPreBakalPackets.LegionStartOpcode => await HandleLegionStartAsync(packet, context, channelType, scope, token),
                Client110LegionPreBakalPackets.LegionFailOpcode => await HandleLegionFailAsync(packet, context, channelType, scope, token),
                Client110LegionPreBakalPackets.LegionEnterDungeonOpcode => await HandleLegionEnterAsync(packet, context, channelType, scope, token),
                Client110LegionPreBakalPackets.LegionRewardEndOpcode => await HandleLegionRewardEndAsync(packet, context, channelType, scope, ownState, token),
                Client110LegionPreBakalPackets.IspinsOperationSelectOpcode => await HandleIspinsOperSelectAsync(packet, context, scope, token),
                Client110LegionPreBakalPackets.DimensionCloisterOperationSelectOpcode => await HandleCloisterOperSelectAsync(packet, context, scope, token),
                Client110LegionPreBakalPackets.DuskyIslandOperationSelectOpcode => await HandleDuskyOperSelectAsync(packet, context, scope, token),
                Client110LegionPreBakalPackets.PlayerRevivePhaseChangeOpcode => await HandlePhaseReviveAsync(packet, context, scope, character, token),
                _ => throw new ProtocolException($"Unsupported 110CN legion opcode: {packet.Opcode}")
            };
        }

        private async ValueTask<RouteResult> HandleLegionStartAsync(
            WirePacket packet,
            RouteContext context,
            int channelType,
            LegionPartyScope scope,
            CancellationToken token)
        {
            var req = Client110LegionPreBakalPackets.ReadC2042(packet.Body);
            uint legionType = LegionForChannel(channelType, runtime.Catalog);
            var state = scope.AuthoritativeState;

            uint errCode = 0;
            if (!IsManagedEntryRosterCurrent(runtime, scope, context)
                || legionType == (uint)Client110LegionType.None || req.LegionType != legionType
                || (scope.IsMultiMemberParty && !scope.IsSenderLeader))
                errCode = LegionGateErrorCode;

            lock (state.SyncRoot)
            {
                bool idle = (Client110LegionType)legionType switch
                {
                    Client110LegionType.Ispins => state.IspinsState == LegionContentStateIdle,
                    Client110LegionType.DimensionCloister => state.CloisterState == LegionContentStateIdle,
                    Client110LegionType.DuskyIsland => state.DuskyState == LegionContentStateIdle,
                    _ => false
                };
                if (!idle || state.ManagedEntryAttempt != Guid.Empty || state.LegionStartPending)
                    errCode = LegionGateErrorCode;
                if (errCode == 0)
                    state.LegionStartPending = true;
            }
            try
            {
                return await StartAndPublishAsync(packet, context, channelType, scope, legionType, errCode, token);
            }
            finally
            {
                if (errCode == 0)
                {
                    lock (state.SyncRoot)
                        state.LegionStartPending = false;
                }
            }
        }

        private async ValueTask<RouteResult> StartAndPublishAsync(
            WirePacket packet, RouteContext context, int channelType, LegionPartyScope scope,
            uint legionType, uint errCode, CancellationToken token)
        {
            var state = scope.AuthoritativeState;
            if (errCode == 0 && runtime.StrictGates && !await RestoreWeeklyEntriesAsync(runtime, scope, token))
                errCode = LegionGateErrorCode;
            var admissionTime = runtime.Clock();
            var admissionWeek = Client110LegionEntries.CurrentWeek(admissionTime);
            Client110AdvancedAdmission? admission = null;
            int minimumFame = 0;
            if (errCode == 0 && runtime.StrictGates)
            {
                (Client110LegionSlot slot, ushort limit, int fame) = (Client110LegionType)legionType switch
                {
                    Client110LegionType.Ispins => (Client110LegionSlot.Ispins, runtime.Catalog.Ispins.WeeklyEntryLimit,
                        runtime.Catalog.Ispins.OperationTiers[0].RequiredFame),
                    Client110LegionType.DimensionCloister => (Client110LegionSlot.Cloister, runtime.Catalog.DimensionCloister.WeeklyEntryLimit,
                        runtime.Catalog.DimensionCloister.OperationTiers[0].RequiredFame),
                    Client110LegionType.DuskyIsland => (Client110LegionSlot.Dusky, runtime.Catalog.DuskyIsland.WeeklyEntryLimit,
                        runtime.Catalog.DuskyIsland.OperationTiers[0].RequiredFame),
                    _ => throw new InvalidDataException("Unknown legion admission")
                };
                minimumFame = fame;
                if (runtime.EntryStore is IClient110AdvancedDungeonStore store)
                    admission = new(store, 0, admissionTime, runtime.Clock) { Legion = new(slot, limit) };
                else if (scope.OnlineMembers.Any(m => m.Context.Session.Snapshot.Get<LocalAssetsSnapshot>() is not null))
                    errCode = LegionGateErrorCode;
                foreach (var member in scope.OnlineMembers)
                {
                    var own = member.OwnState;
                    lock (own.SyncRoot)
                    {
                        ushort used = slot switch
                        {
                            Client110LegionSlot.Ispins => own.IspinsWeeklyEntryUsed,
                            Client110LegionSlot.Cloister => own.CloisterWeeklyEntryUsed,
                            _ => own.DuskyWeeklyEntryUsed
                        };
                        if (own.WeekKey != admissionWeek || used >= limit
                            || LocalFarmingDungeonRules.Fame(member.Character) < minimumFame)
                            errCode = LegionGateErrorCode;
                    }
                    if (errCode != 0) break;
                }
            }

            string? fatigueFailAnnouncement = null;
            if (errCode == 0 && legionType is (uint)Client110LegionType.Ispins or (uint)Client110LegionType.DimensionCloister or (uint)Client110LegionType.DuskyIsland)
            {
                string legionName = legionType switch
                {
                    (uint)Client110LegionType.Ispins => "失落之地：伊斯大陆",
                    (uint)Client110LegionType.DimensionCloister => "大魔法师的次元回廊",
                    (uint)Client110LegionType.DuskyIsland => "幽暗岛",
                    _ => "军团地下城"
                };
                uint nextRunCounter;
                lock (state.SyncRoot)
                {
                    nextRunCounter = legionType switch
                    {
                        (uint)Client110LegionType.Ispins => state.IspinsRunCounter + 1u,
                        (uint)Client110LegionType.DimensionCloister => state.CloisterRunCounter + 1u,
                        (uint)Client110LegionType.DuskyIsland => state.DuskyRunCounter + 1u,
                        _ => 1u
                    };
                }
                var targets = new List<Client110EndgameEntryCostHelper.MemberTarget>(scope.OnlineMembers.Count);
                foreach (var member in scope.OnlineMembers)
                {
                    targets.Add(new(
                        member.Context,
                        member.Account.Account,
                        member.Character.Id,
                        member.Character.Name,
                        member.Context.Session.Id == context.Session.Id ? packet.Sequence : (ushort)0,
                        new(member.Account.Account, member.Account.OwnerGuid, member.Account.Epoch, member.Character.Id,
                            member.Context.Session.Snapshot.Get<LocalChannelState>()?.SelectionGeneration ?? 0)));
                }
                var charge = await Client110EndgameEntryCostHelper.TryChargeMembersAsync(
                    targets,
                    deliveryKeyPrefix: $"legion:{legionType}:{nextRunCounter}:{Guid.NewGuid():N}",
                    contentName: legionName,
                    fatigueCost: 30,
                    requiredTickets: default,
                    optionalTickets: default,
                    freeFatigueTickets: default,
                    missingTicketAnnouncementSuffix: null,
                    now: admissionTime,
                    token: token,
                    admission: admission,
                    isAdmissionCurrent: () => IsManagedEntryRosterCurrent(runtime, scope, context),
                    party: scope.IsMultiMemberParty ? new(runtime.PartyDungeons, scope.Roster!, null, minimumFame, runtime.Clock) : null);
                // These are projections of a confirmed payment, even if the roster changed during notification.
                if (charge.Success && runtime.StrictGates)
                {
                    foreach (var member in scope.OnlineMembers)
                    {
                        lock (member.OwnState.SyncRoot)
                        {
                            if (member.OwnState.WeekKey != admissionWeek) continue;
                            switch ((Client110LegionType)legionType)
                            {
                                case Client110LegionType.Ispins: member.OwnState.IspinsWeeklyEntryUsed++; break;
                                case Client110LegionType.DimensionCloister: member.OwnState.CloisterWeeklyEntryUsed++; break;
                                case Client110LegionType.DuskyIsland: member.OwnState.DuskyWeeklyEntryUsed++; break;
                            }
                        }
                    }
                }
                if (!charge.Success || !IsManagedEntryRosterCurrent(runtime, scope, context))
                {
                    errCode = LegionGateErrorCode;
                    fatigueFailAnnouncement = charge.FailureAnnouncement;
                }
            }

            uint startOperDeadlineUnix = 0;
            if (errCode == 0)
            {
                lock (state.SyncRoot)
                {
                    state.ManagedEntryAttempt = Guid.Empty;
                    if (legionType == (uint)Client110LegionType.Ispins)
                    {
                        state.IspinsState = LegionContentStateWaitOperSelect;
                        state.IspinsSubState = 1;
                        state.IspinsPhaseIndex = 0;
                        state.IspinsSelectedOper = -1;
                        state.IspinsSelectedCardId = -1;
                        state.IspinsUsedReroll = 0;
                        state.IspinsOperPromptArmed = false;
                        state.IspinsOperPromptDeliveredSessions.Clear();
                        startOperDeadlineUnix = ComputeOperSelectDeadlineUnix(IspinsSelectLimitSeconds);
                        state.IspinsOperSelectDeadlineUnix = startOperDeadlineUnix;
                        state.IspinsStartedAtUtc = runtime.Clock();
                        state.IspinsRunCounter++;
                        state.ActivePartyRunToken = Guid.Empty;
                        state.RollIspinsOperCards();
                        Array.Clear(state.IspinsDragonStates);
                        state.IspinsDragonStates[0] = 1;
                    }
                    else if (legionType == (uint)Client110LegionType.DimensionCloister)
                    {
                        state.CloisterState = LegionContentStateWaitOperSelect;
                        state.CloisterSubState = 1;
                        state.CloisterPhaseIndex = 0;
                        state.CloisterSelectedOper = -1;
                        state.CloisterSelectedCardId = -1;
                        state.CloisterUsedRetry = 0;
                        state.CloisterUsedReroll = 0;
                        state.CloisterOperPromptArmed = false;
                        state.CloisterOperPromptDeliveredSessions.Clear();
                        startOperDeadlineUnix = ComputeOperSelectDeadlineUnix(CloisterSelectLimitSeconds);
                        state.CloisterOperSelectDeadlineUnix = startOperDeadlineUnix;
                        state.CloisterStartedAtUtc = runtime.Clock();
                        state.CloisterRunCounter++;
                        state.ActivePartyRunToken = Guid.Empty;
                        state.RollCloisterOperCards();
                        Array.Clear(state.CloisterBossStates);
                        short firstBoss = state.CloisterWeeklyBossOrder[0];
                        if (firstBoss is >= 0 and < 5)
                            state.CloisterBossStates[firstBoss] = 1;
                    }
                    else if (legionType == (uint)Client110LegionType.DuskyIsland)
                    {
                        state.DuskyState = LegionContentStateWaitOperSelect;
                        state.DuskySubState = 1;
                        state.DuskyPhaseIndex = 0;
                        state.DuskySelectedOper = -1;
                        state.DuskySelectedCardId = -1;
                        state.DuskyUsedRetry = 0;
                        state.DuskyUsedReroll = 0;
                        state.DuskyOperPromptArmed = false;
                        state.DuskyOperPromptDeliveredSessions.Clear();
                        startOperDeadlineUnix = ComputeOperSelectDeadlineUnix(DuskySelectLimitSeconds);
                        state.DuskyOperSelectDeadlineUnix = startOperDeadlineUnix;
                        state.DuskyStartedAtUtc = runtime.Clock();
                        state.DuskyRunCounter++;
                        state.ActivePartyRunToken = Guid.Empty;
                        state.RollDuskyOperCards(0);
                        Array.Clear(state.DuskyBossStates);
                        Array.Clear(state.DuskyStageSelectedCards);
                        state.DuskyBossStates[0] = 1;
                    }
                    else
                    {
                        errCode = LegionGateErrorCode;
                    }
                }
            }

            if (errCode == 0 && !runtime.StrictGates)
            {
                foreach (var member in scope.OnlineMembers)
                {
                    lock (member.OwnState.SyncRoot)
                    {
                        switch ((Client110LegionType)legionType)
                        {
                            case Client110LegionType.Ispins: Array.Clear(member.OwnState.IspinsPhaseRewardUsed); break;
                            case Client110LegionType.DimensionCloister: Array.Clear(member.OwnState.CloisterPhaseRewardUsed); break;
                            case Client110LegionType.DuskyIsland: Array.Clear(member.OwnState.DuskyPhaseRewardUsed); break;
                        }
                    }
                }
            }

            // ACK 2042 (dl!=0 读取 4B error_code，0=成功，0x155=门槛失败弹窗)
            await SendAckFrameAsync(
                context,
                Client110LegionPreBakalPackets.LegionStartOpcode,
                packet.Sequence,
                Client110LegionPreBakalPackets.WrapClass1AckSuccess(Client110LegionPreBakalPackets.Ack2042(errCode)),
                token);
            if (errCode != 0 && !string.IsNullOrWhiteSpace(fatigueFailAnnouncement))
            {
                await SendNoticeFrameAsync(context, LocalServerNoticePackets.Opcode, packet.Sequence,
                    LocalServerNoticePackets.Announcement(fatigueFailAnnouncement), token);
            }

            if (errCode == 0)
            {
                int targetChannel = legionType switch
                {
                    (uint)Client110LegionType.Ispins => runtime.Catalog.Ispins.ChannelType,
                    (uint)Client110LegionType.DimensionCloister => runtime.Catalog.DimensionCloister.ChannelType,
                    (uint)Client110LegionType.DuskyIsland => runtime.Catalog.DuskyIsland.ChannelType,
                    _ => channelType
                };
                await BroadcastLegionPanelsAsync(scope, context, packet.Sequence, targetChannel, runtime, token);

                // 国服原版流程：C2042 开战进入 contentState=6 (WAIT_OPER_SELECT) 后，服务端立即向全队主动推送
                // Class 1 ACK 2046/2079/2142 (action=1, isLocked=0, deadline)，客户端自动弹出翻牌窗并翻开本关卡片。
                (ushort operOpcode, byte[]? operAckBody) = legionType switch
                {
                    (uint)Client110LegionType.Ispins => (
                        Client110LegionPreBakalPackets.IspinsOperationSelectOpcode,
                        Client110LegionPreBakalPackets.WrapClass1AckSuccess(
                            Client110LegionPreBakalPackets.Ack2046(action: 1, selectedOperIndex: -1, isLocked: 0, uiTimerOrCount: startOperDeadlineUnix, field11: 0))),
                    (uint)Client110LegionType.DimensionCloister => (
                        Client110LegionPreBakalPackets.DimensionCloisterOperationSelectOpcode,
                        Client110LegionPreBakalPackets.WrapClass1AckSuccess(
                            Client110LegionPreBakalPackets.Ack2079(action: 1, selectedOperIndex: -1, isLocked: 0, uiTimerOrCount: startOperDeadlineUnix, field11: 0))),
                    (uint)Client110LegionType.DuskyIsland => (
                        Client110LegionPreBakalPackets.DuskyIslandOperationSelectOpcode,
                        Client110LegionPreBakalPackets.WrapClass1AckSuccess(
                            Client110LegionPreBakalPackets.Ack2142(action: 1, selectedOperIndex: -1, isLocked: 0, uiTimerOrCount: startOperDeadlineUnix, field11: 0))),
                    _ => ((ushort)0, (byte[]?)null)
                };
                if (operAckBody is not null)
                    await BroadcastAckToPartyAsync(scope, context, senderSequence: 0, operOpcode, operAckBody, token);
            }

            await context.RecordResultAsync("Client110LegionStart", $"type=0x{legionType:X}; err={errCode}; strict={runtime.StrictGates}; members={scope.OnlineMembers.Count}");
            return new(errCode == 0 ? "Client110LegionStarted" : "Client110LegionStartRejected", $"type=0x{legionType:X}; err={errCode}");
        }

        private async ValueTask<RouteResult> HandleLegionFailAsync(
            WirePacket packet,
            RouteContext context,
            int channelType,
            LegionPartyScope scope,
            CancellationToken token)
        {
            var req = Client110LegionPreBakalPackets.ReadC2043(packet.Body);
            uint legionType = LegionForChannel(channelType, runtime.Catalog);

            if (legionType == (uint)Client110LegionType.None
                || (scope.IsMultiMemberParty && !scope.IsSenderLeader))
            {
                await SendAckFrameAsync(
                    context,
                    Client110LegionPreBakalPackets.LegionFailOpcode,
                    packet.Sequence,
                    Client110LegionPreBakalPackets.WrapClass1AckFailure((ushort)LegionGateErrorCode),
                    token);
                return new("Client110LegionFailRejected", "Legion channel or party leader mismatch");
            }

            var state = scope.AuthoritativeState;
            lock (state.SyncRoot)
            {
                if (legionType == (uint)Client110LegionType.Ispins)
                    state.ResetIspinsRun();
                else if (legionType == (uint)Client110LegionType.DimensionCloister)
                    state.ResetCloisterRun();
                else if (legionType == (uint)Client110LegionType.DuskyIsland)
                    state.ResetDuskyRun();
            }

            await SendAckFrameAsync(
                context,
                Client110LegionPreBakalPackets.LegionFailOpcode,
                packet.Sequence,
                Client110LegionPreBakalPackets.WrapClass1AckSuccess(Client110LegionPreBakalPackets.Ack2043(result: 0, param: 0)),
                token);

            int targetChannel = legionType switch
            {
                (uint)Client110LegionType.Ispins => runtime.Catalog.Ispins.ChannelType,
                (uint)Client110LegionType.DimensionCloister => runtime.Catalog.DimensionCloister.ChannelType,
                (uint)Client110LegionType.DuskyIsland => runtime.Catalog.DuskyIsland.ChannelType,
                _ => channelType
            };
            await BroadcastLegionPanelsAsync(scope, context, packet.Sequence, targetChannel, runtime, token);

            await context.RecordResultAsync("Client110LegionFail", $"type=0x{legionType:X}; reason={req.Reason}; members={scope.OnlineMembers.Count}");
            return new("Client110LegionFailed", $"reason={req.Reason}");
        }

        private async ValueTask<RouteResult> HandleLegionEnterAsync(
            WirePacket packet,
            RouteContext context,
            int channelType,
            LegionPartyScope scope,
            CancellationToken token)
        {
            var req = Client110LegionPreBakalPackets.ReadC2044(packet.Body);
            uint legionType = LegionForChannel(channelType, runtime.Catalog);

            if (legionType == (uint)Client110LegionType.None || req.LegionType != legionType
                || (scope.IsMultiMemberParty && !scope.IsSenderLeader))
            {
                await SendAckFrameAsync(
                    context,
                    Client110LegionPreBakalPackets.LegionEnterDungeonOpcode,
                    packet.Sequence,
                    Client110LegionPreBakalPackets.WrapClass1AckFailure((ushort)LegionGateErrorCode),
                    token);
                return new("Client110LegionEnterRejected", "Legion type, channel or party leader mismatch");
            }

            var state = scope.AuthoritativeState;
            int phase = req.PhaseIndex;
            uint targetDungeon = 0;
            ushort consumableLimit = Client110DungeonPackets.DefaultConsumableUseLimit;
            (short OperIndex, short OperParam) duskyEnteringCard = default;
            Guid attempt;
            lock (state.SyncRoot)
            {
                bool selected = (Client110LegionType)legionType switch
                {
                    Client110LegionType.Ispins => state.IspinsState == LegionContentStateInProgress && state.IspinsSelectedCardId > 0,
                    Client110LegionType.DimensionCloister => state.CloisterState == LegionContentStateInProgress && state.CloisterSelectedCardId > 0,
                    Client110LegionType.DuskyIsland => state.DuskyState == LegionContentStateInProgress && state.DuskySelectedCardId > 0,
                    _ => false
                };
                // Relaxed runs allow an explicit new card selection to retry a stage.
                bool canReplay = !runtime.StrictGates && selected;
                attempt = !state.LegionStartPending && state.ManagedEntryAttempt == Guid.Empty && (!runtime.StrictGates || selected)
                    ? Guid.NewGuid() : Guid.Empty;
                if (attempt != Guid.Empty)
                {
                    state.ManagedEntryAttempt = attempt;
                    switch ((Client110LegionType)legionType)
                    {
                        case Client110LegionType.Ispins:
                            // 从已确认的作战卡取值，整队共用本次进图快照。其他卡片的参数不是药品次数。
                            if (state.IspinsSelectedCardId is 7 or 9)
                            {
                                var pool = IspinsOperationPools[state.IspinsSelectedCardId == 7 ? 1 : 2];
                                consumableLimit = checked((ushort)pool.Single(card => card.OperIndex == state.IspinsSelectedCardId).OperParam);
                            }
                            if (phase is < 0 or >= 4 || (!canReplay && state.IspinsDragonStates[phase] >= 2)) break;
                            if (runtime.Catalog.Ispins.TryGetDragonByIndex(phase, out var dragon))
                                targetDungeon = dragon.DungeonId;
                            break;
                        case Client110LegionType.DimensionCloister:
                            if (phase is < 0 or >= 3) break;
                            short bossIndex = state.CloisterWeeklyBossOrder[phase];
                            if (!canReplay && state.CloisterBossStates[bossIndex is >= 0 and < 5 ? bossIndex : phase] >= 2) break;
                            if (runtime.Catalog.DimensionCloister.TryGetBossByIndex(bossIndex is >= 0 and < 5 ? bossIndex : (short)phase, out var cloisterBoss))
                                targetDungeon = cloisterBoss.DungeonId;
                            break;
                        case Client110LegionType.DuskyIsland:
                            if (phase is < 0 or >= 3 || (!canReplay && state.DuskyBossStates[phase] >= 2)) break;
                            if (runtime.Catalog.DuskyIsland.TryGetBossByIndex(phase, out var duskyBoss))
                                targetDungeon = duskyBoss.DungeonId;
                            duskyEnteringCard = ResolveEnteringDuskyStageCardLocked(state, phase);
                            break;
                    }
                }
            }

            bool AttemptIsCurrent()
            {
                lock (state.SyncRoot)
                    return state.ManagedEntryAttempt == attempt;
            }

            async ValueTask<bool> PublishLeader(ManagedDungeonEntry entry)
            {
                var ack = EncodeAckFrame(Client110LegionPreBakalPackets.LegionEnterDungeonOpcode, packet.Sequence,
                    Client110LegionPreBakalPackets.WrapClass1AckSuccess(Client110LegionPreBakalPackets.Ack2044(0, legionType, phase)));
                entry.Frames.Insert(0, ack);
                return await PublishManagedEntryAsync(entry, token, batch: false);
            }

            Action<ManagedDungeonEntry>? prepareEntryFrames = legionType == (uint)Client110LegionType.DuskyIsland
                ? entry =>
                {
                    // DNF.exe 0xACF350 (OnEnterDungeon) 在收到首房 N29 时立即读取 m_activeOpers 设置 c:operation_1..k 与 c:is_unshackled；
                    // 必须在 N29 之前随进图批次前置下发投影后的最新 N2468，确保首房与切房 100% 拿到本阶段已选卡片。
                    byte[] preEntryN2468 = BuildNotice2468(
                        state,
                        runtime.Catalog,
                        projectedPhase: phase,
                        projectedPhaseCard: duskyEnteringCard,
                        entering: true);
                    entry.Frames.Add(EncodeNoticeFrame(Client110LegionPreBakalPackets.DuskyIslandInfoNoticeOpcode, entry.Sequence, preEntryN2468));
                }
                : null;

            string? rejection;
            try
            {
                rejection = targetDungeon == 0
                    ? "No dungeon for the requested phase or admission already in progress"
                    : await TryEnterManagedDungeonForPartyAsync(runtime, scope, context, packet.Sequence, targetDungeon,
                        AttemptIsCurrent, PublishLeader, token, BuildLegionTimerNotice(state, legionType, runtime, initialize: false),
                        prepareFrames: prepareEntryFrames, consumableLimit: consumableLimit,
                        duskyOperation: duskyEnteringCard.OperIndex);
                if (rejection is null)
                {
                    lock (state.SyncRoot)
                    {
                        if (state.ManagedEntryAttempt == attempt)
                            CommitLegionEntry(state, legionType, phase, targetDungeon, attempt, duskyEnteringCard);
                    }
                }
            }
            finally
            {
                lock (state.SyncRoot)
                {
                    if (attempt != Guid.Empty && state.ManagedEntryAttempt == attempt)
                        state.ManagedEntryAttempt = Guid.Empty;
                }
            }

            if (rejection is not null)
            {
                await SendAckFrameAsync(context, Client110LegionPreBakalPackets.LegionEnterDungeonOpcode,
                    packet.Sequence, Client110LegionPreBakalPackets.WrapClass1AckFailure((ushort)LegionGateErrorCode), token);
                await context.RecordResultAsync("Client110LegionEnterRejected", rejection);
                return new("Client110LegionEnterRejected", rejection);
            }

            if (legionType == (uint)Client110LegionType.Ispins)
            {
                await BroadcastNoticesToPartyAsync(scope, context, packet.Sequence,
                    [(Client110LegionPreBakalPackets.IspinsInfoNoticeOpcode, BuildNotice2263(state, runtime.Catalog))], token);
            }
            else if (legionType == (uint)Client110LegionType.DimensionCloister)
            {
                await BroadcastNoticesToPartyAsync(scope, context, packet.Sequence,
                    [(Client110LegionPreBakalPackets.DimensionCloisterInfoNoticeOpcode, BuildNotice2322(state, runtime.Catalog))], token);
            }
            // DuskyIsland 已由 prepareEntryFrames 在首房 N29 之前随入场批次向全队精确下发投影后的最新 N2468，此处不再重复补发。

            string detail = $"type=0x{legionType:X}; phase={phase}; dungeon={targetDungeon}; entered=True; members={scope.OnlineMembers.Count}";
            await context.RecordResultAsync("Client110LegionEnterDungeon", detail);
            return new("Client110LegionEnterAccepted", detail);
        }

        private void CommitLegionEntry(
            CharacterContentState state,
            uint legionType,
            int phase,
            uint targetDungeon,
            Guid attempt,
            (short OperIndex, short OperParam) duskyEnteringCard = default)
        {
            state.ActivePartyRunToken = attempt;
            switch ((Client110LegionType)legionType)
            {
                case Client110LegionType.Ispins:
                    state.IspinsState = LegionContentStateInProgress;
                    state.IspinsOperPromptArmed = false;
                    state.IspinsOperSelectDeadlineUnix = 0;
                    state.IspinsOperPromptDeliveredSessions.Clear();
                    state.IspinsPhaseIndex = phase;
                    state.IspinsDragonStates[phase] = 1;
                    state.IspinsActiveDungeonId = targetDungeon;
                    state.IspinsStartedAtUtc ??= runtime.Clock();
                    break;
                case Client110LegionType.DimensionCloister:
                    state.CloisterState = LegionContentStateInProgress;
                    state.CloisterOperPromptArmed = false;
                    state.CloisterOperSelectDeadlineUnix = 0;
                    state.CloisterOperPromptDeliveredSessions.Clear();
                    state.CloisterPhaseIndex = phase;
                    int boss = state.CloisterWeeklyBossOrder[phase];
                    state.CloisterBossStates[boss is >= 0 and < 5 ? boss : phase] = 1;
                    state.CloisterActiveDungeonId = targetDungeon;
                    state.CloisterStartedAtUtc ??= runtime.Clock();
                    break;
                case Client110LegionType.DuskyIsland:
                    state.DuskyState = LegionContentStateInProgress;
                    state.DuskyOperPromptArmed = false;
                    state.DuskyOperSelectDeadlineUnix = 0;
                    state.DuskyOperPromptDeliveredSessions.Clear();
                    state.DuskyPhaseIndex = phase;
                    state.DuskyBossStates[phase] = 1;
                    state.DuskyActiveDungeonId = targetDungeon;
                    state.DuskyStartedAtUtc ??= runtime.Clock();
                    if (duskyEnteringCard.OperIndex > 0)
                        state.DuskyStageSelectedCards[phase] = duskyEnteringCard;
                    for (int k = phase + 1; k < 3; k++)
                    {
                        if (state.DuskyBossStates[k] < 2)
                            state.DuskyStageSelectedCards[k] = default;
                    }
                    break;
            }
        }

        private static (short OperIndex, short OperParam) ResolveEnteringDuskyStageCardLocked(CharacterContentState state, int phase)
        {
            int safePhase = Math.Clamp(phase, 0, 2);
            if (state.DuskySelectedCardId > 0)
            {
                short tier = state.DuskySelectedOper >= 0
                    ? state.DuskySelectedOper
                    : ResolveDuskyOperTier(state.DuskySelectedCardId, state.DuskyOperCards);
                return (state.DuskySelectedCardId, ResolveDuskyOperParam(state.DuskySelectedCardId, tier, state.DuskyOperCards));
            }
            if (state.DuskyStageSelectedCards[safePhase].OperIndex > 0)
                return state.DuskyStageSelectedCards[safePhase];
            int fallbackSlot = Math.Clamp((int)state.DuskySelectedOper, 0, state.DuskyOperCards.Length - 1);
            return state.DuskyOperCards[fallbackSlot];
        }

        private async ValueTask<RouteResult> HandleLegionRewardEndAsync(
            WirePacket packet,
            RouteContext context,
            int channelType,
            LegionPartyScope scope,
            CharacterContentState ownState,
            CancellationToken token)
        {
            var req = Client110LegionPreBakalPackets.ReadC2045(packet.Body);
            uint legionType = LegionForChannel(channelType, runtime.Catalog);
            var state = scope.AuthoritativeState;
            if (legionType == (uint)Client110LegionType.None || req.LegionType != legionType)
            {
                await SendAckFrameAsync(context, packet.Opcode, packet.Sequence,
                    Client110LegionPreBakalPackets.WrapClass1AckFailure((ushort)LegionGateErrorCode), token);
                return new("Client110LegionRewardEndRejected", "Legion type does not match channel");
            }
            // A native client may send the next phase index here. Only the committed
            // clear can publish progression and reward usage, never the closing ACK.
            var run = context.Session.Snapshot.Get<LocalDungeonState>();
            bool settled;
            lock (state.SyncRoot)
            {
                var key = state.ActivePartyRunToken != Guid.Empty ? state.ActivePartyRunToken : run?.RunId ?? Guid.Empty;
                settled = key != Guid.Empty && state.LastSettledRunId == key
                    && run is { Definition: { } definition } && run.RunId != Guid.Empty
                    && state.LastSettledDungeonRunId == run.RunId
                    && ((Client110LegionType)legionType switch
                    {
                        Client110LegionType.Ispins => runtime.Catalog.Ispins.IsLegionDungeon(definition.Id),
                        Client110LegionType.DimensionCloister => runtime.Catalog.DimensionCloister.IsCloisterDungeon(definition.Id),
                        Client110LegionType.DuskyIsland => runtime.Catalog.DuskyIsland.IsDuskyDungeon(definition.Id),
                        _ => false
                    });
            }
            if (!settled)
            {
                await SendAckFrameAsync(context, packet.Opcode, packet.Sequence,
                    Client110LegionPreBakalPackets.WrapClass1AckFailure((ushort)LegionGateErrorCode), token);
                return new("Client110LegionRewardEndRejected", "No cleared and settled legion dungeon");
            }

            await SendAckFrameAsync(
                context,
                Client110LegionPreBakalPackets.LegionRewardEndOpcode,
                packet.Sequence,
                Client110LegionPreBakalPackets.WrapClass1AckSuccess(
                    Client110LegionPreBakalPackets.Ack2045(0, legionType, req.PhaseIndex, req.BossId)),
                token);

            await SendNoticeFrameAsync(context, Client110LegionPreBakalPackets.LegionEntryCharacInfoNoticeOpcode,
                packet.Sequence, BuildNotice2262(ownState, runtime.Catalog, runtime.StrictGates, state), token);

            if (legionType == (uint)Client110LegionType.Ispins)
                await SendNoticeFrameAsync(context, Client110LegionPreBakalPackets.IspinsInfoNoticeOpcode, packet.Sequence, BuildNotice2263(state, runtime.Catalog), token);
            else if (legionType == (uint)Client110LegionType.DimensionCloister)
                await SendNoticeFrameAsync(context, Client110LegionPreBakalPackets.DimensionCloisterInfoNoticeOpcode, packet.Sequence, BuildNotice2322(state, runtime.Catalog), token);
            else if (legionType == (uint)Client110LegionType.DuskyIsland)
                await SendNoticeFrameAsync(context, Client110LegionPreBakalPackets.DuskyIslandInfoNoticeOpcode, packet.Sequence, BuildNotice2468(state, runtime.Catalog), token);

            await FlushPendingRewardsIfReadyAsync(context, packet.Sequence, ownState, runtime, token);
            await context.RecordResultAsync("Client110LegionRewardEnd", $"type=0x{legionType:X}; phase={req.PhaseIndex}; boss={req.BossId}");
            return new("Client110LegionRewardEnded", $"type=0x{legionType:X}; phase={req.PhaseIndex}");
        }

        private static async ValueTask<RouteResult> HandlePhaseReviveAsync(
            WirePacket packet,
            RouteContext context,
            LegionPartyScope scope,
            LocalCharacter character,
            CancellationToken token)
        {
            Client110LegionPreBakalPackets.ReadC2058(packet.Body);
            bool stateCleared = false;
            bool emitReviveNotice = false;
            try
            {
                var effect = await context.Session.SubmitAsync(new LocalPhaseRevivalCommand(character.Id), token);
                // LocalRevivalStatus.Replay 表示角色本来就存活（run.Death == null），绝不能下发 N32 否则客户端会清空自身 Buff。
                stateCleared = effect.Outcome is LocalRevivalOutcome { Result: LocalRevivalStatus.Revived };
                emitReviveNotice = stateCleared;
            }
            catch (NotSupportedException)
            {
                // 轻量协议测试夹具未挂载 LocalRevivalExecutor 时仍安全发 N32。
                emitReviveNotice = true;
            }

            // 仅对确实阵亡并被阶段复活的角色下发 N32；存活角色绝不发 N32，避免客户端重置清空自身 Buff。
            if (emitReviveNotice)
            {
                byte[] n32 = LocalRevivalPackets.State(character.Id, alive: true);
                await SendNoticeFrameAsync(context, 32, packet.Sequence, n32, token);
                BroadcastLifeStateToPartyPeers(scope, context, n32);
            }
            await context.RecordResultAsync("Client110LegionPhaseRevive", $"character={character.Id}; cleared={stateCleared}; sentN32={emitReviveNotice}");
            return new("Client110LegionPhaseRevived", $"cleared={stateCleared}; sentN32={emitReviveNotice}");
        }
    }
}
