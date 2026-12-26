using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Host;

public sealed record Client110NightmareCloisterSupport(Client110NightmareCloisterCatalogData Catalog)
{
    public static Client110NightmareCloisterSupport Load(PvfResourceProvider pvf, LocalPvfItemTemplates templates)
    {
        try
        {
            return new(Client110NightmareCloisterCatalog.Load(pvf, templates));
        }
        catch (FileNotFoundException)
        {
            return new(Client110NightmareCloisterCatalogData.Empty);
        }
        catch (InvalidDataException)
        {
            return new(Client110NightmareCloisterCatalogData.Empty);
        }
    }
}

/// <summary>
/// 110CN 噩梦回廊（倒塌的记忆图书馆，Town 181）与收录噩梦之书（EventId=2692）Host 路由与联动模块：
/// - C2093/ACK2093 + N2410: 第 4/9/14 层肉鸽选 Buff 卡
/// - C2094/ACK2094 + N2412: 挑战失败收尾
/// - C2095/ACK2095 + N2411 + N2409 + N2413: 通关评分/成长点/卡片解锁/任务推进
/// - C2096(无 ACK) + N2409: 成长点数树加点与重置
/// - C680(2692)/ACK680(45B成/7B败) + N2413: 收录噩梦之书任务领奖与 10 阶段经验里程碑自动发奖
/// </summary>
public static class Client110NightmareCloisterModule
{
    public static IEnumerable<KeyValuePair<RouteKey, IFrameHandler>> Routes(
        Client110NightmareCloisterCatalogData catalog)
    {
        yield return new(
            RouteTableBuilder.GameKey(Client110NightmareCloisterPackets.SelectBuffOpcode),
            LocalSessionProjectionGate.Serialize(new SelectBuff2093Handler(catalog)));
        yield return new(
            RouteTableBuilder.GameKey(Client110NightmareCloisterPackets.FailOpcode),
            LocalSessionProjectionGate.Serialize(new FinishHandler(catalog, retreat: true)));
        yield return new(
            RouteTableBuilder.GameKey(Client110NightmareCloisterPackets.ResultOpcode),
            LocalSessionProjectionGate.Serialize(new FinishHandler(catalog, retreat: false)));
        yield return new(
            RouteTableBuilder.GameKey(Client110NightmareCloisterPackets.GrowthPointOpcode),
            LocalSessionProjectionGate.Serialize(new GrowthPoint2096Handler(catalog)));
    }

    public static IFrameHandler WrapEntrySync(
        IFrameHandler inner,
        Client110NightmareCloisterCatalogData catalog)
        => new EntrySyncHandler(inner, catalog);

    public static IFrameHandler WrapTownMove(
        IFrameHandler inner,
        Client110NightmareCloisterCatalogData catalog)
        => new TownMoveHandler(inner, catalog);

    public static IFrameHandler WrapStartDungeon(
        IFrameHandler inner,
        Client110NightmareCloisterCatalogData catalog)
        => new StartDungeonHandler(inner, catalog);

    internal static async ValueTask<RouteResult> HandleEventReward680Async(
        Client110EventRewardRequest request,
        ushort sequence,
        RouteContext context,
        Client110NightmareCloisterCatalogData catalog,
        CancellationToken token)
    {
        var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
        if (account?.Selected is null || !catalog.IsEnabled)
        {
            await Client110FestivalItemsModule.SendAckAsync(
                context,
                Client110FestivalItemsPackets.EventRewardOpcode,
                sequence,
                Client110FestivalItemsPackets.EventRewardRejected7(request.EventId, 0),
                token);
            return new("Client110NightmareBookRejected", "Nightmare cloister book event unavailable");
        }

        var outcome = await SubmitAsync(
            context,
            new Client110NightmareCloisterCommand(
                sequence,
                Client110NightmareOperation.ClaimBookMission,
                MissionId: request.Parameter0),
            token);

        var frames = new List<(byte Class, ushort Opcode, byte[] Body)>(6);
        if (outcome.Accepted && outcome.AssetsChanged && outcome.Before is { } before && outcome.Assets is { } assets)
            AddInventoryDeltas(frames, before, assets);

        frames.Add((0, Client110NightmareCloisterPackets.BookInfoNoticeOpcode, BuildBookInfoNotice(outcome.State, catalog)));
        frames.Add((1, Client110FestivalItemsPackets.EventRewardOpcode,
            outcome.Accepted
                ? Client110FestivalItemsPackets.EventRewardAccepted45(request.EventId, [outcome.AckValue0])
                : Client110FestivalItemsPackets.EventRewardRejected7(request.EventId, 0)));

        await Client110FestivalItemsModule.SendAllAsync(context, sequence, frames, token);
        if (outcome.Accepted && outcome.MailDelivered)
            await TrySendMailAlarmAsync(context, sequence, token);

        string tag = outcome.Accepted ? "Client110NightmareBookClaimed" : "Client110NightmareBookRejected";
        await context.RecordResultAsync(tag, JsonSerializer.Serialize(new
        {
            request.EventId,
            MissionId = request.Parameter0,
            outcome.Accepted,
            outcome.Reason,
            outcome.AssetsChanged,
            outcome.MailDelivered,
            outcome.State.BookStep,
            outcome.State.BookExp
        }));
        return new(tag, outcome.Reason);
    }

