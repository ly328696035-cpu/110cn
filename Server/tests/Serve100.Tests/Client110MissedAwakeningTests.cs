using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110MissedAwakeningTests
{
    public static IEnumerable<(string, Func<Task>)> MySqlCases()
    {
        var pvf = Environment.GetEnvironmentVariable("DNF110_PVF_PATH");
        var profile = Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH");
        if (!string.IsNullOrWhiteSpace(pvf) && !string.IsNullOrWhiteSpace(profile)
            && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("S9A1_MYSQL_TEST_CONFIG")))
        {
            yield return ("110CN actual PVF MySQL 851 and 368 missed first awakening only repairs the selected Lv56 Asura once",
                () => RecoverOnSelection(pvf, profile));
            yield return ("110CN actual PVF MySQL Host C4 commits missed awakening before ACK and projects skill 88 once per selection",
                () => Client110MissedAwakeningHostTests.RecoverOnHostSelection(pvf, profile));
        }
    }

    private static async Task RecoverOnSelection(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var skills = new LocalSkillCatalog(provider);
        skills.Prepare([0]);
        var fixedSkill = skills.Get(0, 88)!;
        Check.True(fixedSkill.FixedLevel && fixedSkill.Cap(56, 0x14) > 1);
        var templates = new LocalPvfItemTemplates(provider);
        var catalog = Client110GrowthSupportCatalog.Load(provider, templates);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(job: 0);
        var growthStore = (IClient110GrowthSupportStore)f.EntryStore;
        var growth = new Client110GrowthSupportExecutor(f.AssetsStore, growthStore, catalog, templates,
            new FoundationExecutor(), active368: true, active851: true);
        var executor = new LocalSkillsExecutor(f.AssetsStore, skills, f.Progression, new FoundationExecutor(), delegatedCombat: true);
        var recover = new LocalAutomaticAwakeningRecoverCommand { RecoverMissedFirst = true };
        var actor = f.Account.Selected!;
        var original = actor.Gameplay with { Progression = actor.Gameplay.Progression with { GrowType = 4 } };
        await f.Save(actor with { Level = 56, Gameplay = original });
        await f.Position(42, 3, 125, 284);

        async Task Login()
        {
            await f.EntryStore.ReleaseOwnerAsync(f.Account.OwnerGuid, default);
            using (var login = await f.EntryStore.PrepareLoginAsync(Guid.NewGuid(), default))
            { login.Commit(); f.Account = login.Proposed; }
            using var list = await f.EntryStore.PrepareSaveAsync(f.Account,
                f.Account with { Phase = LocalEntryPhase.CharacterList }, false, default);
            list.Commit();
            f.Account = list.Proposed;
        }

        async Task<Client110AccelerationRoster> Roster(Client110GrowthSupportCommand command)
        {
            Check.True(f.Account.Selected is null);
            var effect = await growth.ExecuteAsync(command, f.Context(), default);
            using var prepared = effect.Prepared;
            var result = (Client110GrowthSupportOutcome)(prepared?.Success ?? effect).Outcome!;
            Check.True(result.Accepted, result.Reason);
            Check.True(prepared?.Commit() is null);
            return result.StateChanges.OfType<Client110AccelerationRoster>().Single();
        }

        async Task Select(ushort id, LocalEntryPhase phase = LocalEntryPhase.Selected)
        {
            var selected = f.Account.Characters.Single(c => c.Id == id);
            using (var write = await f.EntryStore.PrepareSaveAsync(f.Account,
                f.Account with { Selected = selected, Phase = phase }, false, default))
            { write.Commit(); f.Account = write.Proposed; }
            f.Assets = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
        }

        CommandContext Context(Client110AccelerationRoster roster)
        {
            var context = f.Context();
            return context with { Snapshot = context.Snapshot with
                { Modules = context.Snapshot.Modules!.Add(typeof(Client110AccelerationRoster), roster) } };
        }

        async Task NoWrite(CommandContext context, LocalAutomaticAwakeningRecoverCommand command,
            LocalGameplayStatus? expected = null)
        {
            string before = await f.ReadFactsAsync();
            var effect = await executor.ExecuteAsync(command, context, default);
            using var prepared = effect.Prepared;
            Check.True(prepared is null);
            var outcome = (LocalGameplayOutcome)effect.Outcome!;
            if (expected.HasValue) Check.Equal(expected.Value, outcome.Result);
            else Check.True(outcome.Result is LocalGameplayStatus.Unchanged or LocalGameplayStatus.Rejected);
            Check.True(outcome.StateChanges.IsEmpty);
            Check.Equal(before, await f.ReadFactsAsync());
        }

        var sync = new Client110GrowthSupportCommand(1, Client110GrowthSupportOperation.Sync);
        await Login();
        var empty = await Roster(sync);
        Check.True(empty.CharacterIds.IsEmpty);
        await Select(actor.Id);
        await NoWrite(Context(empty), recover);
        // A stale positive session cache cannot replace a locked read of the event record.
        await NoWrite(Context(empty with { CharacterIds = [actor.Id] }), recover, LocalGameplayStatus.LeaseLost);

        // Another same-level Asura on this account must not inherit the designation.
        await Login();
        var template = new LocalEntryTests.SyntheticTemplates().Get(0)! with { Gameplay = original };
        using (var create = await f.EntryStore.PrepareCreateAsync(f.Account, "Sibling", template, 2, default))
        { create.Commit(); f.Account = create.Proposed; }
        var sibling = f.Account.Characters.Single(c => c.Id != actor.Id);
        int index = f.Account.Characters.IndexOf(f.Account.Characters.Single(c => c.Id == actor.Id));
        var active = await Roster(new(2, Client110GrowthSupportOperation.SongOfBlade851Designate, index, 1));
        Check.Equal((uint)actor.Id, active.CharacterIds.Single());
        var state = (await growthStore.ReadClient110GrowthSupportAsync(f.Account, default))!;
        Check.Equal((uint)actor.Id, state.Levelup368.DesignatedCharacterId);
        Check.True(state.SongOfBlade851.FindCharacter(actor.Id) is { IsBlade: true });
        await Select(sibling.Id);
        await f.Save(f.Account.Selected! with { Level = 56 });
        await NoWrite(Context(active), recover);
        await NoWrite(Context(active with { CharacterIds = [sibling.Id] }), recover, LocalGameplayStatus.LeaseLost);

        await Login();
        var town = await Roster(sync);
        await Select(actor.Id, LocalEntryPhase.TownReady);
        await NoWrite(Context(town), recover);
        await Login();
        var current = await Roster(sync);
        await Select(actor.Id);
        var context = Context(current);
        Check.True(Client110AccelerationRoster.Enabled(context.Snapshot, f.Account, actor.Id));
        await NoWrite(Context(town), recover); // old owner and epoch
        await NoWrite(f.Context(), recover);
        await NoWrite(context, new LocalAutomaticAwakeningRecoverCommand(), LocalGameplayStatus.Unchanged);

        string unchanged = await f.ReadFactsAsync();
        var discarded = await executor.ExecuteAsync(recover, context, default);
        Check.True(discarded.Prepared is not null, $"Recovery not prepared: {discarded.Outcome?.Status}");
        discarded.Prepared!.Dispose();
        Check.Equal(unchanged, await f.ReadFactsAsync());
        await f.ExecuteMySqlAsync("CREATE TRIGGER fail_missed_first BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback'");
        try { await NoWrite(context, recover, LocalGameplayStatus.PersistenceFailure); }
        finally { await f.ExecuteMySqlAsync("DROP TRIGGER fail_missed_first"); }

        var assets = f.Assets;
        var effect = await executor.ExecuteAsync(recover, context, default);
        using (var write = effect.Prepared!)
        {
            Check.True(write.Commit() is null);
            var result = (LocalGameplayOutcome)write.Success.Outcome!;
            Check.True(result.Apply && result.Result == LocalGameplayStatus.Initialized);
            f.Account = result.Account;
            f.Assets = result.Assets!;
        }
        var repaired = f.Account.Selected!.Gameplay;
        Check.Equal(original.Progression with { GrowType = 0x14 }, repaired.Progression);
        Check.Equal((byte)fixedSkill.Cap(56, 0x14), repaired.Skills.Single(s => s.Id == 88).Level);
        Check.Equal(JsonSerializer.Serialize(original.Quests), JsonSerializer.Serialize(repaired.Quests));
        Check.True(LocalItemRules.SameAssets(assets, f.Assets));
        string committed = await f.ReadFactsAsync();
        await Login();
        var next = await Roster(sync);
        await Select(actor.Id);
        Check.True(LocalItemRules.SameProfile(repaired, f.Account.Selected!.Gameplay));
        Check.True(LocalItemRules.SameProfile(original, f.Account.Characters.Single(c => c.Id == sibling.Id).Gameplay));
        await NoWrite(Context(next), recover, LocalGameplayStatus.Unchanged);
        Check.Equal(committed, await f.ReadFactsAsync());
        Check.True(Client110GrowthSupportRules.SameState(state, (await growthStore.ReadClient110GrowthSupportAsync(f.Account, default))!));
    }
}
