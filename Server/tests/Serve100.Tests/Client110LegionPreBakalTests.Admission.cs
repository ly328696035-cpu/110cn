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
}
