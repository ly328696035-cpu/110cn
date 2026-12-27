using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110NightmareCloisterTests
{
    private const string ValidHash = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("Client110NightmareCloister_WireCodecs_ExactNativeByteLayouts", VerifyWireCodecsAsync);
        yield return ("Client110NightmareCloister_Rules_FullLoopAndWeeklyRotation", VerifyRulesFullLoopAsync);
        yield return ("Client110NightmareCloister_ClearClock_FrozenAtCompletion", VerifyClearClockAsync);
        yield return ("Client110NightmareCloister_CardRounds_OnlyCurrentOfferOnce", VerifyCardRoundsAsync);
        yield return ("Client110NightmareCloister_CatalogParser_CosTables", VerifyCatalogParserAsync);
    }

    private static LocalAccountSnapshot Account()
    {
        var ch = new LocalCharacter(1, 0, "Hero", 0, 110, 0, 1,
            new LocalCharacterStats(ImmutableDictionary<string, long>.Empty), 181, 0, 400, 250, 0, 0, ValidHash);
        return new("acc", Guid.NewGuid(), 1, LocalEntryPhase.TownReady, [ch], ch);
    }

    private static LocalDungeonState Run(LocalAccountSnapshot account, bool cleared)
    {
        var rooms = Enumerable.Range(0, 16).Select(y => new LocalDungeonRoom(0, (byte)y, (uint)(2001 + y), [])).ToImmutableArray();
        var definition = new LocalDungeonDefinition(400002169, 1, 0, 0, 15, rooms[0]) { ResourceHash = ValidHash, Rooms = rooms };
        return new(account.OwnerGuid, account.Epoch, account.Selected!.Id, LocalDungeonPhase.Ready, 0, [], definition)
        {
            RunId = Guid.NewGuid(), StartedAtTimestamp = Stopwatch.GetTimestamp() - 180L * Stopwatch.Frequency,
            Room = cleared ? rooms[15] : rooms[0], DungeonCleared = cleared
        };
    }

    private static ImmutableDictionary<sbyte, Client110NightmareBuffCardConfig> Cards()
    {
        var cards = ImmutableDictionary.CreateBuilder<sbyte, Client110NightmareBuffCardConfig>();
        for (sbyte id = 1; id <= 12; id++)
            cards[id] = new(id, 0, [10210 + id], 25000);
        cards[18] = new(18, 2, [], 35714); // 无 appendage 的特殊卡
        return cards.ToImmutable();
    }

    private static Task VerifyCardRoundsAsync()
    {
        var account = Account();
        var catalog = Client110NightmareCloisterCatalogData.Empty with
        {
            WeeklyDungeonIds = [400002169u], BuffCards = Cards(),
            BookMissions = [new(6, "Acquire Card Buff", 3, "Accumulate", false, new(490031417, 5), 70)]
        };
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(8));
        var run = Run(account, false);
        var offers = catalog.OffersFor(run.RunId);
        Client110NightmareCloisterState? Pick(Client110NightmareCloisterState state, int floor, int index)
            => Client110NightmareCloisterRules.Plan(
                new(1, Client110NightmareOperation.SelectBuff, RunId: run.RunId, BuffCardIndex: offers[index]),
                account, null, state, catalog, null, now, run with { Room = run.Definition!.Rooms[floor] }).Plan?.Next;

        var initial = Client110NightmareCloisterState.Empty;
        Check.True(Pick(initial, 0, 0) is null, "准备房不应选卡");
        Check.True(Pick(initial, 4, 3) is null, "首轮不应选择第二轮的候选");
        var first = Pick(initial, 4, 2)!;
        Check.True(Pick(first, 4, 0) is null && Pick(first, 4, 2) is null, "同一轮只选一次");
        Check.True(Pick(first, 9, 0) is null && Pick(first, 9, 6) is null);
        var second = Pick(first, 9, 4)!;
        var final = Pick(second, 14, 6)!;
        Check.True(final.Challenge!.SelectedCards.SequenceEqual(new[] { offers[2], offers[4], offers[6] }));
        Check.True(final.GetMission(6).IsCompleted && final.OperationSequence == 3);
        var skipped = Pick(initial, 9, 3)!;
        Check.True(skipped.Challenge!.SelectedCards.SequenceEqual(new sbyte[] { 0, offers[3] }));
        Check.True(Pick(skipped, 9, 4) is null);
        // 旧版顺次追加卡号，漏选首轮后只存第二轮的卡号。同场重读不能再次领取第二轮。
        var old = skipped with { Challenge = skipped.Challenge! with { SelectedCards = [offers[3]] } };
        account = account with { OwnerGuid = Guid.NewGuid(), Epoch = account.Epoch + 1 };
        run = run with { Owner = account.OwnerGuid, Epoch = account.Epoch, Phase = LocalDungeonPhase.Loading };
        Check.True(Pick(old, 9, 4) is null);
        var continued = Pick(old, 14, 7)!;
        Check.True(continued.Challenge!.SelectedCards.SequenceEqual(new sbyte[] { 0, offers[3], offers[7] })
            && continued.GetMission(6).Progress == 2);
        run = run with { DungeonCleared = true };
        Check.True(Pick(second, 14, 6) is null);
        return Task.CompletedTask;
    }

    private static Task VerifyClearClockAsync()
    {
        var account = Account();
        var catalog = Client110NightmareCloisterCatalogData.Empty with
        {
            WeeklyDungeonIds = [400002169u], RankRewards = [new(1, 0, 12), new(9, 20000, 40)]
        };
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(8));
        var run = Run(account, true) with { ClearElapsedMilliseconds = 60999 };
        var finish = new Client110NightmareCloisterCommand(1, Client110NightmareOperation.FinishResult,
            ClearFloor: 15, RunId: run.RunId);
        var settled = Client110NightmareCloisterRules.Plan(finish, account, null,
            Client110NightmareCloisterState.Empty, catalog, null, now, run).Plan!;
        Check.True(settled.ResultSummary is { ElapsedSeconds: 60, Score: 20400, Rank: 9, GainedGrowthPoint: 40 },
            $"结算时应取通关瞬间的耗时，实际为 {settled.ResultSummary}");
        Check.True(settled.Next is { BestElapsedSeconds: 60, BestScore: 20400, TotalGrowthPoints: 40 });

        // 未通关撤退仍按本局计时。超过时限只显示时限，不享受全通时间加分。
        var partial = Run(account, false) with { ClearedRooms = [(0, 0), (0, 1)] };
        var retreat = Client110NightmareCloisterRules.Plan(finish with { RunId = partial.RunId, Retreat = true },
            account, null, settled.Next, catalog with { DungeonTimeoutSeconds = 120 }, null, now, partial).Plan!;
        Check.True(retreat.ResultSummary is { ElapsedSeconds: 120, Score: 1000, ClearFloor: 1 });
        return Task.CompletedTask;
    }

    public static async Task DurableResult()
    {
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        var db = (IClient110NightmareCloisterStore)f.AssetsStore;
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(8));
        var catalog = Client110NightmareCloisterCatalogData.Empty with
        {
            WeeklyDungeonIds = [400002169u],
            RankRewards = [new(1, 0, 12), new(9, 20000, 40)],
            BookMissions = [new(7, "Dungeon Clear", 4, "Accumulate", false, new(490031417, 5), 70, 5, 0)]
        };
        var run = Run(f.Account, false) with
        {
            ClearedRooms = [(0, 0), (0, 1), (0, 2), (0, 3), (0, 4), (0, 5)]
        };
        var retreat = new Client110NightmareCloisterCommand(1, Client110NightmareOperation.FinishResult,
            RunId: run.RunId, Retreat: true);
        async Task<CommandEffect> Submit(Client110NightmareCloisterCommand request, LocalDungeonState active)
        {
            var executor = new Client110NightmareCloisterExecutor(f.AssetsStore, db, catalog, null, new FoundationExecutor(), () => now);
            var snapshot = new SessionSnapshot(true, 0, null, ImmutableDictionary<Type, IModuleState>.Empty
                .Add(typeof(LocalAccountSnapshot), f.Account).Add(typeof(LocalAssetsSnapshot), f.Assets)
                .Add(typeof(LocalDungeonState), active));
            return await executor.ExecuteAsync(request, new(f.Account.OwnerGuid, snapshot), default);
        }

        // 在最终 COMMIT 前放弃预写，原场次必须仍能正常结算。
        var rollback = await Submit(retreat, run);
        Check.True(rollback.Prepared is not null);
        rollback.Prepared!.Dispose();
        Check.True(await db.ReadClient110NightmareCloisterAsync(f.Account, default) is null);
        var result = await Submit(retreat, run);
        using (var write = result.Prepared!)
        {
            Check.True(write.Success.Outcome is Client110NightmareCloisterOutcome
                { Accepted: true, ResultSummary: { ClearFloor: 5, GainedGrowthPoint: 12 } });
            Check.True(write.Commit() is null);
        }
        await f.Reconnect(Guid.NewGuid());
        var recovered = run with { Owner = f.Account.OwnerGuid, Epoch = f.Account.Epoch };
        var replay = await Submit(retreat with { Sequence = 2, Retreat = false, ClearFloor = 5 }, recovered);
        Check.True(replay.Prepared is null && replay.Outcome is Client110NightmareCloisterOutcome
            { Accepted: true, ResultSummary: { ClearFloor: 5, GainedGrowthPoint: 12 } });
        var saved = (await db.ReadClient110NightmareCloisterAsync(f.Account, default))!;
        Check.True(saved.Challenge?.RunId == run.RunId && saved.TotalGrowthPoints == 12 && saved.WeeklyGrowthEarned == 12);
        Check.Equal(1, saved.GetMission(7).Progress);
        Check.Equal(1L, saved.OperationSequence);

        // 第二场在 60 秒时全通，结算预写回滚后再次提交，不能把等待时间计入挑战。
        var cleared = Run(f.Account, true) with { ClearElapsedMilliseconds = 60000 };
        var finish = new Client110NightmareCloisterCommand(3, Client110NightmareOperation.FinishResult,
            RunId: cleared.RunId, ClearFloor: 15);
        using (var aborted = (await Submit(finish, cleared)).Prepared!)
            Check.True(aborted.Success.Outcome is Client110NightmareCloisterOutcome
                { ResultSummary: { ElapsedSeconds: 60, Score: 20400, GainedGrowthPoint: 40 } });
        var unchanged = (await db.ReadClient110NightmareCloisterAsync(f.Account, default))!;
        Check.True(unchanged.Challenge?.RunId == run.RunId && unchanged.TotalGrowthPoints == 12
            && unchanged.GetMission(7).Progress == 1 && unchanged.OperationSequence == 1);
        using (var retry = (await Submit(finish with { Sequence = 4 }, cleared)).Prepared!)
            Check.True(retry.Commit() is null);
        await f.Reconnect(Guid.NewGuid());
        var committed = (await db.ReadClient110NightmareCloisterAsync(f.Account, default))!;
        Check.True(committed.Challenge?.RunId == cleared.RunId && committed.Challenge.Result is
            { ElapsedSeconds: 60, Score: 20400, Rank: 9, GainedGrowthPoint: 40 });
        Check.True(committed is { TotalGrowthPoints: 52, WeeklyGrowthEarned: 52, BestElapsedSeconds: 60,
            BestScore: 20400, OperationSequence: 2 } && committed.GetMission(7).Progress == 2);
    }

    private sealed record Seed(params IModuleState[] States) : SessionCommand, IModuleOutcome
    {
        public string Status => "Seeded";
        public ImmutableArray<IModuleState> StateChanges => [.. States];
    }

    private sealed class SeedExecutor : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => ValueTask.FromResult(new CommandEffect("Seed", (Seed)command));
    }

    public static async Task RouteSettlement()
    {
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        var db = (IClient110NightmareCloisterStore)f.AssetsStore;
        var catalog = Client110NightmareCloisterCatalogData.Empty with
        {
            WeeklyDungeonIds = [400002169u], RankRewards = [new(1, 0, 12)],
            BuffCards = Cards()
        };
        var handlers = Client110NightmareCloisterModule.Routes(catalog).ToDictionary(p => p.Key.Opcode, p => p.Value);
        var executor = new Client110NightmareCloisterExecutor(f.AssetsStore, db, catalog, null, new SeedExecutor());
        await using var session = new GameSession(8, executor);
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new Seed(f.Account, f.Assets));
        var frames = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true, AuthenticatedAccount = f.Account.Account };
        ushort sequence = 0;
        async Task Send(ushort opcode, byte[] body, bool accepted, params ushort[] expected)
        {
            frames.Clear();
            await handlers[opcode].HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode,
                ++sequence, false, body, []), context, default);
            Check.True(frames.Select(p => p.Opcode).SequenceEqual(expected),
                $"C{opcode} observed frames {string.Join(",", frames.Select(p => p.Opcode))}");
            Check.True((frames[0].Body[0] == 1) == accepted);
        }

        var result = new byte[48];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(23), 16);
        await Send(2095, result, false, 2095);
        Check.True(await db.ReadClient110NightmareCloisterAsync(f.Account, default) is null);
        var run = Run(f.Account, false);
        var offers = catalog.OffersFor(run.RunId);
        run = run with { Room = run.Definition!.Rooms[4], ClearedRooms = [(0, 0), (0, 1), (0, 2), (0, 3)] };
        await session.SubmitAsync(new Seed(run));
        var card = new byte[16];
        card[13] = (byte)offers[3];
        await Send(2093, card, false, 2093);
        card[13] = (byte)offers[0];
        await Send(2093, card, true, 2093, 2410, 2413);
        Check.True(frames[1].Body.AsSpan(0, 9).SequenceEqual(offers.Select(id => (byte)id).ToArray())
            && frames[1].Body[9] == card[13]);
        card[13] = (byte)offers[1];
        await Send(2093, card, false, 2093);
        await Send(2095, result, false, 2095);
        await Send(2094, [], true, 2094, 2409, 2411, 2413, 2412);
        await Send(2095, result, true, 2095, 2409, 2411, 2413);
        var saved = (await db.ReadClient110NightmareCloisterAsync(f.Account, default))!;
        Check.True(saved.TotalGrowthPoints == 12 && saved.Challenge is { SelectedCards: [var chosen], Result.ClearFloor: 3 }
            && chosen == offers[0]);
        var next = Run(f.Account, true);
        await session.SubmitAsync(new Seed(next));
        await Send(2095, result, true, 2095, 2409, 2411, 2413);
        var after = (await db.ReadClient110NightmareCloisterAsync(f.Account, default))!;
        Check.True(after.TotalGrowthPoints == 24 && after.Challenge?.RunId == next.RunId && after.BestFloor == 15);
        LocalAssetsRules.Validate(session.Snapshot.Get<LocalAssetsSnapshot>()!, session.Snapshot.Get<LocalAccountSnapshot>()!);
    }

    private static Task VerifyWireCodecsAsync()
    {
        // C2093: 13B header placeholder + I8 buffCardIndex
        var c2093 = new byte[16];
        c2093[13] = 12;
        if (Client110NightmareCloisterPackets.ReadSelectBuff(c2093).BuffCardIndex != 12)
            throw new Exception("C2093 buffCardIndex decode mismatch");
        var ack2093 = Client110NightmareCloisterPackets.SelectBuffAck(12);
        if (ack2093.Length != 6 || ack2093[0] != 1 || ack2093[5] != 12)
            throw new Exception("ACK2093 layout mismatch");

        // C2095: 13B header placeholder + U16 + I32 + I32 + U16 + U64 = 33B
        var c2095 = new byte[48];
        BinaryPrimitives.WriteUInt16LittleEndian(c2095.AsSpan(13, 2), 925);
        BinaryPrimitives.WriteInt32LittleEndian(c2095.AsSpan(15, 4), 37);
        BinaryPrimitives.WriteInt32LittleEndian(c2095.AsSpan(19, 4), 40);
        BinaryPrimitives.WriteUInt16LittleEndian(c2095.AsSpan(23, 2), 16);
        BinaryPrimitives.WriteUInt64LittleEndian(c2095.AsSpan(25, 8), 1234567890UL);
        var r2095 = Client110NightmareCloisterPackets.ReadResult(c2095);
        if (r2095.CounterRatePermille != 925 || r2095.ClearFloor != 16 || r2095.TotalDamage != 1234567890UL)
            throw new Exception("C2095 decode mismatch");

        // C2096: 13B header placeholder + I32 action + 7*I32 slots = 45B
        var c2096 = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(c2096.AsSpan(13, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(c2096.AsSpan(17, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(c2096.AsSpan(41, 4), 5);
        var r2096 = Client110NightmareCloisterPackets.ReadGrowthPoint(c2096);
        if (r2096.ActionType != 1 || r2096.Slot0 != 10 || r2096.Slot6 != 5)
            throw new Exception("C2096 decode mismatch");

        // S2C Notices exact byte lengths: N2409=56B, N2410=12B, N2411=21B, N2412=0B, N2413=111B
        var n2409 = Client110NightmareCloisterPackets.InfoNotice(new(9, 400002169, 40, [10, 10, 0, 0, 0, 0, 0], 20, 16, 180, 900, 20000));
        if (n2409.Length != 56 || BinaryPrimitives.ReadInt32LittleEndian(n2409.AsSpan(2, 4)) != 400002169)
            throw new Exception($"N2409 mismatch len={n2409.Length}");

        var n2410 = Client110NightmareCloisterPackets.DungeonInfoNotice(
            [(sbyte)1, (sbyte)2, (sbyte)3, (sbyte)4, (sbyte)5, (sbyte)6, (sbyte)7, (sbyte)8, (sbyte)9],
            [(sbyte)1, (sbyte)5, (sbyte)9]);
        if (n2410.Length != 12 || n2410[0] != 1 || n2410[8] != 9 || n2410[9] != 1 || n2410[10] != 5 || n2410[11] != 9)
            throw new Exception($"N2410 mismatch len={n2410.Length}");

        var n2411 = Client110NightmareCloisterPackets.DungeonResultNotice(new(9, 15, 180, 900, 37, 40, 1));
        if (n2411.Length != 21
            || BinaryPrimitives.ReadInt32LittleEndian(n2411.AsSpan(2, 4)) != 15
            || BinaryPrimitives.ReadInt32LittleEndian(n2411.AsSpan(12, 4)) != 37
            || n2411[20] != 1)
            throw new Exception($"N2411 mismatch len={n2411.Length}");

        if (Client110NightmareCloisterPackets.DungeonFailNotice().Length != 0)
            throw new Exception("N2412 must be 0B");

        var n2413 = Client110NightmareCloisterPackets.BookInfoNotice(new(
            0xFF, 2, 750,
            Enumerable.Range(0, 12).Select(i => new Client110NightmareBookMissionWire((ushort)i, 1, 0, 1)).ToArray()));
        if (n2413.Length != 111
            || BinaryPrimitives.ReadUInt32LittleEndian(n2413.AsSpan(0, 4)) != 0xFF
            || BinaryPrimitives.ReadUInt16LittleEndian(n2413.AsSpan(4, 2)) != 2
            || BinaryPrimitives.ReadInt32LittleEndian(n2413.AsSpan(6, 4)) != 750)
            throw new Exception($"N2413 mismatch len={n2413.Length}");

        return Task.CompletedTask;
    }

    private static Task VerifyCatalogParserAsync()
    {
        const string dungeonCos = """
            [weekly dungeon index]
            1 400002169
            2 400002170
            [/weekly dungeon index]
            [max clear dungeon count] 16
            [card buff data set]
             [index] 1
             [card type] 0
             [appendage] 10210 10211
             [probability] 25000
            [/card buff data set]
            [counter growth point weekly limit] 120
            [clear stage bonus point] 1000
            [counter attack success rate bonus point] 10
            [time bonus point] 10
            [dungeon time out] 600
            [counter growth acquire reward point]
             1 0 0
             9 17200 40
            [/counter growth acquire reward point]
            """;
        const string bookCos = """
            [max card size] 32
            [mission info]
             [id] 0
             [type] `Move Regional`
             [condition]
             `==` 181
             [/condition]
             [goal] 1
             [reward] 490031417 5
             [mission reset type] `Daily`
             [exp reward] 500
            [/mission info]
            [max step level] 10
            [exp reward step level up table]
            1 1500
            [/exp reward step level up table]
            [exp reward info]
             [step] 1
             [goal] 500
             [reward] 490032692 1
            [/exp reward info]
            """;

        var cat = Client110NightmareCloisterCatalog.Parse(dungeonCos, bookCos);
        if (cat.WeeklyDungeonIds.Length != 2 || cat.BuffCards.Count != 1 || cat.BuffCards[1].AppendageIds.Length != 2
            || cat.RankRewards.Length != 2 || cat.BookMissions.Length != 1 || cat.BookExpRewards.Length != 1)
            throw new Exception("Catalog parser did not extract expected NightmareCloister tables");
        return Task.CompletedTask;
    }

    private static Task VerifyRulesFullLoopAsync()
    {
        var coinTpl = new LocalItemTemplate(490031417, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 9999, 0, 1, ushort.MaxValue, ValidHash);

        var cat = new Client110NightmareCloisterCatalogData(
            WeeklyDungeonIds: [400002169u, 400002170u],
            MaxClearFloorCount: 16,
            WeeklyGrowthPointLimit: 120,
            ClearStageBonusPoint: 1000,
            CounterRateBonusPoint: 10,
            TimeBonusPoint: 10,
            DungeonTimeoutSeconds: 600,
            BuffCards: Cards(),
            GrowthRequiredPoints: [10, 15, 25],
            RankRewards: [new(1, 0, 0), new(9, 17200, 40)],
            MaxCardCount: 32,
            MaxStepLevel: 10,
            StepLevelUpExp: [1500, 1500],
            BookMissions:
            [
                new(0, "Move Regional", 1, "Daily", false, new(490031417, 5), 500, 181, 0),
                new(7, "Dungeon Clear By Rank", 1, "Accumulate", true, new(490031417, 5), 70, 7, 0)
            ],
            BookExpRewards: [new(1, 500, new(490031417, 10))],
            RewardTemplates: ImmutableDictionary<uint, LocalItemTemplate>.Empty.Add(490031417, coinTpl));

        var offers = cat.DrawOfferBuffCards(new Random(42));
        if (offers.Length != 9 || offers.Any(c => c <= 0 || c == 18) || offers.Distinct().Count() != 9)
            throw new Exception($"DrawOfferBuffCards should draw 9 unique non-18 cards: [{string.Join(',', offers)}]");

        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.FromHours(8));
        var acc = Account();
        var assets = new LocalAssetsSnapshot(acc.OwnerGuid, 1, 1, 1, []);

        var (p1, _) = Client110NightmareCloisterRules.Plan(
            new(1, Client110NightmareOperation.EnterTown181), acc, assets, Client110NightmareCloisterState.Empty, cat, null, now);
        if (p1 is null || !p1.Next.GetMission(0).IsCompleted)
            throw new Exception("EnterTown181 should complete mission 0");

        // Claim mission 0 (+500 exp triggers step 1 milestone 500 automatically)
        var (p2, _) = Client110NightmareCloisterRules.Plan(
            new(2, Client110NightmareOperation.ClaimBookMission, MissionId: 0), acc, assets, p1.Next, cat, null, now);
        if (p2 is null || !p2.AssetsChanged || !p2.Next.ClaimedExpRewardKeys.Contains("1:500"))
            throw new Exception("ClaimBookMission should auto-grant step 1 goal 500 milestone");

        var withoutRun = Client110NightmareCloisterRules.Plan(
            new(99, Client110NightmareOperation.FinishResult, ClearFloor: 15),
            acc, p2.Assets!, p2.Next, cat, null, now);
        Check.True(withoutRun.Plan is null, "A result without an active nightmare challenge cannot award growth");

        var run = Run(acc, cleared: false);
        run = run with { Room = run.Definition!.Rooms[4] };
        var buff = cat.OffersFor(run.RunId)[0];
        var selection = new Client110NightmareCloisterCommand(2, Client110NightmareOperation.SelectBuff,
            RunId: run.RunId, BuffCardIndex: buff);
        var selected = Client110NightmareCloisterRules.Plan(selection, acc, p2.Assets!, p2.Next, cat, null, now, run).Plan!;
        Check.True(selected.Next.Challenge!.SelectedCards.SequenceEqual(new[] { buff }));
        Check.True(Client110NightmareCloisterRules.Plan(selection, acc, p2.Assets!, selected.Next, cat, null, now, run).Plan is null);
        run = run with { Room = run.Definition!.Rooms[15], DungeonCleared = true };
        var result = new Client110NightmareCloisterCommand(3, Client110NightmareOperation.FinishResult,
            RunId: run.RunId, CounterRatePermille: 800, CounterSuccessCount: 24, CounterTotalCount: 30, ClearFloor: 15);
        foreach (var wrong in new[] { run with { CharacterId = 90 }, run with { Epoch = 2 }, run with { RunId = Guid.NewGuid() },
            run with { Phase = LocalDungeonPhase.Selecting }, run with { DungeonCleared = false },
            run with { Definition = run.Definition! with { Id = 900u } } })
            Check.True(Client110NightmareCloisterRules.Plan(result, acc, p2.Assets!, selected.Next, cat, null, now, wrong).Plan is null);
        // Finish 15F (EffectiveMaxClearFloor = 16 - 1 = 15) -> gets time bonus -> Rank 9 + 40 growth points + BreakCount preserved
        var (p3, _) = Client110NightmareCloisterRules.Plan(
            result, acc, p2.Assets!, selected.Next, cat, null, now, run);
        if (p3 is null || p3.ResultSummary is not { Rank: 9, ClearFloor: 15, BreakCount: 24, GainedGrowthPoint: 40, IsNewRecord: true } || !p3.Next.GetMission(7).IsCompleted)
            throw new Exception("FinishResult 15F should trigger time bonus, grant Rank 9 + 40 growth points + preserve BreakCount + complete mission 7");

        // 0F early retreat must not overwrite best record or grant points
        var retreat = result with { Retreat = true, Sequence = 4 };
        var replay = Client110NightmareCloisterRules.Plan(retreat, acc, p2.Assets!, p3.Next, cat, null, now, run).Plan!;
        Check.True(replay.ResultSummary == p3.ResultSummary && replay.Next.TotalGrowthPoints == 40
            && replay.Next.OperationSequence == p3.Next.OperationSequence);
        Check.True(Client110NightmareCloisterRules.Plan(selection, acc, p2.Assets!, p3.Next, cat, null, now, run).Plan is null);

        var freshRun = Run(acc, cleared: false);
        var (pZero, _) = Client110NightmareCloisterRules.Plan(
            new(4, Client110NightmareOperation.FinishResult, RunId: freshRun.RunId, Retreat: true),
            acc, p2.Assets!, p3.Next, cat, null, now, freshRun);
        if (pZero is null || pZero.ResultSummary is not { ClearFloor: 0, GainedGrowthPoint: 0, IsNewRecord: false } || pZero.Next.BestFloor != 15)
            throw new Exception("0F retreat should settle cleanly without overwriting existing best record");

        // Growth points over-spend rejected, valid save accepted, reset refunds all
        var (pOver, _) = Client110NightmareCloisterRules.Plan(
            new(5, Client110NightmareOperation.UpdateGrowthPoints, GrowthAction: 1, GrowthSlots: [50, 0, 0, 0, 0, 0, 0]),
            acc, p2.Assets!, pZero.Next, cat, null, now);
        if (pOver is not null)
            throw new Exception("Over-spend growth points must be rejected");

        var (pSave, _) = Client110NightmareCloisterRules.Plan(
            new(6, Client110NightmareOperation.UpdateGrowthPoints, GrowthAction: 1, GrowthSlots: [15, 10, 0, 0, 0, 0, 0]),
            acc, p2.Assets!, pZero.Next, cat, null, now);
        if (pSave is null || pSave.Next.RemainingGrowthPoints != 15)
            throw new Exception("Save growth points failed");

        var (pReset, _) = Client110NightmareCloisterRules.Plan(
            new(7, Client110NightmareOperation.UpdateGrowthPoints, GrowthAction: 2),
            acc, p2.Assets!, pSave.Next, cat, null, now);
        if (pReset is null || pReset.Next.RemainingGrowthPoints != 40)
            throw new Exception("Reset growth points failed");

        // Weekly rotation next Thursday
        var nextWeek = Client110NightmareCloisterRules.ApplyPeriodicResets(pReset.Next, cat, now.AddDays(7));
        if (nextWeek.WeekRotationIndex == pReset.Next.WeekRotationIndex || nextWeek.WeeklyGrowthEarned != 0 || nextWeek.TotalGrowthPoints != 40)
            throw new Exception("Weekly rotation reset mismatch");

        return Task.CompletedTask;
    }
}
