using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;
using static Serve100.Tests.MySqlLocalEntryTests;

namespace Serve100.Tests;

internal static partial class Client110ActiveEventsFixTests
{
    internal static IEnumerable<(string, Func<Task>)> FarmFullCases()
    {
        yield return ("110CN A05 farm MySQL C1921 and C1908 persistence, rollback and owner change", FarmPersistence);
    }

    private static Task FarmLayout()
    {
        var first = new Client110DnlBuilding(7, 10, 20, 3, 101, 102);
        var second = new Client110DnlBuilding(7, 30, 40, 5, 201, 202);
        var stored = new Client110DnlBuilding(7, 0, 0, 9, 301, 302, 1);
        var state = new Client110DungeonAndLifeState
        {
            Buildings = [first, second, stored], Decorations = [new(8, 10, 20, 111), new(8, 30, 40, 222)],
            FarmGold = 42, PlayPoint = 3, Plots = [new(1, 5)]
        };
        static Client110DungeonAndLifeState? Edit(Client110DungeonAndLifeState current, uint action, byte category,
            uint id, uint x, uint y, uint fromX = 0, uint fromY = 0) =>
            Client110DungeonAndLifeRules.TryApplyBuild(current, action, category, 0, 0, 0, id, x, y, fromX, fromY, out _);
        foreach (var (category, id) in new (byte, uint)[] { (2, 7), (3, 8) })
        {
            Check.True(Edit(state, 2, category, id, 15, 15, 90, 90) is null);
            Check.True(Edit(state, 2, category, id, 30, 40, 10, 20) is null);
            Check.True(Edit(state, 3, category, id, 90, 90) is null);
            Check.True(ReferenceEquals(state, Edit(state, 1, category, id, 10, 20)));
            Check.True(ReferenceEquals(state, Edit(state, 4, category, id, 10, 20)));
            var moved = Edit(state, 2, category, id, 15, 15, 30, 40)!;
            Check.True(Edit(moved, 2, category, id, 15, 15, 30, 40) is null);
            Check.True(Edit(moved, 3, category, id, 30, 40) is null);
            var removed = Edit(moved, 3, category, id, 15, 15)!;
            Check.True(Edit(removed, 3, category, id, 15, 15) is null);
            if (category == 2)
            {
                Check.Equal(second with { PosX = 15, PosY = 15 }, moved.Buildings[1]);
                Check.True(removed.Buildings.SequenceEqual([first, stored]));
            }
            else
            {
                Check.Equal(new Client110DnlDecoration(8, 15, 15, 222), moved.Decorations[1]);
                Check.Equal(state.Decorations[0], removed.Decorations.Single());
            }
        }
        Check.True(Edit(state, 2, 2, 7, 90, 90) is null && Edit(state, 2, 2, 9, 90, 90) is null);
        Check.True(Edit(state, 2, 2, 7, 0, 0) is null);
        var ambiguous = state with { Buildings = [first, first with { Level = 6 }, second] };
        Check.True(Edit(ambiguous, 3, 2, 7, 10, 20) is null);
        Check.True(Edit(ambiguous, 2, 2, 7, 10, 20) is null);
        Check.True(Edit(ambiguous, 2, 2, 7, 11, 22, 10, 20) is null);
        var full = state with
        {
            Buildings = [stored, .. Enumerable.Range(1, 63).Select(x => new Client110DnlBuilding(11, (uint)x, 10))],
            Decorations = [.. Enumerable.Range(1, 256).Select(x => new Client110DnlDecoration(12, (uint)x, 10))],
            RemovedTrees = [.. Enumerable.Range(1, 255).Select(x => (byte)x)]
        };
        Check.True(Edit(full, 1, 2, 10, 20, 20) is null && Edit(full, 4, 3, 9, 20, 20) is null);
        var placed = Edit(full, 4, 2, 7, 1, 2)!;
        Check.Equal(stored with { PosX = 1, PosY = 2, IsStored = 0 }, placed.Buildings[0]);
        Check.True(placed.Buildings.Length == 64 && placed.FarmGold == 42 && placed.PlayPoint == 3 && placed.Plots == state.Plots);
        Check.True(Client110DungeonAndLifeRules.TryApplyRemoveTree(full, 0) is null);
        Check.True(ReferenceEquals(full, Client110DungeonAndLifeRules.TryApplyRemoveTree(full, 1)));
        return Task.CompletedTask;
    }