    internal static byte[] BuildInfoNotice(Client110NightmareCloisterState state, Client110NightmareCloisterCatalogData catalog)
    {
        var s = state.Normalize();
        int weeklyDungeonId = checked((int)catalog.GetWeeklyDungeonId(s.WeekRotationIndex));
        return Client110NightmareCloisterPackets.InfoNotice(new Client110NightmareInfoWire(
            BestRank: s.BestRank,
            WeeklyDungeonId: weeklyDungeonId,
            WeeklyGrowthEarned: s.WeeklyGrowthEarned,
            GrowthSlotPoints: s.GrowthSlotPoints.IsDefault ? new int[7] : s.GrowthSlotPoints.ToArray(),
            RemainGrowthPoint: s.RemainingGrowthPoints,
            BestFloor: s.BestFloor,
            BestElapsedSeconds: s.BestElapsedSeconds,
            BestCounterRatePermille: s.BestCounterRatePermille,
            BestScore: s.BestScore));
    }

    internal static byte[] BuildBookInfoNotice(Client110NightmareCloisterState state, Client110NightmareCloisterCatalogData catalog)
    {
        var s = state.Normalize();
        var list = new Client110NightmareBookMissionWire[Client110NightmareCloisterPackets.BookMissionCount];
        for (int i = 0; i < list.Length; i++)
        {
            var rec = s.GetMission((ushort)i);
            list[i] = new Client110NightmareBookMissionWire(
                MissionId: (ushort)i,
                IsCompleted: rec.IsCompleted ? (byte)1 : (byte)0,
                IsRewarded: rec.IsRewarded ? (byte)1 : (byte)0,
                Progress: rec.Progress);
        }
        return Client110NightmareCloisterPackets.BookInfoNotice(new Client110NightmareBookInfoWire(
            CardBitmask: s.BookCardBitmask,
            Step: s.BookStep,
            Exp: s.BookExp,
            Missions: list));
    }

    private sealed class EntrySyncHandler(
        IFrameHandler inner,
        Client110NightmareCloisterCatalogData catalog) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var result = await inner.HandleAsync(packet, context, token);
            if (!context.Client110Bridge || !catalog.IsEnabled
                || result.Outcome is "LocalEntryAlreadyTownReady" or "LocalEntryTownSyncIgnored")
                return result;

            var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            if (account?.Selected is null || !LocalEntryRules.Owns(account, context.Session.Id))
                return result;

