using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;
using Op = Serve100.Game.Client110AttendanceOperation;
using State = Serve100.Game.Client110AttendanceEventsState;
using Rules = Serve100.Game.Client110AttendanceEventsRules;
using Catalog = Serve100.Game.Client110AttendanceEventCatalogData;
using Request = Serve100.Game.Client110AttendanceEventsCommand;
using View = Serve100.Host.Client110AttendanceEventsModule;

namespace Serve100.Tests;

internal static partial class Client110BattlePassAndAttendanceTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 8, 12, 0, 0, TimeSpan.FromHours(8));
    public static IEnumerable<(string, Func<Task>)> AttendanceStorageCases() => DatabaseCases();

    private static IEnumerable<(string, Func<Task>)> DatabaseCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
            yield return ("110CN C507 mileage MySQL debit rollback, cold read and character ownership", () => MileageStorage(pvf, profile));
        yield return ("110CN B776 MySQL early claim does not consume online time", () => OnlineRetry(true));
        yield return ("110CN B776 MySQL successful timer counted once", () => OnlineRetry(false));
        yield return ("110CN B777 MySQL daily contract persists after cold read", () => ContractStorage(true));
        yield return ("110CN B777 MySQL ordinary daily item persists", () => ContractStorage(false));
    }

    private static IEnumerable<(string, Func<Task>)> BoundaryCases()
    {
        yield return ("110CN B778 mail fallback does not leak staged inventory", () => ContractFallback(true));
        yield return ("110CN B778 ordinary contract converted once", () => ContractFallback(false));
        yield return ("110CN B779 stale upgrade hint cannot consume material", () => CargoHint(true));
        yield return ("110CN B779 catalog voucher upgrades cargo", () => CargoHint(false));
        yield return ("110CN B780 stale points cannot convert unrelated item", () => MileageHint(true));
        yield return ("110CN B780 known points use catalog", () => MileageHint(false));
        yield return ("110CN B781 partial points debit refused", () => MileageRoom(true));
        yield return ("110CN B781 exact points capacity accepted", () => MileageRoom(false));
        yield return ("110CN B782 underlevel certificate preserved", () => TicketLevel(true));
        yield return ("110CN B782 qualified certificate activates", () => TicketLevel(false));
        yield return ("110CN B783 second week after first week bonus", () => AdvanceWeek(true));
        yield return ("110CN B783 second week after ordinary first", () => AdvanceWeek(false));
        yield return ("110CN B784 short weekly catalog cannot offer phantom tier", () => WeekLimit(true));
        yield return ("110CN B784 full weekly catalog still offers", () => WeekLimit(false));
        yield return ("110CN B785 changed large clear limit cannot wrap", () => BonusThreshold(true));
        yield return ("110CN B785 eight clears enable bonus", () => BonusThreshold(false));
        yield return ("110CN B786 capped clears avoid revision churn", () => CappedClears(true));
        yield return ("110CN B786 last recorded clear", () => CappedClears(false));
        yield return ("110CN B787 missing weekly struct rejected", () => WeeklyShape(true));
        yield return ("110CN B787 padded weekly struct accepted", () => WeeklyShape(false));
        yield return ("110CN B788 fourth cumulative tier badge", () => DailyBadge(true));
        yield return ("110CN B788 third cumulative tier badge", () => DailyBadge(false));
        yield return ("110CN B789 old completed mission cannot light badge", () => MissionBadge(true));
        yield return ("110CN B789 live daily mission badge", () => MissionBadge(false));
        yield return ("110CN B790 oversized history projects and refuses further growth", () => ReadLimit(true));
        yield return ("110CN B790 last readable event ID", () => ReadLimit(false));
        yield return ("110CN B791 unknown action and invalid tab preserve preferences", () => TabValidity(true));
        yield return ("110CN B791 switch to last tab", () => TabValidity(false));
        yield return ("110CN B792 repeat dismissal is read only", () => DismissOnce(true));
        yield return ("110CN B792 new dismissal advances operation", () => DismissOnce(false));
        yield return ("110CN B793 inactive event cannot consume read slot", () => ActiveDismissal(true));
        yield return ("110CN B793 enabled event routed", () => ActiveDismissal(false));
        yield return ("110CN B794 long session cannot unlock the first tier twice", LongTimer);
        yield return ("110CN B794 calendar visit preserves pending time across day reset", CalendarBeforeTimer);
        yield return ("110CN B794 online interval spans reset at six", () => ResetTime(true));
        yield return ("110CN B794 same day online seconds counted", () => ResetTime(false));
        yield return ("110CN B795 backward clock cannot reset claimed mask", () => ClockRollback(true));
        yield return ("110CN B795 normal next day resets mask", () => ClockRollback(false));
        yield return ("110CN B796 missing schedule cannot mint eligible days", () => AbsentTimer(true));
        yield return ("110CN B796 configured one-hour timer counts", () => AbsentTimer(false));
        yield return ("110CN B797 failed timer persistence cannot report sync success", () => TimerStatus(true));
        yield return ("110CN B797 successful sync classification", () => TimerStatus(false));
        yield return ("110CN B798 partial second cannot unlock early", () => TimerPrecision(true));
        yield return ("110CN B798 whole second duration retained", () => TimerPrecision(false));
        yield return ("110CN B799 unrepresentable tier cannot alias first bit", () => TimerBits(true));
        yield return ("110CN B799 last representable tier remains claimable", () => TimerBits(false));
        yield return ("110CN B800 conflicting grant cannot silently replace original", () => DailyConflict(true));
        yield return ("110CN B800 identical day rows collapse", () => DailyConflict(false));
    }

    private sealed record Enter(LocalAccountSnapshot Account, LocalAssetsSnapshot Assets) : SessionCommand;
    private sealed class Entry : ICommandExecutor
    {
        internal ICommandExecutor Next = new FoundationExecutor();
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is Enter enter
                ? ValueTask.FromResult(new CommandEffect("Enter", new LocalSocialOutcome("Seed", [enter.Account, enter.Assets])))
                : Next.ExecuteAsync(command, context, token);
    }

    private static async Task OnlineRetry(bool edge)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var entry = new Entry();
        await using var session = new GameSession(8, entry);
        await using var f = await LocalGuildGrowthMySqlTests.Fixture.Create(token, owner: session.Id);
        var now = Noon;
        var catalog = Catalog.Empty with { HoneyTime313 = new([new(900, new(490033728, 1))], []) };
        entry.Next = new Client110AttendanceEventsExecutor(f.Store, f.Store, catalog, null, null, new FoundationExecutor(), () => now);
        await session.SubmitAsync(new Enter(f.Account, f.Assets), token);
        var ctx = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var calendar = Client110FestivalCatalog.Parse(
            """{"schemaVersion":1,"enabledEvents":[{"eventId":313,"code":"honey","name":"Honey","enabled":true}]}""");
        ValueTask<RouteResult> RequestTime(ushort seq, int action) =>
            View.HandleHoneyTime680Async(new(313, action), seq, ctx, catalog, calendar, null, () => now, token);
        await RequestTime(1, 0);
        now = Noon.AddSeconds(600);
        var first = await RequestTime(2, edge ? 1 : 0);
        Check.Equal(edge ? "Client110HoneyTimeRejected" : "Client110HoneyTimeSynced", first.Outcome);
        now = Noon.AddSeconds(900);
        await RequestTime(3, 0);
        var saved = await f.Store.ReadClient110AttendanceEventsAsync(f.Account, token);
        Check.Equal(900, saved!.HoneyTime313.DailyOnlineSeconds);
        Check.Equal(1, saved.HoneyTime313.PeriodDays);
        Check.Equal(f.Assets.Revision, session.Snapshot.Get<LocalAssetsSnapshot>()!.Revision);
    }

    private static async Task MileageStorage(string pvf, string profile)
    {
        using var resources = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var templates = new LocalPvfItemTemplates(resources);
        var catalog = Client110AttendanceEventCatalog.Load(resources, templates);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var db = await MySqlTestDatabase.CreateAsync(token);
        await using var lease = await MySqlLocalEntryTests.Activate(db);
        var store = new MySqlStateStore(lease);
        LocalAccountSnapshot account;
        using (var login = await store.PrepareLoginAsync(Guid.NewGuid(), "cloud:301", token))
        { login.Commit(); account = login.Proposed; }
        using (var list = await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.CharacterList }, false, token))
        { list.Commit(); account = list.Proposed; }
        foreach (string name in new[] { "MileageOne", "MileageTwo" })
        {
            using var create = await store.PrepareCreateAsync(account, name,
                new(0, new(ImmutableDictionary<string, long>.Empty.Add("inventory_limit", 10000)), new string('A', 64)), 1, token);
            create.Commit();
            account = create.Proposed;
        }
        var first = account.Characters.First();
        var other = account.Characters.Last();
        Check.True(first.Id != other.Id);
        using (var select = await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.TownReady, Selected = first }, false, token))
        { select.Commit(); account = select.Proposed; }
        var assets = await store.ReadAssetsAsync(account, token);
        var now = DateTimeOffset.UtcNow;
        var grant = LocalGiftBoxRules.Grant(templates.Get(10341798)!, 1, now);
        using (var seed = await store.PrepareGameplayChangeAsync(account, assets, account.Selected!,
            LocalAssetMutations.PlanGrant(account, assets, [grant]), token))
        { seed.Commit(); account = seed.ProposedAccount; assets = seed.ProposedAssets; }
        var voucher = assets.Items.Single(r => r.Template.TemplateId == 10341798);
        var plan = Rules.Plan(account, assets, null, new(1, Op.AddFatigueMileage, voucher.Slot, 999), catalog, null, templates, now);
        using (var abandoned = await store.PrepareClient110AttendanceEventsAsync(account, assets, plan, token)) { }
        Check.True((await store.ReadAssetsAsync(account, token)).Items.Any(r => LocalItemRules.Same(r, voucher)));
        Check.True(await store.ReadClient110AttendanceEventsAsync(account, token) is null);

        var original = account;
        using (var write = await store.PrepareClient110AttendanceEventsAsync(account, assets, plan, token))
        { write.Commit(); account = write.ProposedAccount; }
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            using var stale = await store.PrepareClient110AttendanceEventsAsync(original, assets, plan, token);
        });
        await db.Factory.ClearPoolAsync();
        var cold = new MySqlStateStore(lease);
        var reloaded = await cold.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, token);
        Check.True((await cold.ReadAssetsAsync(reloaded, token)).Items.All(r => r.InstanceId != voucher.InstanceId));
        var state = await cold.ReadClient110AttendanceEventsAsync(reloaded, token);
        Check.Equal(50u, state!.GetCharacterFatigueMileage(first.Id));
        Check.Equal(0u, state.GetCharacterFatigueMileage(other.Id));
        Check.Equal(1L, state.OperationSequence);
    }

    private static async Task ContractStorage(bool edge)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var f = await LocalGuildGrowthMySqlTests.Fixture.Create(token);
        uint id = edge ? 480070777u : 480070778u;
        if (edge) LocalContractRegistry.Register(id, new(LocalPremiumRules.Growth, 1));
        var catalog = Catalog.Empty with { Daily2370 = new(false, [new(id, 1)], []) };
        var plan = Rules.Plan(f.Account, f.Assets, null, new(1, Op.Daily2370Claim), catalog, null, new StubItemTemplates(), Noon);
        using var write = await f.Store.PrepareClient110AttendanceEventsAsync(f.Account, f.Assets, plan, token);
        write.Commit();
        await f.Database.Factory.ClearPoolAsync();
        var restored = await f.Store.ReadAssetsAsync(write.ProposedAccount, token);
        Check.Equal(edge ? Noon.ToUnixTimeSeconds() + 86400 : 0L, restored.Premium.GrowthExpiresAt);
        Check.Equal(!edge, restored.Items.Any(row => row.Template.TemplateId == id));
        Check.Equal(1, (await f.Store.ReadClient110AttendanceEventsAsync(f.Account, token))!.Daily2370.AccumulatedDays);
    }

    private static Client110AttendanceEventsPlan MakePlan(Request request, Catalog? catalog = null, State? state = null)
    {
        var (account, assets, templates) = BuildSampleActor(Noon);
        return Rules.Plan(account, assets, state, request, catalog ?? Catalog.Empty, null, templates, Noon);
    }

    private static Task ContractFallback(bool edge)
    {
        const uint id = 480070779;
        LocalContractRegistry.Register(id, new(LocalPremiumRules.Growth, 365));
        var catalog = Catalog.Empty with { Daily2370 = new(false, [new(id, edge ? 100u : 1u)], []) };
        var plan = MakePlan(new(1, Op.Daily2370Claim), catalog);
        Check.Equal(edge, plan.MailDelivered);
        Check.True(!plan.Assets.Items.Any(row => row.Template.TemplateId == id));
        Check.Equal(!edge, plan.Assets.Premium.GrowthExpiresAt > 0);
        return Task.CompletedTask;
    }

    private static Client110AttendanceEventsPlan UseItem(Op operation, uint id, int hint, uint prior = 0, byte minimum = 1)
    {
        var (account, assets, templates) = BuildSampleActor(Noon);
        var template = MakeStackableTemplate(id) with { MinimumLevel = minimum };
        var grant = LocalGiftBoxRules.Grant(template, 1, Noon);
        var bag = Materialize(LocalAssetMutations.PlanGrant(account, assets, [grant])) with { AccountCargoCapacity = 8 };
        var slot = bag.Items.Single(x => x.Template.TemplateId == id).Slot;
        var state = State.Empty with { CharacterFatigueMileage = ImmutableDictionary<string, uint>.Empty.Add("1", prior) };
        var cargo = new LocalAccountCargoDefinition(60, [new(8, 16, 100_000_000, 0, 0, 1000, -1)]);
        return Rules.Plan(account, bag, state, new(1, operation, slot, hint), Catalog.Empty,
            operation == Op.BattlePassTicketActivate ? BuildSample110BattlePassDefinition() : null, templates, Noon, cargo);
    }

    private static Task CargoHint(bool edge)
    {
        if (edge) Check.Throws<InvalidDataException>(() => UseItem(Op.AccountCargoVoucherUpgrade, 490033665, 1));
        else Check.True(UseItem(Op.AccountCargoVoucherUpgrade, 490714210, 1).AccountCargoUpgraded);
        return Task.CompletedTask;
    }

    private static Task MileageHint(bool edge)
    {
        if (edge) Check.Throws<InvalidDataException>(() => UseItem(Op.AddFatigueMileage, 490033665, 30));
        else Check.Equal(30u, UseItem(Op.AddFatigueMileage, 490031252, 30).Next.GetCharacterFatigueMileage(1));
        return Task.CompletedTask;
    }

    private static Task MileageRoom(bool edge)
    {
        if (edge) Check.Throws<InvalidDataException>(() => UseItem(Op.AddFatigueMileage, 490031252, 0, uint.MaxValue - 29));
        else Check.Equal(uint.MaxValue, UseItem(Op.AddFatigueMileage, 490031252, 0, uint.MaxValue - 30).Next.GetCharacterFatigueMileage(1));
        return Task.CompletedTask;
    }

    private static Task TicketLevel(bool edge)
    {
        if (edge) Check.Throws<InvalidDataException>(() => UseItem(Op.BattlePassTicketActivate, 490714125, 243, minimum: 111));
        else Check.True(UseItem(Op.BattlePassTicketActivate, 490714125, 243, minimum: 110).Assets.Premium.BattlePass.Advanced);
        return Task.CompletedTask;
    }

    private static readonly Client110WeeklyAttendanceConfig WeekConfig = new(7, 4, 20, 3,
        Enumerable.Repeat(new Client110EventRewardGrant(490031252, 1), 7).ToImmutableArray(), [], null);

    private static State WeekState(int clears)
        => Rules.NormalizeForTime(null, Catalog.Empty, null, Noon) with
        {
            Weekly2208 = new(Rules.ThursdayWeekPeriod(Noon), Rules.ThursdayWeekPeriod(Noon),
                DungeonClearCount: clears, AttendedWeekIndices: [])
        };

    private static Task AdvanceWeek(bool edge)
    {
        var start = Rules.ThursdayWeekPeriod(Noon) - 7 * 86400;
        var state = WeekState(4) with { Weekly2208 = WeekState(4).Weekly2208 with
        {
            SeasonStartWeekPeriod = start, TotalAttendedWeeks = edge ? 2 : 1, BonusUsedCount = edge ? 1 : 0,
            WeeklyClaimedMask = edge ? 6u : 2u, AttendedWeekIndices = edge ? [1, 2] : [1]
        } };
        var result = MakePlan(new(1, Op.Weekly2208Attend), Catalog.Empty with { Weekly2208 = WeekConfig }, state).Next.Weekly2208;
        Check.Equal(edge ? 14u : 6u, result.WeeklyClaimedMask);
        Check.Equal(result.TotalAttendedWeeks, result.AttendedWeekIndices.Distinct().Count());
        return Task.CompletedTask;
    }

    private static Task WeekLimit(bool edge)
    {
        var state = WeekState(4);
        var cfg = edge ? WeekConfig with { WeeklyRewards = [WeekConfig.WeeklyRewards[0]] } : WeekConfig;
        var w = state.Weekly2208 with { TotalAttendedWeeks = 1, WeeklyClaimedMask = 2, AttendedWeekIndices = [1] };
        Check.Equal(!edge, View.ToWeekly2208Notice(state with { Weekly2208 = w }, cfg, Noon).CanAttend);
        return Task.CompletedTask;
    }

    private static Task BonusThreshold(bool edge)
    {
        var cfg = WeekConfig with { RequiredDungeonClears = edge ? 1_200_000_000 : 4 };
        var state = WeekState(8);
        state = state with { Weekly2208 = state.Weekly2208 with
            { TotalAttendedWeeks = 1, AttendedThisWeek = true, WeeklyClaimedMask = 2, AttendedWeekIndices = [1] } };
        Client110AttendanceEventsPlan Bonus() => MakePlan(new(1, Op.Weekly2208Attend), Catalog.Empty with { Weekly2208 = cfg }, state);
        if (edge) Check.Throws<InvalidDataException>(() => Bonus());
        else Check.Equal(2, Bonus().Next.Weekly2208.TotalAttendedWeeks);
        Check.Equal(!edge, View.ToWeekly2208Notice(state, cfg, Noon).CanAttend);
        return Task.CompletedTask;
    }

    private static Task CappedClears(bool edge)
    {
        var plan = MakePlan(new(1, Op.Weekly2208DungeonClear), Catalog.Empty with { Weekly2208 = WeekConfig }, WeekState(edge ? 999 : 998));
        Check.Equal(999, plan.Next.Weekly2208.DungeonClearCount);
        Check.Equal(edge ? 0L : 1L, plan.Next.OperationSequence);
        return Task.CompletedTask;
    }

    private static Task WeeklyShape(bool edge)
    {
        if (edge) Check.Throws<ProtocolException>(() => Client110AttendanceEventPackets.ReadWeeklyAttendance1107([]));
        else
        {
            Client110AttendanceEventPackets.ReadWeeklyAttendance1107(new byte[13]);
            Client110AttendanceEventPackets.ReadWeeklyAttendance1107(new byte[16]);
        }
        return Task.CompletedTask;
    }

    private static Task DailyBadge(bool edge)
    {
        var tiers = Enumerable.Range(1, edge ? 4 : 3).Select(i => new Client110DailyAccumulateReward(i, new(490033665, 1)));
        var cfg = Catalog.Empty with { Daily2370 = new(false, Enumerable.Repeat(new Client110EventRewardGrant(490033665, 1), 5).ToImmutableArray(), tiers.ToImmutableArray()) };
        var state = State.Empty with { Daily2370 = new(Rules.DayPeriod(Noon), 4, edge ? 7u : 3u) };
        var notice = View.ToEventCenterNotice(state, cfg, null, BuildSampleActor(Noon).Account, new HashSet<ushort> { 2370 }, Noon);
        Check.Equal((byte)1, notice[2]);
        return Task.CompletedTask;
    }

    private static Task MissionBadge(bool edge)
    {
        var pass = BuildSample110BattlePassDefinition();
        var m = pass.Missions.Values.First();
        var missions = new LocalBattlePassMissionState { DailyPeriod = Rules.DayPeriod(Noon) - (edge ? 86400 : 0), Daily = [new(m.Id, m.Target)] };
        var account = BuildSampleActor(Noon).Account;
        var progress = account.Premium.BattlePass with { Season = pass.ResourceHash, MissionState = missions };
        account = account with { Premium = account.Premium with { BattlePass = progress } };
        var notice = View.ToEventCenterNotice(State.Empty, Catalog.Empty, pass, account, new HashSet<ushort> { 10014 }, Noon);
        Check.Equal(edge ? (byte)0 : (byte)1, notice[2]);
        return Task.CompletedTask;
    }

    private static Task ReadLimit(bool edge)
    {
        var state = WeekState(0) with { EventCenter = new(0, Enumerable.Range(1, edge ? 256 : 254).Select(i => (uint)i).ToImmutableArray()) };
        var notice = View.ToEventCenterNotice(state, Catalog.Empty, null, BuildSampleActor(Noon).Account, new HashSet<ushort> { 220 }, Noon);
        Check.Equal((byte)(edge ? 1 : 254), notice[3]);
        Client110AttendanceEventsPlan Dismiss() => MakePlan(new(1, Op.EventCenterAction, 2, 313), state: state);
        if (edge) Check.Throws<InvalidDataException>(() => Dismiss());
        else Check.Equal(255, Dismiss().Next.EventCenter.DismissedRedDots.Length);
        return Task.CompletedTask;
    }

    private static Task TabValidity(bool edge)
    {
        var state = WeekState(0) with { EventCenter = new(2, []) };
        if (edge)
        {
            Check.Throws<InvalidDataException>(() => MakePlan(new(1, Op.EventCenterAction, 0, 4), state: state));
            Check.Throws<InvalidDataException>(() => MakePlan(new(1, Op.EventCenterAction, 9), state: state));
            Check.Throws<InvalidDataException>(() => MakePlan(new(1, Op.EventCenterAction, 2, 65536), state: state));
        }
        else Check.Equal((ushort)3, MakePlan(new(1, Op.EventCenterAction, 0, 3), state: state).Next.EventCenter.LastTabType);
        return Task.CompletedTask;
    }

    private static Task DismissOnce(bool edge)
    {
        var state = WeekState(0) with { EventCenter = new(0, edge ? [313u] : []) };
        var plan = MakePlan(new(1, Op.EventCenterAction, 2, 313), state: state);
        Check.Equal(313u, plan.Next.EventCenter.DismissedRedDots.Single());
        Check.Equal(edge ? 0L : 1L, plan.Next.OperationSequence);
        return Task.CompletedTask;
    }

    private static readonly Client110FestivalCatalog Calendar = Client110FestivalCatalog.Parse(
        """{"schemaVersion":1,"enabledEvents":[{"eventId":313,"code":"honey","name":"Honey","enabled":true}]}""");

    private sealed class Recorder : ICommandExecutor
    {
        internal List<Request> Commands { get; } = [];
        internal bool Reject;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
        {
            var request = (Request)command;
            Commands.Add(request);
            var outcome = new Client110AttendanceEventsOutcome(!Reject, State.Empty, Reject ? "PersistenceFailure" : null,
                Account: context.Snapshot.Get<LocalAccountSnapshot>());
            return ValueTask.FromResult(new CommandEffect("Events", outcome));
        }
    }

    private static async Task WithCalendar(Func<RouteContext, Recorder, Task> test)
    {
        var recorder = new Recorder();
        await using var session = new GameSession(8, new Entry { Next = recorder });
        var (account, assets, _) = BuildSampleActor(Noon);
        await session.SubmitAsync(new Enter(account with { OwnerGuid = session.Id }, assets with { Owner = session.Id }), default);
        var ctx = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true };
        await test(ctx, recorder);
    }

    private static Task ActiveDismissal(bool edge) => WithCalendar(async (ctx, recorder) =>
    {
        var handler = View.CommandRoutes(Catalog.Empty, Calendar, null, () => Noon).Single(r => r.Key.Opcode == 2153).Value;
        var bytes = new byte[21];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(13), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(17), edge ? 9999 : 313);
        await handler.HandleAsync(LocalGuildGrowthHostTests.Packet(2153, 11, bytes), ctx, default);
        Check.Equal(edge ? 0 : 1, recorder.Commands.Count);
    });

    private static Task LongTimer() => WithCalendar(async (ctx, recorder) =>
    {
        var cfg = Catalog.Empty with { HoneyTime313 = new([new(900, new(490033728, 1))], []) };
        var at = Noon.AddHours(-11);
        ValueTask<RouteResult> Sync() => View.HandleHoneyTime680Async(new(313, 0), 1, ctx, cfg, Calendar, null, () => at, default);
        await Sync();
        var state = Rules.NormalizeForTime(null, cfg, null, at);
        at = Noon.AddHours(-6).AddMinutes(10);
        for (int i = 0; i < 2; ++i)
        {
            await Sync();
            state = Rules.NormalizeForTime(state, cfg, null, at, recorder.Commands.Last().AddOnlineSeconds);
            Check.Equal(600, state.HoneyTime313.DailyOnlineSeconds);
            Check.True(!Rules.HasClaimableHoneyTime(state.HoneyTime313, cfg.HoneyTime313!));
        }
        Check.Equal(1, state.HoneyTime313.PeriodDays);
    });

    private static Task CalendarBeforeTimer()
    {
        var cfg = Catalog.Empty with { HoneyTime313 = new([new(3600, new(490033728, 1))], []) };
        var prior = State.Empty with { HoneyTime313 = new(Rules.DayPeriod(Noon) - 86400, 3570) };
        var (account, assets, templates) = BuildSampleActor(Noon);
        var reset = Noon.AddHours(-6);
        var tab = Rules.Plan(account, assets, prior, new(1, Op.EventCenterAction, 0, 1), cfg, null, templates, reset.AddSeconds(5));
        var sync = Rules.Plan(account, assets, tab.Next, new(2, Op.HoneyTime313Sync, AddOnlineSeconds: 60), cfg, null, templates, reset.AddSeconds(30));
        Check.Equal(30, sync.Next.HoneyTime313.DailyOnlineSeconds);
        Check.Equal(1, sync.Next.HoneyTime313.PeriodDays);
        return Task.CompletedTask;
    }

    private static Task ResetTime(bool edge)
    {
        var cfg = Catalog.Empty with { HoneyTime313 = new([new(900, new(490033728, 1))], []) };
        long today = Rules.DayPeriod(Noon);
        var state = State.Empty with { HoneyTime313 = new(edge ? today - 86400 : today, 870) };
        var result = Rules.NormalizeForTime(state, cfg, null, edge ? Noon.AddHours(-6).AddSeconds(30) : Noon, 60).HoneyTime313;
        Check.Equal(edge ? 30 : 930, result.DailyOnlineSeconds);
        Check.Equal(1, result.PeriodDays);
        Check.Equal(edge ? today - 86400 : today, result.LastPeriodCountDay);
        return Task.CompletedTask;
    }

    private static Task ClockRollback(bool edge)
    {
        var saved = State.Empty with { HoneyTime313 = new(Rules.DayPeriod(Noon) + (edge ? 86400 : -86400), 900, 1) };
        if (edge)
        {
            Check.Throws<InvalidDataException>(() => MakePlan(new(1, Op.HoneyTime313Sync), state: saved));
            Check.Equal(1u, Rules.NormalizeForTime(saved, Catalog.Empty, null, Noon).HoneyTime313.DailyClaimedMask);
        }
        else Check.Equal(0u, MakePlan(new(1, Op.Sync), state: saved).Next.HoneyTime313.DailyClaimedMask);
        return Task.CompletedTask;
    }

    private static Task AbsentTimer(bool edge)
    {
        var cfg = edge ? Catalog.Empty : Catalog.Empty with { HoneyTime313 = new([new(3600, new(490033728, 1))], []) };
        var state = Rules.NormalizeForTime(null, cfg, null, Noon, 3600);
        Check.Equal(edge ? 0 : 1, state.HoneyTime313.PeriodDays);
        return Task.CompletedTask;
    }

    private static Task TimerStatus(bool edge) => WithCalendar(async (ctx, recorder) =>
    {
        recorder.Reject = edge;
        var cfg = Catalog.Empty with { HoneyTime313 = new([new(900, new(490033728, 1))], []) };
        var result = await View.HandleHoneyTime680Async(new(313, 0), 2, ctx, cfg, Calendar, null, () => Noon, default);
        Check.Equal(edge ? "Client110HoneyTimeRejected" : "Client110HoneyTimeSynced", result.Outcome);
        Check.Equal(edge ? "PersistenceFailure" : null, result.Detail);
    });

    private static Client110HoneyTimeConfig ParseTimer(int count, int ms)
    {
        var rows = Enumerable.Range(1, count).Select(i => $"{i} 490033728 1 {ms} `true` `true`");
        return Client110AttendanceEventCatalog.ParseHoneyTime313(
            "[daily reward items]\n" + string.Join("\n", rows) + "\n[/daily reward items]");
    }

    private static Task TimerPrecision(bool edge)
    {
        var cfg = ParseTimer(1, edge ? 1500 : 1000);
        Check.Equal(!edge, Rules.HasClaimableHoneyTime(new(DailyOnlineSeconds: 1), cfg));
        Check.True(Rules.HasClaimableHoneyTime(new(DailyOnlineSeconds: 2), cfg));
        return Task.CompletedTask;
    }

    private static Task TimerBits(bool edge)
    {
        if (edge) Check.Throws<InvalidDataException>(() => ParseTimer(33, 1000));
        else Check.True(Rules.HasClaimableHoneyTime(new(DailyOnlineSeconds: 32, DailyClaimedMask: 0x7fffffffu), ParseTimer(32, 1000)));
        return Task.CompletedTask;
    }

    private static Task DailyConflict(bool edge)
    {
        string text = "[daily attendance reward]\n1 490033665 1 0\n1 490033665 " + (edge ? "2" : "1") + " 0\n[/daily attendance reward]";
        if (edge) Check.Throws<InvalidDataException>(() => Client110AttendanceEventCatalog.ParseDaily2370(text));
        else Check.Equal(1u, Client110AttendanceEventCatalog.ParseDaily2370(text).DailyRewards.Single().Count);
        return Task.CompletedTask;
    }
}
