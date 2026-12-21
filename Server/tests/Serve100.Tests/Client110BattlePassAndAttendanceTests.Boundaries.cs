using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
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
        yield return ("110CN B776 MySQL early claim does not consume online time", () => OnlineRetry(true));
        yield return ("110CN B776 MySQL successful timer counted once", () => OnlineRetry(false));
        yield return ("110CN B777 MySQL daily contract persists after cold read", () => ContractStorage(true));
        yield return ("110CN B777 MySQL ordinary daily item persists", () => ContractStorage(false));
    }

    private static IEnumerable<(string, Func<Task>)> BoundaryCases()
    {
        yield return ("110CN B778 mail fallback does not leak staged inventory", () => ContractFallback(true));
        yield return ("110CN B778 ordinary contract converted once", () => ContractFallback(false));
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
}
