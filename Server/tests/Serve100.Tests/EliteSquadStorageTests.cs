using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using static Serve100.Tests.MySqlLocalEntryTests;

namespace Serve100.Tests;

internal static class EliteSquadStorageTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN elite squad validates account IDs, holes, duplicates and skill bounds", Selection);
        yield return ("110CN elite squad round-trips old and new adventure state and rejects malformed groups", Compatibility);
    }

    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        yield return ("110CN elite squad MySQL preserves displayed indices through drag, selection, cold login and deployment", Client110EliteSquadTests.ReorderAndReenter);
        yield return ("110CN elite squad MySQL commits once, survives reentry and clears deleted slots atomically", Persistence);
    }

    private static Task Selection()
    {
        var actor = TownRouteCatalogTests.Character(110) with { Id = 70 };
        var account = new LocalAccountSnapshot("local", Guid.NewGuid(), 1, LocalEntryPhase.TownReady,
            [actor, actor with { Id = 91 }, actor with { Id = 77 }], actor);
        var selection = new LocalEliteSquadCommand(2, [new(3, 91, [511, 1, 1, 0]), new(1, 77, [])]);
        var group = LocalEliteSquadRules.Plan(account, selection)!;
        Check.True(group.Members[0] is { Character: 77, Skills.IsEmpty: true } && group.Members[1] is null);
        Check.True(group.Members[2]!.Skills.SequenceEqual(new[] { 511, 1 }));
        Check.True(LocalEliteGroup.Same(group, LocalEliteSquadRules.Plan(
            account with { Characters = account.Characters.Reverse().ToImmutableArray() }, selection)));
        Check.True(LocalEliteSquadRules.Plan(account with { Phase = LocalEntryPhase.CharacterList }, selection) is null);
        Check.True(LocalEliteSquadRules.Plan(account with { Selected = null }, selection) is null);
        foreach (var invalid in new LocalEliteSquadCommand[]
        {
            new(0, []), new(4, []), new(2, default), new(2, [new(1, 1, [])]), new(2, [new(4, 91, [])]),
            new(2, [new(1, 77, []), new(1, 91, [])]), new(2, [new(1, 91, []), new(3, 91, [])]),
            new(2, [new(1, 77, [-1])]), new(2, [new(1, 77, [512])]), new(2, [new(1, 77, default)]),
            new(2, [new(1, 77, Enumerable.Range(1, 31).ToImmutableArray())])
        })
            Check.True(LocalEliteSquadRules.Plan(account, invalid) is null);
        return Task.CompletedTask;
    }

    private static Task Compatibility()
    {
        var legacy = JsonSerializer.Deserialize<LocalAdventureState>("{}")!;
        Check.True(legacy.EliteSquads is null && !JsonSerializer.Serialize(legacy).Contains("EliteSquads"));
        LocalEliteGroup group = new(2, [new(77, [6, 99]), null, new(91, [])]);
        var groups = ImmutableDictionary<int, LocalEliteGroup>.Empty.Add(2, group);
        var current = legacy with { EliteSquads = groups };
        var copy = JsonSerializer.Deserialize<LocalAdventureState>(JsonSerializer.Serialize(current))!;
        LocalEliteSquadRules.Validate(copy.EliteSquads);
        Check.True(current.Same(copy) && !copy.Same(legacy) && !legacy.Same(copy));
        Check.True(ReferenceEquals(copy, copy.WithoutEliteCharacter(99)));
        var removed = copy.WithoutEliteCharacter(77);
        Check.True(!copy.Same(removed) && removed.EliteGroup(2)!.Members[2]!.Character == 91);
        foreach (var invalid in new LocalEliteGroup[]
        {
            new(1, group.Members), new(2, default), new(2, [null]), new(2, [new(0, []), null, null]),
            new(2, [new(77, []), null, new(77, [])]), new(2, [new(77, [1, 1]), null, null]),
            new(2, [new(77, [512]), null, null]), new(2, [new(77, default), null, null])
        })
            Check.Throws<InvalidDataException>(() => LocalEliteSquadRules.Validate(groups.SetItem(2, invalid)));
        return Task.CompletedTask;
    }

    private static async Task Persistence()
    {
        await using var fixture = await MySqlTestDatabase.CreateAsync();
        await using var lease = await Activate(fixture, 40);
        var store = new MySqlStateStore(lease);
        var templates = new LocalEntryTests.SyntheticTemplates();
        var executor = new LocalEntryExecutor(store, templates);
        var roster = await Roster(store, Guid.NewGuid());
        foreach (var name in new[] { "领队", "雪山", "白河", "青岛" })
            roster = Commit(await store.PrepareCreateAsync(roster, name, templates.Get(0)!, 100, default));
        roster = Commit(await store.PrepareAdventureAsync(roster, roster.Adventure with { Name = "先锋团", CreatedDate = 20260101 },
            null, LocalAdventureDirectory.Empty, default));
        var selected = Commit(await store.PrepareSaveAsync(roster,
            roster with { Phase = LocalEntryPhase.Selected, Selected = roster.Characters[0] }, false, default));
        var target = selected.Characters[1];
        var sibling = selected.Characters[2];
        var request = new LocalEliteSquadCommand(2, [new(1, target.Id, [1, 8]), new(2, sibling.Id, []),
            new(3, selected.Characters[3].Id, [511])]);
        ValueTask<CommandEffect> Submit(LocalAccountSnapshot account, LocalEliteSquadCommand command) =>
            executor.ExecuteAsync(command, new(account.OwnerGuid, new(true, 1, null,
                ImmutableDictionary<Type, IModuleState>.Empty.Add(typeof(LocalAccountSnapshot), account))), default);
        async Task<LocalAccountSnapshot> Save(LocalAccountSnapshot account, LocalEliteSquadCommand command)
        {
            var effect = await Submit(account, command);
            using var transaction = effect.Prepared!;
            var outcome = (LocalEliteSquadOutcome)transaction.Success.Outcome!;
            Check.True(outcome.Error == 0 && outcome.PublishAccount && outcome.StateChanges.Length == 1);
            Check.True(transaction.Commit() is null);
            return outcome.Account;
        }

        using (var abandoned = (await Submit(selected, request)).Prepared!)
            Check.True(abandoned.Success.Outcome is LocalEliteSquadOutcome { PublishAccount: true });
        Check.True((await store.ReadLocalEntryAsync(selected.OwnerGuid, selected.Epoch, default)).Adventure.EliteSquads is null);
        var first = await Save(selected, request);
        Check.True(first.Adventure.EliteGroup(2)!.Members[0]!.Skills.SequenceEqual(new[] { 1, 8 }));
        var both = await Save(first, new(1, [new(3, target.Id, [])]));
        Check.True(both.Adventure.EliteSquads!.Count == 2 && both.Adventure.Name == "先锋团");
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            using var denied = await store.PrepareEliteSquadAsync(both, new(2, [new(999, []), null, null]), default);
        });
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            using var stale = (await Submit(first, new(2, []))).Prepared;
        });
        await using var db = await fixture.Factory.OpenAsync(default);
        using var sql = db.CreateCommand();
        sql.CommandText = "CREATE TRIGGER reject_elite BEFORE UPDATE ON local_account_adventure FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='elite rollback'";
        await sql.ExecuteNonQueryAsync();
        var replay = await Submit(both, request);
        Check.True(replay.Prepared is null && replay.Outcome is LocalEliteSquadOutcome { Error: 0, PublishAccount: false });
        var failed = await Submit(both, new(2, []));
        Check.True(failed.Prepared is null && failed.Outcome is LocalEliteSquadOutcome { Error: 3, PublishAccount: false });
        Check.True((await store.ReadLocalEntryAsync(both.OwnerGuid, both.Epoch, default)).Adventure.Same(both.Adventure));
        var restored = await Roster(store, Guid.NewGuid());
        Check.True(restored.Adventure.Same(both.Adventure));
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () => { using var stale = (await Submit(both, request)).Prepared; });
        await Check.ThrowsAsync<LocalEntryPersistenceException>(async () =>
        {
            using var failure = await store.PrepareDeleteCharacterAsync(restored, target, default);
        });
        var unchanged = await store.ReadLocalEntryAsync(restored.OwnerGuid, restored.Epoch, default);
        Check.True(unchanged.Characters.Length == 4 && unchanged.Adventure.Same(both.Adventure));
        sql.CommandText = "DROP TRIGGER reject_elite";
        await sql.ExecuteNonQueryAsync();
        var deleted = Commit(await store.PrepareDeleteCharacterAsync(restored, target, default));
        Check.True(deleted.Adventure.EliteGroup(1)!.Members[2] is null && deleted.Adventure.EliteGroup(2)!.Members[0] is null);
        var replaced = Commit(await store.PrepareCreateAsync(deleted, "新成员", templates.Get(0)!, 101, default));
        Check.True(replaced.Characters.Single(c => c.StorageSlot == target.StorageSlot).Id != target.Id);
        var cold = await Roster(new MySqlStateStore(lease), Guid.NewGuid());
        Check.True(cold.Adventure.Same(deleted.Adventure) && cold.Adventure.Name == "先锋团");
        Check.Equal(sibling.Id, cold.Adventure.EliteGroup(2)!.Members[1]!.Character);
    }
}
