using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;
using Party = Serve100.Tests.LocalPartyDungeonCoordinatorTests;

namespace Serve100.Tests;

internal static class Client110RecentPartnersTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("Client110RecentPartners 110CN C666 empty request and two exact ACK rows", Wire);
        yield return ("Client110RecentPartners 110CN D02 clear, replay, role history and old save", History);
        yield return ("Client110RecentPartners 110CN D02 rename, recycled IDs, presence and reselection", Handler);
    }

    private static Task Wire()
    {
        Client110FriendPackets.ReadRecentPartners([]);
        Check.Throws<ProtocolException>(() => Client110FriendPackets.ReadRecentPartners([0]));
        Check.Bytes([1, 0, 0, 0, 0], Client110FriendPackets.RecentPartners([]));
        var row = new Client110RecentPartnerRow(1, 0x123, "队友", 110, 0, 0x31, 0x12345678, 0x654321ab);
        Check.Bytes([
            1, 2, 0, 0, 0,
            1, 0x23, 1, 4, 0, 0, 0, 0xb6, 0xd3, 0xd3, 0xd1, 110, 0, 0, 0, 0, 0x31,
            0x78, 0x56, 0x34, 0x12, 0xab, 0x21, 0x43, 0x65, 0,
            1, 0, 0, 2, 0, 0, 0, 65, 66, 102, 2, 0, 0, 0, 0x11, 42, 0, 0, 0, 3, 0, 0, 0, 0
        ], Client110FriendPackets.RecentPartners([row, new(1, 0, "AB", 102, 2, 0x11, 42, 3)]));
        Check.Equal(57, Client110FriendPackets.RecentPartners([row with { Name = new string('A', 30) }]).Length);
        Check.Throws<ProtocolException>(() => Client110FriendPackets.RecentPartners([row with { Name = new string('A', 31) }]));
        Check.Throws<ProtocolException>(() => Client110FriendPackets.RecentPartners([row with { Server = 250 }]));
        Check.Throws<ProtocolException>(() => Client110FriendPackets.RecentPartners([row with { Name = "A\0B" }]));
        Check.Throws<ProtocolException>(() => Client110FriendPackets.RecentPartners(
            Enumerable.Repeat(row, Client110RecentPartnerRules.Capacity + 1).ToArray()));
        return Task.CompletedTask;
    }

    private static LocalCharacter Character(ushort id)
        => new(id, 0, $"P{id}", 1, 110, 1700000000, 1,
            new(ImmutableDictionary<string, long>.Empty), 78, 0, 20, 20, 0, 0, new string('1', 64));

    private static LocalAccountSnapshot Account(LocalCharacter c, Guid owner)
        => new($"cloud:{c.Id}", owner, 1, LocalEntryPhase.TownReady, [c], c);

    private static LocalClient110FriendIdentity Identity(ushort id) => new(1, id, $"cloud:{id}", 1700000000);

    private static Task History()
    {
        var actor = Character(101);
        string old = JsonSerializer.Serialize(actor.Gameplay);
        Check.False(old.Contains("Client110RecentPartners", StringComparison.Ordinal));
        Check.True(JsonSerializer.Deserialize<LocalGameplayProfile>(old)!.Client110RecentPartners is null);
        var run = Guid.NewGuid();
        var dungeon = new Party.DungeonCatalog().Definition;
        LocalGuildPartyDungeonMemberCommit Member(LocalCharacter c)
        {
            var owner = Guid.NewGuid();
            var assets = new LocalAssetsSnapshot(owner, 1, c.Id, 1, []);
            var before = LocalDungeonState.Empty with { CharacterId = c.Id, RunId = run, Definition = dungeon };
            return new(Account(c, owner), assets, c, assets, before, before with { DungeonCleared = true });
        }
        var a = Member(actor);
        var b = Member(Character(102));
        var now = DateTimeOffset.FromUnixTimeSeconds(1700000001);
        Check.Equal(actor, Client110RecentPartnerRules.RecordClear([a], now)[0].Character);
        Check.Equal(actor, Client110RecentPartnerRules.RecordClear([a, b with { NextRun = b.BeforeRun }], now)[0].Character);
        Check.Equal(actor, Client110RecentPartnerRules.RecordClear([a with { BeforeRun = a.NextRun }, b], now)[0].Character);
        var cleared = Client110RecentPartnerRules.RecordClear([a, b], now)[0].Character;
        Check.Equal(new Client110RecentPartner(Identity(102), 42, 1700000001), cleared.Gameplay.Client110RecentPartners!.Value.Single());
        Check.True(actor.Gameplay.Client110RecentPartners is null);
        var repeat = Client110RecentPartnerRules.Remember(cleared, "cloud:101",
            [Identity(101), Identity(105) with { Account = "cloud:101" }, Identity(103), Identity(102)], 77, 1700000020);
        var saved = JsonSerializer.Deserialize<LocalGameplayProfile>(JsonSerializer.Serialize(repeat.Gameplay))!;
        Check.True(saved.Client110RecentPartners!.Value.SequenceEqual(
            [new(Identity(103), 77, 1700000020), new(Identity(102), 77, 1700000020)]));
        var full = Client110RecentPartnerRules.Remember(repeat, "cloud:101",
            Enumerable.Range(200, Client110RecentPartnerRules.Capacity).Select(i => Identity((ushort)i)), 45, 1700000030);
        Check.Equal(Client110RecentPartnerRules.Capacity, full.Gameplay.Client110RecentPartners!.Value.Length);
        Check.True(full.Gameplay.Client110RecentPartners.Value.All(row => row.Dungeon == 45));
        return Task.CompletedTask;
    }

    private static async Task Handler()
    {
        await using var self = new GameSession(16, new Party.Publisher());
        await using var other = new GameSession(16, new Party.Publisher());
        await using var players = new LocalPlayerConnections(4);
        var player = new Party.Player(self);
        var actor = Character(101);
        var channel = new LocalChannelState(LocalChannelKind.Town, Ready: true) { SelectionGeneration = 1 };
        await player.Publish(Account(actor, self.Id), channel);
        var peer = Character(102) with { Name = "NewName" };
        var online = Account(peer, other.Id);
        await new Party.Player(other).Publish(online, new LocalAssetsSnapshot(other.Id, 1, peer.Id, 1, []), channel);
        players.Register(other);
        players.Admit(players.BindAuthenticated(other, TransportKind.Game, online.Account, 19,
            (_, _, _) => ValueTask.CompletedTask, other.Cancel));
        var frames = new List<WirePacket>();
        var context = new RouteContext(self, (bytes, _) =>
        {
            frames.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true, Players = players };
        var request = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 666, 27, false, [], []);
        var directory = new Directory();
        var handler = Client110BridgeModule.Routes(recentPartners: directory).Single(pair => pair.Key == request.Key).Value;
        await handler.HandleAsync(request, context, default);
        Check.Bytes([1, 0, 0, 0, 0], frames.Single().Body);
        Check.Equal(0, directory.Reads);
        var next = Client110RecentPartnerRules.Remember(actor, "cloud:101",
            [Identity(102), Identity(103), Identity(104), Identity(105), Identity(106)], 42, 1700000001);
        await player.Publish(Account(next, self.Id));
        await handler.HandleAsync(request, context, default);
        Check.Equal(2, frames.Count);
        Check.True(frames[1] is { Class: 1, Opcode: 666, Sequence: 27 });
        Check.Bytes(Client110FriendPackets.RecentPartners([
            new(1, 19, "NewName", 110, 1, 0, 42, 1700000001),
            new(1, 0, "Offline", 109, 2, 3, 42, 1700000001)
        ]), frames[1].Body);
        directory.DuringRead = () => player.Publish(channel with { SelectionGeneration = 2 });
        Check.Equal("Client110RecentPartnersStale", (await handler.HandleAsync(request, context, default)).Outcome);
        Check.Equal(2, frames.Count);
    }

    private sealed class Directory : IClient110RecentPartners
    {
        public int Reads;
        public Func<Task>? DuringRead;
        public async Task<IReadOnlyList<Client110PartnerProfile>> ReadRecentPartnersAsync(
            LocalAccountSnapshot owner, CancellationToken token)
        {
            Reads++;
            if (DuringRead is not null) await DuringRead();
            return [
                new(Identity(103), "Offline", 109, 2, 3),
                new(Identity(104) with { Created = 1700000010 }, "Recycled", 99, 1, 0),
                new(Identity(105) with { Account = "cloud:111" }, "OtherOwner", 99, 1, 0),
                new(Identity(102), "NewName", 110, 1, 0)
            ];
        }
    }
}
