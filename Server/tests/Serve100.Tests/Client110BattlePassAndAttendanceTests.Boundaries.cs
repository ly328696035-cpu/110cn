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
    }

    private static IEnumerable<(string, Func<Task>)> BoundaryCases()
    {
        yield break;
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
}