    private static async Task FarmPersistence()
    {
        await using var fixture = await MySqlTestDatabase.CreateAsync();
        await using var lease = await Activate(fixture, 40);
        await using var session = new GameSession(32, new SeedStateExecutor());
        var store = new MySqlStateStore(lease);
        var roster = await Roster(store, session.Id);
        var templates = new LocalEntryTests.SyntheticTemplates();
        roster = Commit(await store.PrepareCreateAsync(roster, "农夫", templates.Get(0)!, 100, default));
        var hero = roster.Characters[0];
        var account = Commit(await store.PrepareSaveAsync(roster,
            roster with { Phase = LocalEntryPhase.Selected, Selected = hero }, false, default));
        await session.SubmitAsync(new SeedStateCommand(account, new(session.Id, account.Epoch, hero.Id, hero.Revision, [])));
        var routes = new Client110DungeonAndLifeModule(store).Routes().ToDictionary(kv => kv.Key.Opcode, kv => kv.Value);
        var replies = new List<WirePacket>();
        var ctx = new RouteContext(session,
            (frame, _) => { replies.Add(PacketCodec.Decode(frame, TransportKind.Game, PacketDirection.ServerToClient)); return ValueTask.CompletedTask; },
            (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        async Task Send(ushort opcode, byte[] body, byte[] expected)
        {
            replies.Clear();
            await routes[opcode].HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, 41,
                false, body, []), ctx, default);
            var reply = replies.Single();
            Check.Equal(opcode, reply.Opcode);
            Check.Equal((ushort)41, reply.Sequence);
            Check.Bytes(expected, reply.Body);
        }
        Task Build(uint action, uint x, bool ok)
        {
            byte[] body = new PacketWriter(37).U32(action).U8(2).U32(0).U32(0).U32(0)
                .U32(7).U32(x).U32(20).U32(0).U32(0).Bytes();
            return Send(1921, body, ok ? [1, .. body, (byte)(action == 2 ? 1 : 0)] : [0, 1, 0]);
        }
        Task<Client110DungeonAndLifeState> Read() =>
            ((IClient110DungeonAndLifeStore)new MySqlStateStore(lease)).ReadAsync(account.Account, default);
        await Build(2, 10, false);
        Check.True((await Read()).Buildings.IsEmpty);
        await Build(1, 10, true);
        await Build(1, 30, true);
        await Send(1908, [8], [1, 8]);
        await MySqlCounterTests.ExecuteAsync(fixture.Factory,
            "CREATE TRIGGER reject_farm BEFORE UPDATE ON foundation_state FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='farm rollback'", default);
        await Build(1, 10, true);
        await Build(3, 90, false);
        await Send(1908, [8], [1, 8]);
        await Check.ThrowsAsync<LocalEntryPersistenceException>(() => Build(2, 30, true));
        Check.True(replies.Count == 0 && (await Read()).Buildings[1].Level == 1);
        await MySqlCounterTests.ExecuteAsync(fixture.Factory, "DROP TRIGGER reject_farm", default);
        await Build(2, 30, true);
        await Build(3, 10, true);
        await Build(3, 10, false);
        await Roster(new MySqlStateStore(lease), Guid.NewGuid());
        await Build(3, 30, false);
        await Send(1908, [9], [0, 1, 0]);
        var cold = await Read();
        Check.Equal(new Client110DnlBuilding(7, 30, 20, 2), cold.Buildings.Single());
        Check.True(cold.RemovedTrees.SequenceEqual(new byte[] { 8 }));
    }
}
