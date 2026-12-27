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

    private static async Task LegionMoveIdentity(bool changed)
    {
        var room = new LocalDungeonRoom(0, 0, 100008001, [], 15);
        var next = new LocalDungeonRoom(1, 0, 100008002, [new(109015901, 140, Type: 3, BlocksRoom: true)], 15);
        var definition = RaidFlowDefinition(100003180, room) with { Rooms = [room, next], BossX = 1 };
        await using var f = await MultiPlayerLegionFixture.CreateAsync(2, 84, 160, 2, new() { [(347, 100003180)] = definition }, []);
        await JoinRaidFlowPartyAsync(f, 18);
        await f.SendAsync(0, 2042, BuildC2042(102), 20);
        await f.SendAsync(0, 2079, BuildC2046OrC2079(2, 1), 21);
        await EnterAndSplitParty(f, changed);
        var move = new byte[Client110DungeonPackets.MoveRoomRequestBytes];
        move[0] = 1;
        await f.SendAsync(0, 45, move, 31);
        Check.Equal((byte)1, f.Sessions[0].Snapshot.Get<LocalDungeonState>()!.Room!.X);
        Check.Equal(changed ? (byte)0 : (byte)1, f.Sessions[1].Snapshot.Get<LocalDungeonState>()!.Room!.X);
        Check.Equal(!changed, f.Sent[1].Any(p => p.Opcode == 29));
    }

    private static async Task LegionOtherSourceRoom()
    {
        var start = new LocalDungeonRoom(0, 0, 100008001, [], 15);
        var next = new LocalDungeonRoom(1, 0, 100008002, [new(109015901, 140, Type: 3, BlocksRoom: true)], 15);
        var other = new LocalDungeonRoom(2, 0, 100008003, [], 15);
        var definition = RaidFlowDefinition(100003180, start) with { Rooms = [start, next, other], BossX = 1 };
        await using var f = await MultiPlayerLegionFixture.CreateAsync(2, 84, 160, 2, new() { [(347, 100003180)] = definition }, []);
        await JoinRaidFlowPartyAsync(f, 18);
        await f.SendAsync(0, 2042, BuildC2042(102), 20);
        await f.SendAsync(0, 2079, BuildC2046OrC2079(2, 1), 21);
        await EnterAndSplitParty(f, false);
        var peer = f.Sessions[1];
        var old = peer.Snapshot.Get<LocalDungeonState>()!;
        // Both starting cells have an open door into (1,0). A run ID or adjacency alone cannot identify the move.
        var loading = old with { Room = other, Phase = LocalDungeonPhase.Loading };
        await peer.SubmitAsync(new SeedStateCommand(loading));
        SessionCommand[] delayed =
        [
            new LocalDungeonLoadedCommand { ExpectedPartyRunId = old.RunId, ExpectedSourceRoom = (0, 0) },
            new LocalDungeonSyncClearedRoomsCommand([(0, 0)]) { ExpectedPartyRunId = old.RunId, ExpectedSourceRoom = (0, 0) },
            new LocalDungeonMoveCommand(1, 0) { ExpectedPartyRunId = old.RunId, ExpectedSourceRoom = (0, 0) }
        ];
        foreach (var command in delayed)
        {
            var effect = await peer.SubmitAsync(command);
            Check.True(effect.Outcome is LocalDungeonOutcome { Result: LocalDungeonStatus.Rejected, Apply: false });
            Check.True(ReferenceEquals(loading, peer.Snapshot.Get<LocalDungeonState>()));
        }
        var move = new byte[Client110DungeonPackets.MoveRoomRequestBytes];
        move[0] = 1;
        await f.SendAsync(0, 45, move, 31);
        Check.Equal((byte)1, f.Sessions[0].Snapshot.Get<LocalDungeonState>()!.Room!.X);
        Check.True(ReferenceEquals(loading, peer.Snapshot.Get<LocalDungeonState>()), "A follower in another source room must not be loaded or moved");
        Check.True(!f.Sent[1].Any(p => p.Opcode is 29 or 45));
    }

    private static async Task LegionMonsterIdentity(bool changed)
    {
        await using var f = await CreateRaidFlowCloisterPartyAsync();
        await EnterAndSplitParty(f, changed);
        for (int i = 0; i < 2; i++) await f.SendAsync(i, 37, new byte[8], (ushort)(31 + i));
        f.ClearAll();
        var run = f.Sessions[0].Snapshot.Get<LocalDungeonState>()!;
        ushort actor = LocalDungeonNavigation.SceneActorBase(run);
        var kill = new PacketWriter(Client110DungeonPackets.MonsterKillBaseBytes)
            .U32(actor).U16(f.Characters[0].Id).U64(0).U32(0).U64(0).U32(0).U8(0).Raw(new byte[39]).Bytes();
        await f.SendAsync(0, 39, kill, 33);
        Check.True(f.Sessions[0].Snapshot.Get<LocalDungeonState>()!.DungeonCleared);
        Check.Equal(!changed, f.Sessions[1].Snapshot.Get<LocalDungeonState>()!.DeadActors.Contains(actor));
        Check.Equal(!changed, f.Sent[1].Any(p => p.Opcode == 2260));
    }

    private static async Task LegionRetreatIdentity(bool changed)
    {
        await using var f = await CreateRaidFlowCloisterPartyAsync();
        await EnterAndSplitParty(f, changed);
        await f.SendAsync(0, 37, new byte[8], 31);
        await f.SendAsync(1, 37, new byte[8], 32);
        f.ClearAll();
        await f.SendAsync(0, 72, [1, 2, 0], 33);
        Check.Equal(LocalDungeonPhase.Idle, f.Sessions[0].Snapshot.Get<LocalDungeonState>()!.Phase);
        Check.Equal(changed ? LocalDungeonPhase.Ready : LocalDungeonPhase.Idle, f.Sessions[1].Snapshot.Get<LocalDungeonState>()!.Phase);
        Check.Equal(!changed, f.Sent[1].Any(p => p.Opcode == 23));
    }
}
