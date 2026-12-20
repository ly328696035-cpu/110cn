using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110LegionPreBakalTests
{

    private static async Task LegionQueuedIdentity(bool changed)
    {
        await using var f = await CreateRaidFlowCloisterPartyAsync();
        var guards = new List<Func<bool>>();
        f.Contexts[1] = f.Contexts[1] with
        {
            TrySendBatch = (frames, guard) =>
            {
                if (frames.Any(raw => PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient).Opcode is 2079 or 2322))
                    guards.Add(guard);
                return true;
            }
        };
        await f.SendAsync(0, 2079, BuildC2046OrC2079(4, -1), 22);
        Check.Equal(2, guards.Count);
        var channel = f.Sessions[1].Snapshot.Get<LocalChannelState>()!;
        if (changed)
            await f.Sessions[1].SubmitAsync(new SeedStateCommand(channel with { SelectionGeneration = channel.SelectionGeneration + 1 }));
        foreach (var guard in guards) Check.Equal(!changed, guard());
    }

    private static async Task EnterAndSplitParty(MultiPlayerLegionFixture f, bool split)
    {
        Check.Equal("Client110LegionEnterAccepted", (await f.SendAsync(0, 2044, BuildC2044(102, 0), 30)).Outcome);
        var run = f.Sessions[1].Snapshot.Get<LocalDungeonState>()!;
        Check.Equal(f.Sessions[0].Snapshot.Get<LocalDungeonState>()!.RunId, run.RunId);
        if (split)
            await f.Sessions[1].SubmitAsync(new SeedStateCommand(run with { RunId = Guid.NewGuid() }));
        f.ClearAll();
    }

    private static async Task LegionLoadedIdentity(bool changed)
    {
        await using var f = await CreateRaidFlowCloisterPartyAsync();
        await EnterAndSplitParty(f, changed);
        await f.SendAsync(0, 37, new byte[8], 31);
        Check.Equal(!changed, f.Sent[1].Any(p => p.Class == 0 && p.Opcode == 3));
    }
}