            var outcome = await SubmitAsync(
                context,
                new Client110NightmareCloisterCommand(packet.Sequence, Client110NightmareOperation.Sync),
                token);
            if (outcome.Accepted)
            {
                await Client110FestivalItemsModule.SendAllAsync(context, packet.Sequence,
                [
                    (0, Client110NightmareCloisterPackets.InfoNoticeOpcode, BuildInfoNotice(outcome.State, catalog)),
                    (0, Client110NightmareCloisterPackets.BookInfoNoticeOpcode, BuildBookInfoNotice(outcome.State, catalog))
                ], token);
            }
            return result;
        }
    }

    private sealed class TownMoveHandler(
        IFrameHandler inner,
        Client110NightmareCloisterCatalogData catalog) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var beforeTown = context.Session.Snapshot.Get<LocalAccountSnapshot>()?.Selected?.Town ?? 0;
            var result = await inner.HandleAsync(packet, context, token);
            if (!context.Client110Bridge || !catalog.IsEnabled)
                return result;

            var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            if (account?.Selected is not { } ch || ch.Town != Client110NightmareCloisterCatalogData.TownId)
                return result;

            var op = beforeTown != Client110NightmareCloisterCatalogData.TownId
                ? Client110NightmareOperation.EnterTown181
                : Client110NightmareOperation.Sync;
            var outcome = await SubmitAsync(
                context,
                new Client110NightmareCloisterCommand(packet.Sequence, op),
                token);
            if (outcome.Accepted)
            {
                await Client110FestivalItemsModule.SendAllAsync(context, packet.Sequence,
                [
                    (0, Client110NightmareCloisterPackets.InfoNoticeOpcode, BuildInfoNotice(outcome.State, catalog)),
                    (0, Client110NightmareCloisterPackets.BookInfoNoticeOpcode, BuildBookInfoNotice(outcome.State, catalog))
                ], token);
            }
            return result;
        }
    }

    private sealed class StartDungeonHandler(
        IFrameHandler inner,
        Client110NightmareCloisterCatalogData catalog) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            Guid beforeRunId = context.Session.Snapshot.Get<LocalDungeonState>()?.RunId ?? Guid.Empty;
            var result = await inner.HandleAsync(packet, context, token);
            if (!context.Client110Bridge || !catalog.IsEnabled)
                return result;

            var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            var dungeon = context.Session.Snapshot.Get<LocalDungeonState>();
            if (account?.Selected is not null && dungeon is { Definition: { } def }
                && dungeon.Current(account) && catalog.IsNightmareDungeon(def.Id)
                && dungeon.RunId != Guid.Empty && dungeon.RunId != beforeRunId)
            {
                await Client110FestivalItemsModule.SendNoticeAsync(
                    context,
                    Client110NightmareCloisterPackets.DungeonInfoNoticeOpcode,
                    packet.Sequence,
                    Client110NightmareCloisterPackets.DungeonInfoNotice(catalog.OffersFor(dungeon.RunId), []),
                    token);
            }
            return result;
        }
    }

    private sealed class SelectBuff2093Handler(
        Client110NightmareCloisterCatalogData catalog) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            Client110NightmareSelectBuffRequest req;
            try
            {
                req = Client110NightmareCloisterPackets.ReadSelectBuff(packet.Body);
            }
            catch (ProtocolException ex)
            {
                await Client110FestivalItemsModule.SendAckAsync(
                    context, Client110NightmareCloisterPackets.SelectBuffOpcode, packet.Sequence,
                    Client110NightmareCloisterPackets.Reject(), token);
                return new("Client110NightmareSelectBuffRejected", ex.Message);
            }

            Guid runId = context.Session.Snapshot.Get<LocalDungeonState>()?.RunId ?? Guid.Empty;
            var outcome = await SubmitAsync(
                context,
                new Client110NightmareCloisterCommand(
                    packet.Sequence,
                    Client110NightmareOperation.SelectBuff,
                    BuffCardIndex: req.BuffCardIndex, RunId: runId),
                token);
            if (!outcome.Accepted)
            {
                await Client110FestivalItemsModule.SendAckAsync(
                    context, Client110NightmareCloisterPackets.SelectBuffOpcode, packet.Sequence,
                    Client110NightmareCloisterPackets.Reject(), token);
                return new("Client110NightmareSelectBuffRejected", outcome.Reason);
            }

            var selectedArr = outcome.State.Challenge!.SelectedCards.ToArray();
            await Client110FestivalItemsModule.SendAllAsync(context, packet.Sequence,
            [
                (1, Client110NightmareCloisterPackets.SelectBuffOpcode, Client110NightmareCloisterPackets.SelectBuffAck(req.BuffCardIndex)),
                (0, Client110NightmareCloisterPackets.DungeonInfoNoticeOpcode, Client110NightmareCloisterPackets.DungeonInfoNotice(catalog.OffersFor(runId), selectedArr)),
                (0, Client110NightmareCloisterPackets.BookInfoNoticeOpcode, BuildBookInfoNotice(outcome.State, catalog))
            ], token);
            return new("Client110NightmareSelectBuffAccepted", $"card={req.BuffCardIndex}");
        }
    }

    private sealed class FinishHandler(Client110NightmareCloisterCatalogData catalog, bool retreat) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var rejected = retreat ? "Client110NightmareFailRejected" : "Client110NightmareResultRejected";
            async ValueTask<RouteResult> RejectAsync(string reason)
            {
                await Client110FestivalItemsModule.SendAckAsync(context, packet.Opcode, packet.Sequence,
                    Client110NightmareCloisterPackets.Reject(), token);
                return new(rejected, reason);
            }

            Client110NightmareResultRequest req = default;
            try
            {
                if (retreat) Client110NightmareCloisterPackets.ReadFail(packet.Body);
                else req = Client110NightmareCloisterPackets.ReadResult(packet.Body);
            }
            catch (ProtocolException ex)
            {
                return await RejectAsync(ex.Message);
            }

            var runId = context.Session.Snapshot.Get<LocalDungeonState>()?.RunId ?? Guid.Empty;
            var outcome = await SubmitAsync(context, new(packet.Sequence, Client110NightmareOperation.FinishResult,
                CounterRatePermille: req.CounterRatePermille, CounterSuccessCount: req.CounterSuccessCount,
                CounterTotalCount: req.CounterTotalCount, ClearFloor: req.ClearFloor,
                RunId: runId, Retreat: retreat), token);
            if (!outcome.Accepted || outcome.ResultSummary is not { } summary)
                return await RejectAsync(outcome.Reason);

            var result = new Client110NightmareResultWire(summary.Rank, summary.ClearFloor, summary.ElapsedSeconds,
                summary.CounterRatePermille, summary.BreakCount, summary.GainedGrowthPoint, summary.IsNewRecord ? (byte)1 : (byte)0);
            // 窗口打开前先推送周进度。撤退的 N2412 需在结算面板及任务同步之后发送。
            List<(byte Class, ushort Opcode, byte[] Body)> frames =
            [
                (1, packet.Opcode, Client110NightmareCloisterPackets.SimpleAck()),
                (0, Client110NightmareCloisterPackets.InfoNoticeOpcode, BuildInfoNotice(outcome.State, catalog)),
                (0, Client110NightmareCloisterPackets.DungeonResultNoticeOpcode, Client110NightmareCloisterPackets.DungeonResultNotice(result)),
                (0, Client110NightmareCloisterPackets.BookInfoNoticeOpcode, BuildBookInfoNotice(outcome.State, catalog))
            ];
            if (retreat)
                frames.Add((0, Client110NightmareCloisterPackets.DungeonFailNoticeOpcode, Client110NightmareCloisterPackets.DungeonFailNotice()));
            await Client110FestivalItemsModule.SendAllAsync(context, packet.Sequence, frames, token);
            return new(retreat ? "Client110NightmareFailSettled" : "Client110NightmareResultAccepted",
                $"floor={summary.ClearFloor},rank={summary.Rank},growth={summary.GainedGrowthPoint}");
        }
    }

    private sealed class GrowthPoint2096Handler(Client110NightmareCloisterCatalogData catalog) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            Client110NightmareGrowthPointRequest req;
            try
            {
                req = Client110NightmareCloisterPackets.ReadGrowthPoint(packet.Body);
            }
            catch (ProtocolException ex)
            {
                // C2096 明确无 ACK，仅记录拒绝
                return new("Client110NightmareGrowthRejected", ex.Message);
            }

            var outcome = await SubmitAsync(
                context,
                new Client110NightmareCloisterCommand(
                    packet.Sequence,
                    Client110NightmareOperation.UpdateGrowthPoints,
                    GrowthAction: req.ActionType,
                    GrowthSlots: req.ToSlotArray()),
                token);

            // 无论成功或被拒均不发送 ACK2096，直接推 N2409 同步服务端权威状态
            await Client110FestivalItemsModule.SendNoticeAsync(
                context,
                Client110NightmareCloisterPackets.InfoNoticeOpcode,
                packet.Sequence,
                BuildInfoNotice(outcome.State, catalog),
                token);
            return new(outcome.Accepted ? "Client110NightmareGrowthAccepted" : "Client110NightmareGrowthRejected", outcome.Reason);
        }
    }

    private static async ValueTask<Client110NightmareCloisterOutcome> SubmitAsync(
        RouteContext context,
        Client110NightmareCloisterCommand command,
        CancellationToken token)
    {
        try
        {
            var effect = await context.Session.SubmitAsync(command, token);
            if (effect.Outcome is Client110NightmareCloisterOutcome outcome)
                return outcome;
        }
        catch (NotSupportedException) { }
        return new(false, Client110NightmareCloisterState.Empty, "NightmareCloisterExecutorNotMounted");
    }

    private static void AddInventoryDeltas(
        List<(byte Class, ushort Opcode, byte[] Body)> bodies,
        LocalAssetsSnapshot before,
        LocalAssetsSnapshot assets)
    {
        foreach (var frame in Client110AssetsSkillsModule.BuildOrdinaryBagChangePackets110(before, assets))
            bodies.Add((0, frame.Opcode, frame.Body));
        if (Client110AssetsSkillsModule.BuildAccountCargoChangePacket110(before, assets) is { } cargoChange)
            bodies.Add((0, Client110EntryPackets.CargoNoticeOpcode, cargoChange));
    }

    private static async ValueTask TrySendMailAlarmAsync(RouteContext context, ushort sequence, CancellationToken token)
    {
        try
        {
            var alarmEffect = await context.Session.SubmitAsync(new LocalMailAlarmCommand(), token);
            if (alarmEffect.Outcome is LocalMailAlarmOutcome { Plan: { } plan })
            {
                if (plan.Count is { } count)
                {
                    await Client110FestivalItemsModule.SendNoticeAsync(
                        context, 99, sequence, LocalMailPackets.AlarmCount(count), token);
                }
                await context.Session.SubmitAsync(new LocalMailAlarmSentCommand(plan), token);
            }
        }
        catch (NotSupportedException) { }
    }
}
