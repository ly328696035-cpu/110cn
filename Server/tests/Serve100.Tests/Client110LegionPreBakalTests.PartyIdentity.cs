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
}
