using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110LegionPreBakalTests
{
    private sealed class WeeklyEntriesProbe(long initialWeek) : IClient110LegionEntryStore
    {
        private readonly InMemoryClient110AdvancedDungeonStore _entries = new();
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public bool FailWrite { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Client110LegionEntries> ReadLegionEntriesAsync(
            string account, ushort id, long week, CancellationToken token)
        {
            Reads++;
            var entry = await _entries.ReadLegionEntriesAsync(account, id, week, token);
            return week == initialWeek ? entry with { Ispins = 1, Cloister = 2, Dusky = 3 } : entry;
        }

        public async Task<ImmutableDictionary<ushort, Client110LegionEntries>> EnterPreBakalAsync(
            ImmutableArray<LocalAccountSnapshot> members, Guid attempt, long week, int limit,
            Func<DateTimeOffset> clock, CancellationToken token)
        {
            if (FailWrite) throw new IOException("Synthetic Pre-Bakal admission failure");
            var result = await _entries.EnterPreBakalAsync(members, attempt, week, limit, clock, token);
            Writes++;
            Entered.TrySetResult();
            return result;
        }
    }

    private static async Task StrictWeeklyEntryRoutes()
    {
        var catalog = Client110LegionBakalCatalog.Default;
        var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
        var week = Client110LegionEntries.CurrentWeek(now);
        var probe = new WeeklyEntriesProbe(week);

        async Task<ModuleHarness> Open(bool strict = true, int countdown = 0)
        {
            var harness = await CreateHarnessAsync(83, 161, catalog, strict,
                innerFallback: (_, _) => ValueTask.FromResult(new RouteResult("PassThrough")),
                clock: () => now, entryStore: probe, countdownMs: countdown);
            var account = harness.Session.Snapshot.Get<LocalAccountSnapshot>()!;
            var ch = account.Selected!;
            ch = ch with { Stats = new(ch.Stats.Values.SetItem("fame", 100000)) };
            await harness.Session.SubmitAsync(new SeedStateCommand(account with { Characters = [ch], Selected = ch }));
            return harness;
        }

        static void CheckSync(List<WirePacket> frames, bool initialWeek, byte remaining)
        {
            var slots = frames.Single(p => p.Opcode == 2262).Body;
            for (int i = 0; i < 3; i++)
                Check.Equal((ushort)(initialWeek ? i + 1 : 0), BinaryPrimitives.ReadUInt16LittleEndian(slots.AsSpan(20 * i)));
            Check.Equal(remaining, frames.Single(p => p.Opcode == 537).Body[4]);
        }

        await using (var relaxed = await Open(false))
        {
            CheckSync(await relaxed.SendAsync(120, [], 1), false, 3);
            await relaxed.SendAsync(2064, [], 2);
            Check.Equal(0, probe.Reads);
            Check.Equal(0, probe.Writes);
        }

        await using (var countdown = await Open(countdown: 100))
        {
            CheckSync(await countdown.SendAsync(120, [], 1), true, 3);
            await countdown.SendAsync(2064, [], 2);
            await countdown.SendAsync(2064, [], 3);
            await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check.Equal(1, probe.Writes);
        }

        await using (var retry = await Open())
        {
            CheckSync(await retry.SendAsync(120, [], 1), true, 2);
            probe.FailWrite = true;
            await Check.ThrowsAsync<IOException>(() => retry.SendAsync(2064, [], 2));
            Check.Equal(1, probe.Writes);
            probe.FailWrite = false;
            var started = await retry.SendAsync(2064, [], 3);
            Check.Equal((byte)1, started.Single(p => p.Opcode == 537).Body[4]);
            await retry.SendAsync(2064, [], 4);
            Check.Equal(2, probe.Writes);
        }

        await using (var third = await Open())
        {
            await third.SendAsync(2064, [], 1);
            Check.Equal(3, probe.Writes);
        }

        await using var full = await Open();
        CheckSync(await full.SendAsync(120, [], 1), true, 0);
        var refused = await full.SendAsync(2064, [], 2);
        Check.False(refused.Any(p => p.Opcode == 2290));
        Check.Equal(3, probe.Writes);
        now = now.AddSeconds(1); // 周四 06:00 UTC+8
        CheckSync(await full.SendAsync(4, new byte[4], 3), false, 3);
        await full.SendAsync(2064, [], 4);
        Check.Equal(4, probe.Writes);
    }
}
