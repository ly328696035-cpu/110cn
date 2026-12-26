using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Storage;
using static Serve100.Tests.MySqlLocalEntryTests;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110EliteSquadTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN elite C1718 zero index, group, exact lengths and native padding", Settings);
        yield return ("110CN elite N1762 reconstructs display order after reorder and preserves holes on deletion", Roster);
        yield return ("110CN elite C1718 commits stable IDs or restores the prior selection without changing guild C1762", Save);
        yield return ("110CN elite shared countdown and dungeon reject C1718 with N1762 but allow C1810", FrozenSquad);
        yield return ("110CN elite C1810 selects the active skill page and emits ACK, N1382, N1887 in order", Enter);
        yield return ("110CN elite N1382 three APCs, stats, bounded skills, GB18030 and solo compatibility", ActorBlocks);
    }

    // Deliberately construct the settings block independently of the serializer.
    private static byte[] SettingsBody(int a, int b, int c)
    {
        var raw = new byte[531];
        raw[13] = 2;
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(35), -1);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(39), a);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(43), b);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(47), c);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(171), 22);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(175), 22);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(527), 511);
        return raw;
    }

    private static Task Settings()
    {
        byte[] raw = SettingsBody(0, 2, 1);
        Check.True(Client110EliteSquadPackets.TryReadSave(raw, out var read));
        Check.True(read!.Group == 2 && read.Members.Select(m => m.RosterIndex).SequenceEqual(new[] { 0, 2, 1 }));
        Check.True(read.Members[0].Skills.SequenceEqual(new[] { 22 }) && read.Members[2].Skills.Single() == 511);
        Check.True(Client110EliteSquadPackets.TryReadSave([..raw, 0], out _));
        Check.Bytes(raw, Client110PacketCodec.TrimKnownC2SPadding(1, 1718, [..raw, 0]));
        Check.Bytes([2, 0], Client110PacketCodec.TrimKnownC2SPadding(1, 1810, [2, 0, 0, 0]));
        Check.Bytes([2, 0, 1, 0], Client110PacketCodec.TrimKnownC2SPadding(1, 1810, [2, 0, 1, 0]));
        foreach (var invalid in new[] { raw[..530], raw.Append((byte)1).ToArray(), new byte[550],
            SettingsBody(0, 0, -1), SettingsBody(-2, 0, 2), SettingsBody(1, 100, 2) })
            Check.False(Client110EliteSquadPackets.TryReadSave(invalid, out _));
        foreach (int offset in new[] { 13, 16, 17, 18, 530 })
        {
            var invalid = raw.ToArray();
            invalid[offset] = 4;
            Check.False(Client110EliteSquadPackets.TryReadSave(invalid, out _));
        }
        Check.True(Client110EliteSquadPackets.TryReadSave(SettingsBody(-1, -1, -1), out var empty));
        Check.True(empty!.Members.IsEmpty);
        return Task.CompletedTask;
    }

    private static LocalAccountSnapshot Account(Guid owner)
    {
        LocalCharacter Actor(ushort id, string name, byte slot)
        {
            var c = TownRouteCatalogTests.Character(110);
            return c with
            {
                Id = id, Name = name, Job = 4, StorageSlot = slot,
                Gameplay = c.Gameplay with
                {
                    Initialized = true, Progression = c.Gameplay.Progression with { GrowType = 0x32 },
                    Skills = [new(91, 3, 7)], SkillStyles = new(1, new([new(90, 1, 2)], 7, 3))
                }
            };
        }
        var player = Actor(55, "Owner", 0);
        return new(LocalAccountSnapshot.LocalAccount, owner, 2, LocalEntryPhase.Selected,
            [Actor(42, "Test", 3), Actor(8, "Second", 2), Actor(27, "Third", 1), player], player);
    }

    private static LocalAccountSnapshot WithGroup(LocalAccountSnapshot account, LocalEliteGroup group) =>
        account with { Adventure = account.Adventure with
            { EliteSquads = ImmutableDictionary<int, LocalEliteGroup>.Empty.Add(group.Group, group) } };

    private static Task Roster()
    {
        var account = WithGroup(Account(Guid.NewGuid()), new(2, [new(42, [3]), null, new(8, [44])]));
        byte[] notice = Client110EliteSquadModule.SelectInfoNotice(account);
        Check.True(notice.Length == 1063 && notice[0] == 2 && notice[14] == 1 && notice[545] == 2);
        var body = notice.AsSpan(532);
        Check.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(body[39..]));
        Check.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(body[43..]));
        Check.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(body[47..]));
        Check.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(body[171..]));
        Check.Equal(44, BinaryPrimitives.ReadInt32LittleEndian(body[411..]));
        var ordered = account with { Characters = [account.Characters[2], account.Characters[0], account.Selected!] };
        byte[] changed = Client110EliteSquadModule.SelectInfoNotice(ordered);
        Check.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(changed.AsSpan(532 + 39)));
        Check.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(changed.AsSpan(532 + 47)));
        Check.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(changed.AsSpan(532 + 411)));
        return Task.CompletedTask;
    }

    private sealed record Load(LocalAccountSnapshot Account, LocalDungeonState? Run = null) : SessionCommand, IModuleOutcome
    {
        public string Status => "Seed";
        public ImmutableArray<IModuleState> StateChanges => Run is { } run ? [Account, run] : [Account];
    }
    private sealed class Owner(ICommandExecutor? entry) : ICommandExecutor
    {
        internal bool Refuse;
        internal int Writes;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand request, CommandContext context, CancellationToken token)
        {
            if (request is Load load)
                return ValueTask.FromResult(new CommandEffect("Seed", load));
            if (entry is not null) return entry.ExecuteAsync(request, context, token);
            var account = context.Snapshot.Get<LocalAccountSnapshot>()!;
            var group = LocalEliteSquadRules.Plan(account, (LocalEliteSquadCommand)request);
            if (Refuse || group is null)
                return ValueTask.FromResult(new CommandEffect("Refused", new LocalEliteSquadOutcome(3, account)));
            Writes++;
            return ValueTask.FromResult(new CommandEffect("Saved", new LocalEliteSquadOutcome(0, WithGroup(account, group), true)));
        }
    }

    private sealed class Client : IAsyncDisposable
    {
        internal readonly Owner Owner;
        internal readonly GameSession Session;
        internal readonly List<WirePacket> Sent = [];
        private readonly RouteContext _context;
        private readonly Dictionary<ushort, IFrameHandler> _routes = Client110BridgeModule.Routes()
            .ToDictionary(p => p.Key.Opcode, p => p.Value);
        internal Client(ICommandExecutor? entry = null)
        {
            Owner = new(entry);
            Session = new GameSession(8, new LocalPartyDungeonGuardExecutor(Owner));
            _context = new RouteContext(Session, (raw, _) =>
            {
                Sent.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        }

        internal async Task<string> Send(ushort op, byte[] body)
        {
            Sent.Clear();
            return (await _routes[op].HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer,
                1, op, 11, false, body, []), _context, default)).Outcome;
        }
        public ValueTask DisposeAsync() => Session.DisposeAsync();
    }

    internal static async Task ReorderAndReenter()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var db = await MySqlTestDatabase.CreateAsync(token);
        await using var lease = await Activate(db, 40);
        var store = new MySqlStateStore(lease);
        var templates = new LocalEntryTests.SyntheticTemplates();
        await using var client = new Client(new LocalEntryExecutor(store, templates));
        var list = await MySqlLocalEntryTests.Roster(store, client.Session.Id);
        foreach (string name in new[] { "Lead", "Pear", "Third", "Last" })
            list = Commit(await store.PrepareCreateAsync(list, name, templates.Get(0)!, 1, token));
        await MySqlCounterTests.ExecuteAsync(db.Factory, "UPDATE local_entry_characters SET level=110", token);
        list = await store.ReadLocalEntryAsync(client.Session.Id, list.Epoch, token);
        var first = list.Characters[0];
        var last = list.Characters[3];
        var captain = list.Characters[1];
        // The drag is acknowledged without replacing the visible N2 roster.
        var dragged = Commit(await ((ILocalRosterLayoutStore)store).PrepareRosterLayoutAsync(list, new(0,1,0,3,0,1), token));
        Check.Equal(last.Id, dragged.Characters[3].Id);
        await client.Session.SubmitAsync(new Load(dragged), token);
        await client.Session.SubmitAsync(new LocalSelectCommand(1), token);
        Check.Equal("Client110EliteSquadSaved", await client.Send(1718, SettingsBody(3, -1, 0)));
        var saved = client.Session.Snapshot.Get<LocalAccountSnapshot>()!;
        Check.Equal(captain.Id, saved.Selected!.Id);
        var members = saved.Adventure.EliteGroup(2)!.Members;
        Check.True(members[0]!.Character == last.Id && members[1] is null && members[2]!.Character == first.Id);
        var prior = client.Sent.Single().Body;
        Check.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(prior.AsSpan(532 + 39)));
        Check.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(prior.AsSpan(532 + 47)));
        Check.Equal("Client110EliteSquadRejected", await client.Send(1718, SettingsBody(4, -1, 0)));
        Check.Bytes(prior, client.Sent.Single().Body);

        var cold = new MySqlStateStore(lease);
        await using var next = new Client(new LocalEntryExecutor(cold, templates));
        var restored = await MySqlLocalEntryTests.Roster(cold, next.Session.Id);
        Check.True(restored.Characters[0].Id == last.Id && restored.Characters[3].Id == first.Id);
        await next.Session.SubmitAsync(new Load(restored), token);
        await next.Session.SubmitAsync(new LocalSelectCommand(1), token);
        var state = next.Session.Snapshot.Get<LocalAccountSnapshot>()!;
        var notice = Client110EliteSquadModule.SelectInfoNotice(state, next.Session.Snapshot.Get<LocalChannelState>());
        Check.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(notice.AsSpan(532 + 39)));
        Check.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(notice.AsSpan(532 + 43)));
        Check.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(notice.AsSpan(532 + 47)));
        Check.Equal(22, BinaryPrimitives.ReadInt32LittleEndian(notice.AsSpan(532 + 171)));
        Check.Equal(511, BinaryPrimitives.ReadInt32LittleEndian(notice.AsSpan(532 + 411)));
        Check.Equal("Client110EliteSquadTagInfo", await next.Send(1810, [2, 0]));
        Check.Bytes(Client110EliteSquadPackets.N1382SquadWithApcs(captain.Id,
            [(0, LocalEntryModule.View(last)), (2, LocalEntryModule.View(first))]), next.Sent[1].Body);
        Check.Equal("Client110EliteSquadSaved", await next.Send(1718, SettingsBody(0, -1, 3)));
        Check.True(saved.Adventure.Same((await cold.ReadLocalEntryAsync(next.Session.Id, state.Epoch, token)).Adventure));
    }

    private static async Task Save()
    {
        Check.False(Client110BridgeModule.ObservedNoReplyOpcodes.Contains((ushort)1718));
        Check.Equal((ushort)1762, Client110GuildHallPackets.HallActionOpcode);
        Check.Equal(69, Client110PacketCodec.TrimKnownC2SPadding(1, 1762, new byte[70]).Length);
        await using var client = new Client();
        await client.Session.SubmitAsync(new Load(Account(client.Session.Id)));
        Check.Equal("Client110EliteSquadSaved", await client.Send(1718, SettingsBody(0, 2, 1)));
        var saved = client.Session.Snapshot.Get<LocalAccountSnapshot>()!.Adventure.EliteGroup(2)!;
        Check.True(saved.Members.Select(m => m!.Character).SequenceEqual(new ushort[] { 42, 27, 8 }));
        var notice = client.Sent.Single();
        Check.True(notice.Class == 0 && notice.Opcode == 1762 && notice.Sequence == 11);
        Check.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(notice.Body.AsSpan(532 + 39)));
        client.Owner.Refuse = true;
        foreach (var bad in new[] { SettingsBody(4, 2, 1), SettingsBody(2, 2, 1), SettingsBody(1, -1, -1), new byte[16] })
        {
            Check.Equal("Client110EliteSquadRejected", await client.Send(1718, bad));
            Check.Bytes(notice.Body, client.Sent.Single().Body);
        }
        Check.Equal(1, client.Owner.Writes);
        client.Owner.Refuse = false;
        Check.Equal("Client110EliteSquadSaved", await client.Send(1718, SettingsBody(-1, -1, -1)));
        Check.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(client.Sent.Single().Body.AsSpan(532 + 39)));
    }

    private static async Task FrozenSquad()
    {
        foreach (var phase in new[] { LocalDungeonPhase.Selecting, LocalDungeonPhase.Loading, LocalDungeonPhase.Ready })
        {
            await using var client = new Client();
            var account = WithGroup(Account(client.Session.Id), new(2, [new(42, [22]), null, null]));
            var run = new LocalDungeonState(account.OwnerGuid, account.Epoch, account.Selected!.Id, phase,
                LocalBlackPurgatoryRunIdentity.Gate, [100000527])
            {
                RunId = Guid.NewGuid(), SharedPartyGeneration = Guid.NewGuid(), RequestedDungeon = 100000527
            };
            await client.Session.SubmitAsync(new Load(account, run));
            Check.Equal("Client110EliteSquadRejected", await client.Send(1718, SettingsBody(-1, -1, -1)));
            var notice = client.Sent.Single();
            Check.True(notice.Class == 0 && notice.Opcode == 1762 && notice.Sequence == 11);
            Check.Bytes(Client110EliteSquadModule.SelectInfoNotice(account), notice.Body);
            Check.Equal(0, client.Owner.Writes);
            Check.True(ReferenceEquals(account, client.Session.Snapshot.Get<LocalAccountSnapshot>()));
            Check.True(ReferenceEquals(run, client.Session.Snapshot.Get<LocalDungeonState>()));
            Check.Equal("Client110EliteSquadTagInfo", await client.Send(1810, [2, 0]));
            Check.True(client.Sent[1].Opcode == 1382 && client.Sent[1].Body[3] == 1);
        }
    }

    private static async Task Enter()
    {
        await using var client = new Client();
        var account = Account(client.Session.Id);
        await client.Session.SubmitAsync(new Load(WithGroup(account, new(2, [new(55, []), new(42, [99]), null]))));
        Check.Equal("Client110EliteSquadTagInfo", await client.Send(1810, [2, 0]));
        Check.True(client.Sent.Select(p => p.Opcode).SequenceEqual(new ushort[] { 1810, 1382, 1887 }));
        Check.True(client.Sent.Select(p => p.Class).SequenceEqual(new byte[] { 1, 0, 0 }) && client.Sent.All(p => p.Sequence == 11));
        Check.Bytes([1], client.Sent[0].Body);
        Check.Bytes([2, 0], client.Sent[2].Body);
        var actor = client.Sent[1].Body;
        Check.Bytes([1, 55, 0, 1, 1, 4, 0, 0, 0, 84, 101, 115, 116, 42, 0], actor[..15]);
        Check.Bytes([110, 4, 0x32], actor[15..18]);
        Check.Equal(92, BinaryPrimitives.ReadInt32LittleEndian(actor.AsSpan(25)));
        Check.Bytes([1, 0, 7, 91, 0, 3], actor[(15 + 143)..(15 + 149)]);
        Check.Equal(15 + 202 + 4, actor.Length);
        await client.Send(1810, [1, 0]);
        Check.Bytes([1, 55, 0, 0], client.Sent[1].Body);
        foreach (var bad in new byte[][] { [], [1], [0, 0], [4, 0], [2, 0, 1] })
        {
            Check.Equal("Client110EliteSquadTagInfoRejected", await client.Send(1810, bad));
            Check.Bytes([0, 1, 0], client.Sent.Single().Body);
        }
        await client.Session.SubmitAsync(new Load(account));
        await client.Send(1810, [2, 0]);
        Check.Bytes([1, 55, 0, 0], client.Sent[1].Body);
    }

    private static Task ActorBlocks()
    {
        var stats = Enumerable.Range(1, 92).Select(i => (byte)i).ToArray();
        var actor = new LocalCharacterView(11, "小队", 16, 110, 0x31, 1, stats, true)
            { Skills = [new(ushort.MaxValue, 510, 4)] };
        var frame = Client110EliteSquadPackets.N1382SquadWithApcs(20,
            [(0, actor), (1, actor with { Id = 12 }), (2, actor with { Id = 13 })]);
        Check.Bytes([1, 20, 0, 3], frame[..4]);
        Check.Equal(4 + 3 * 217, frame.Length);
        for (int i = 0; i < 3; i++)
        {
            int pos = 4 + i * 217;
            Check.Equal((byte)i, frame[pos]);
            Check.Bytes([4, 0, 0, 0, 0xd0, 0xa1, 0xb6, 0xd3], frame[(pos + 1)..(pos + 9)]);
            Check.Equal((ushort)(11 + i), BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(pos + 9)));
            int block = pos + 11;
            Check.Bytes([110, 16, 0x31], frame[block..(block + 3)]);
            Check.Equal(92, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(block + 10)));
            Check.Bytes(stats, frame[(block + 14)..(block + 106)]);
            Check.Bytes([1, 0, 255, 254, 1, 4], frame[(block + 143)..(block + 149)]);
            Check.Bytes(new byte[57], frame[(block + 149)..(pos + 217)]);
        }
        var max = actor with { Skills = Enumerable.Range(1, 255).Select(i => new LocalActorSkillView((ushort)(i - 1), (ushort)i, 1)).ToArray() };
        Check.Equal(4 + 11 + 202 + 255 * 4, Client110EliteSquadPackets.N1382SquadWithApcs(20, [(0, max)]).Length);
        Check.Throws<ProtocolException>(() => Client110EliteSquadPackets.N1382SquadWithApcs(20, [(0, actor with { Stats = new byte[91] })]));
        Check.Throws<ProtocolException>(() => Client110EliteSquadPackets.N1382SquadWithApcs(20, [(1, actor), (1, actor with { Id = 12 })]));
        Check.Throws<ProtocolException>(() => Client110EliteSquadPackets.N1382SquadWithApcs(11, [(0, actor)]));
        Check.Bytes([1, 20, 0, 0], Client110NoblesseCodePackets.N1382SquadSoloInfo(20));
        return Task.CompletedTask;
    }
}
