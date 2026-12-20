using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110LegionPreBakalTests
{

    private static byte[] Ack(List<WirePacket> frames, ushort opcode)
        => frames.Single(f => f.Class == 1 && f.Opcode == opcode).Body;

    private static uint StartError(List<WirePacket> frames)
        => BinaryPrimitives.ReadUInt32LittleEndian(Ack(frames, 2042).AsSpan(1));

    private static async Task LegionTypeMatchesChannel(bool changed)
    {
        await using var h = await CreateHarnessAsync(81, 146, Client110LegionBakalCatalog.Default, false);
        var frames = await h.SendAsync(2042, BuildC2042(changed ? 102u : 101u), 1);
        Check.Equal(changed ? 341u : 0u, StartError(frames));
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2262));
        if (changed)
        {
            Check.Equal(341u, StartError(await h.SendAsync(2042, BuildC2042(104), 2)));
            Check.Equal((byte)0, Ack(await h.SendAsync(2044, BuildC2044(102, 0), 3), 2044)[0]);
            Check.Equal((byte)0, Ack(await h.SendAsync(2045, BuildC2045(102, 0, 1), 4), 2045)[0]);
        }
    }

    private static async Task LegionStartReplay(bool changed)
    {
        await using var h = await CreateHarnessAsync(81, 146, Client110LegionBakalCatalog.Default, false);
        Check.Equal(0u, StartError(await h.SendAsync(2042, BuildC2042(101), 1)));
        await h.SendAsync(2046, BuildC2046OrC2079(2, 8), 2);
        if (!changed) await h.SendAsync(2043, BuildC2043(1), 3);
        Check.Equal(changed ? 341u : 0u, StartError(await h.SendAsync(2042, BuildC2042(101), 4)));
        var card = Ack(await h.SendAsync(2046, BuildC2046OrC2079(1, -1), 5), 2046);
        Check.Equal(changed ? (short)8 : (short)-1, BinaryPrimitives.ReadInt16LittleEndian(card.AsSpan(5)));
    }

    private static async Task StartNeedsAllMembers(bool changed)
    {
        await using var f = await MultiPlayerLegionFixture.CreateAsync(2, 84, 160, 2, new(), []);
        await JoinRaidFlowPartyAsync(f, 18);
        if (changed) f.Contexts.RemoveAt(1);
        f.ClearAll();
        await f.SendAsync(0, 2042, BuildC2042(102), 6);
        Check.Equal(changed ? 341u : 0u, StartError(f.Sent[0]));
        foreach (var session in f.Sessions)
            Check.Equal(changed ? 156 : 126, (int)session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Progression.Fatigue);
    }

    private static async Task PreBakalChannel(bool changed)
    {
        await using var h = await CreateHarnessAsync(changed ? 1 : 83, 161, Client110LegionBakalCatalog.Default, false);
        var frames = await h.SendAsync(2064, [], 1);
        Check.Equal(changed ? 23 : 1, Ack(frames, 2064).Length);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2290));
    }

    private static async Task PreBakalSecondStart(bool changed)
    {
        await using var h = await CreateHarnessAsync(83, 161, Client110LegionBakalCatalog.Default, false);
        if (changed) await h.SendAsync(2064, [], 1);
        var frames = await h.SendAsync(2064, [], 2);
        Check.Equal(changed ? (byte)0 : (byte)1, Ack(frames, 2064)[0]);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2291));
    }

    private static async Task PreBakalAdmission(bool changed)
    {
        bool dispatched = false;
        await using var h = await CreateHarnessAsync(83, 161, Client110LegionBakalCatalog.Default, changed,
            innerFallback: (_, _) =>
            {
                dispatched = true;
                return ValueTask.FromResult(new RouteResult("Selected"));
            });
        await h.SendAsync(15, new PacketWriter(4).U32(100003219).Bytes(), 1);
        Check.Equal(!changed, dispatched);
    }

    private static async Task PreBakalWideReport(bool changed)
    {
        uint seen = 0;
        await using var h = await CreateHarnessAsync(83, 161, Client110LegionBakalCatalog.Default, false,
            innerFallback: (packet, _) =>
            {
                seen = BinaryPrimitives.ReadUInt32LittleEndian(packet.Body);
                return ValueTask.FromResult(new RouteResult("Rejected"));
            });
        await h.SendAsync(2064, [], 1);
        var room = new LocalDungeonRoom(0, 0, 100007901, []);
        var run = new LocalDungeonState(h.Session.Id, 1, 1001, LocalDungeonPhase.Ready, 339, [100003219],
            RaidFlowDefinition(100003219, room), 1) { RunId = Guid.NewGuid(), Room = room, Client110SpecialLobbyEntry = true };
        await h.Session.SubmitAsync(new SeedStateCommand(run));
        uint actor = changed ? uint.MaxValue : 32u;
        var report = new byte[Client110DungeonPackets.MonsterKillBaseBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(report, actor);
        await h.SendAsync(39, report, 2);
        Check.Equal(actor, seen);
    }

    private static async Task CardChannel(bool changed)
    {
        foreach (var (channel, town, opcode) in new[] { (81, 146, 2046), (84, 160, 2079), (91, 178, 2142) })
        {
            await using var h = await CreateHarnessAsync(changed ? 1 : channel, (ushort)town, Client110LegionBakalCatalog.Default, false);
            var frames = await h.SendAsync((ushort)opcode, BuildC2046OrC2079(2, 1), 1);
            Check.Equal(!changed, Ack(frames, (ushort)opcode)[0] == 1);
            Check.Equal(!changed, frames.Any(f => f.Class == 0));
        }
    }

    private static async Task CardAction(bool changed)
    {
        await using var h = await CreateHarnessAsync(84, 160, Client110LegionBakalCatalog.Default, false);
        await h.SendAsync(2042, BuildC2042(102), 1);
        var frames = await h.SendAsync(2079, BuildC2046OrC2079(changed ? 3u : 1u, -1), 2);
        Check.Equal(!changed, Ack(frames, 2079)[0] == 1);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2322));
    }

    private static async Task CardDomain(bool changed)
    {
        foreach (var (channel, town, opcode, valid, invalid) in new[]
            { (81, 146, 2046, 11, -1), (84, 160, 2079, 9, 10), (91, 178, 2142, 13, 14) })
        {
            await using var h = await CreateHarnessAsync(channel, (ushort)town, Client110LegionBakalCatalog.Default, false);
            var frames = await h.SendAsync((ushort)opcode, BuildC2046OrC2079(2, (short)(changed ? invalid : valid)), 1);
            Check.Equal(!changed, Ack(frames, (ushort)opcode)[0] == 1);
            Check.Equal(!changed, frames.Any(f => f.Class == 0));
        }
    }

    private static async Task CloisterDisabledCard(bool changed)
    {
        await using var h = await CreateHarnessAsync(84, 160, Client110LegionBakalCatalog.Default, false);
        await h.SendAsync(2042, BuildC2042(102), 1);
        var frames = await h.SendAsync(2079, BuildC2046OrC2079(2, changed ? (short)2 : (short)1), 2);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2323));
        Check.Equal(!changed, Ack(frames, 2079)[0] == 1);
    }

    private static async Task DuskyLiberationPhase(bool changed)
    {
        await using var h = await CreateHarnessAsync(91, 178, Client110LegionBakalCatalog.Default, false);
        await h.SendAsync(2042, BuildC2042(103), 1);
        var frames = await h.SendAsync(2142, BuildC2046OrC2079(2, changed ? (short)17 : (short)15), 2);
        Check.Equal(!changed, Ack(frames, 2142)[0] == 1);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2469));
    }

    private static async Task CardInCombat(bool changed)
    {
        await using var f = await CreateRaidFlowCloisterPartyAsync();
        if (changed)
            Check.Equal("Client110LegionEnterAccepted", (await f.SendAsync(0, 2044, BuildC2044(102, 0), 22)).Outcome);
        f.ClearAll();
        await f.SendAsync(0, 2079, BuildC2046OrC2079(4, -1), 23);
        Check.Equal(!changed, Ack(f.Sent[0], 2079)[0] == 1);
        Check.Equal(!changed, f.Sent[1].Any(p => p.Opcode == 2322));
    }

    private static async Task CardQueryDeadline(bool changed)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        await using var h = await CreateHarnessAsync(81, 146, Client110LegionBakalCatalog.Default, false, clock: () => now);
        await h.SendAsync(2042, BuildC2042(101), 1);
        now = now.AddSeconds(changed ? 10 : 35);
        var reply = Ack(await h.SendAsync(2046, BuildC2046OrC2079(1, -1), 2), 2046);
        Check.Equal(changed ? 1800000030u : 1800000065u, BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(12)));
    }

    private static async Task SetLegionFame(ModuleHarness h)
    {
        var account = h.Session.Snapshot.Get<LocalAccountSnapshot>()!;
        var current = account.Selected!;
        var character = current with { Stats = new(current.Stats.Values.SetItem("fame", 70000L)) };
        await h.Session.SubmitAsync(new SeedStateCommand(account with { Selected = character, Characters = [character] }));
    }

    private static async Task StrictLegionAdmission(bool changed)
    {
        await using var h = await CreateHarnessAsync(81, 146, Client110LegionBakalCatalog.Default, true);
        await SetLegionFame(h);
        if (!changed) Check.Equal(0u, StartError(await h.SendAsync(2042, BuildC2042(101), 1)));
        var card = await h.SendAsync(2046, BuildC2046OrC2079(2, 8), 2);
        var enter = await h.SendAsync(2044, BuildC2044(101, 0), 3);
        Check.Equal(!changed, Ack(enter, 2044)[0] == 1);
        Check.Equal(!changed, Ack(card, 2046)[0] == 1);
        Check.Equal(!changed, h.Session.Snapshot.Get<LocalDungeonState>()?.Phase == LocalDungeonPhase.Loading);
    }

    private static async Task LegionPhaseRange(bool changed)
    {
        foreach (var (channel, town, type, count) in new[] { (81, 146, 101u, 4), (84, 160, 102u, 3), (91, 178, 103u, 3) })
        {
            await using var h = await CreateHarnessAsync(channel, (ushort)town, Client110LegionBakalCatalog.Default, false);
            var frames = await h.SendAsync(2044, BuildC2044(type, changed ? count : count - 1), 1);
            Check.Equal(!changed, Ack(frames, 2044)[0] == 1);
            Check.Equal(!changed, frames.Any(f => f.Opcode == 29));
            if (changed) Check.Equal((byte)0, Ack(await h.SendAsync(2044, BuildC2044(type, -1), 2), 2044)[0]);
        }
    }

    private static Task<ModuleHarness> IspinsPhaseHarness(bool strict = false,
        Func<RouteContext, Client110LegionRewardGrant, CancellationToken, ValueTask<bool>>? grant = null)
        => CreateHarnessAsync(81, 146, Client110LegionBakalCatalog.Default, strict, grant,
            innerFallback: async (packet, ctx) =>
            {
                if (packet.Opcode == 117)
                {
                    var current = ctx.Session.Snapshot.Get<LocalDungeonState>()!;
                    await ctx.Session.SubmitAsync(new SeedStateCommand(current with
                    {
                        Phase = LocalDungeonPhase.Ready, DungeonCleared = true, ClearElapsedMilliseconds = 30000
                    }));
                }
                else if (packet.Opcode == 72)
                    await ctx.Session.SubmitAsync(new SeedStateCommand(LocalDungeonState.Empty));
                return new RouteResult("SyntheticPhase");
            },
            clock: () => DateTimeOffset.FromUnixTimeSeconds(1800000000));

    private static async Task LegionSettlementEvidence(bool changed)
    {
        await using var h = await IspinsPhaseHarness();
        await h.SendAsync(2042, BuildC2042(101), 1);
        await h.SendAsync(2044, BuildC2044(101, 0), 2);
        if (!changed) await h.SendAsync(117, [0, 0], 3);
        var frames = await h.SendAsync(2045, BuildC2045(101, 1, 1), 4);
        Check.Equal(!changed, Ack(frames, 2045)[0] == 1);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 2262));
    }

    private static async Task LegionNextPhase(bool changed)
    {
        await using var h = await IspinsPhaseHarness();
        await h.SendAsync(2042, BuildC2042(101), 1);
        int phase = changed ? 3 : 0;
        await h.SendAsync(2044, BuildC2044(101, phase), 2);
        var clear = await h.SendAsync(117, [0, 0], 3);
        var panel = clear.Last(f => f.Opcode == 2263).Body;
        Check.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(panel.AsSpan(0x17 + phase * 8)));
        Check.Equal(changed ? 0 : 1, BinaryPrimitives.ReadInt32LittleEndian(panel.AsSpan(0x0b)));
    }

    private static async Task LegionPhaseReentry(bool changed)
    {
        await using var h = await IspinsPhaseHarness();
        await h.SendAsync(2042, BuildC2042(101), 1);
        await h.SendAsync(2044, BuildC2044(101, 0), 2);
        await h.SendAsync(117, [0, 0], 3);
        await h.SendAsync(72, [1, 2, 1], 4);
        var frames = await h.SendAsync(2044, BuildC2044(101, changed ? 0 : 1), 5);
        Check.Equal(!changed, Ack(frames, 2044)[0] == 1);
        Check.Equal(!changed, frames.Any(f => f.Opcode == 29));
    }

    private static async Task LegionWeeklyGrant(bool changed)
    {
        var deliveries = new List<string>();
        await using var h = await IspinsPhaseHarness(changed, (_, grant, _) =>
        {
            deliveries.Add(grant.DeliveryKey);
            return ValueTask.FromResult(true);
        });
        await SetLegionFame(h);
        for (ushort seq = 1; seq <= 10; seq += 9)
        {
            Check.Equal(0u, StartError(await h.SendAsync(2042, BuildC2042(101), seq)));
            await h.SendAsync(2046, BuildC2046OrC2079(2, 8), (ushort)(seq + 1));
            await h.SendAsync(2044, BuildC2044(101, 0), (ushort)(seq + 2));
            await h.SendAsync(117, [0, 0], (ushort)(seq + 3));
            await h.SendAsync(2045, BuildC2045(101, 1, 1), (ushort)(seq + 4));
            await h.SendAsync(72, [1, 2, 1], (ushort)(seq + 5));
            await h.SendAsync(2043, BuildC2043(1), (ushort)(seq + 6));
            Check.Equal(changed || seq == 1 ? 1 : 2, deliveries.Count);
        }
    }
}
