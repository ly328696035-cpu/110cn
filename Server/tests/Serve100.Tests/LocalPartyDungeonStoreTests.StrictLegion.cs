using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalPartyDungeonStoreTests
{
    private static async Task StrictLegionCosts()
    {
        await using var first = new GameSession(16, new LocalPartyDungeonCoordinatorTests.Publisher());
        await using var last = new GameSession(16, new LocalPartyDungeonCoordinatorTests.Publisher());
        await using var fixture = await Fixture.Create([first.Id, last.Id]);
        var token = fixture.Token;
        var now = DateTimeOffset.UtcNow;
        long week = Client110LegionEntries.CurrentWeek(now);
        var second = fixture.Members[^1];
        var executor = new LocalCommerceExecutor(fixture.Store, new Client110BakalRaidTests.DummyCommerceCatalog(),
            new SoloTicket(second.Assets!.Items.Single().Template), new FoundationExecutor(), clock: () => now);
        LocalEndgameAdmissionCommand Charge(Client110LegionSlot slot) =>
            new("legion:" + Guid.NewGuid().ToString("N"), "军团", 30)
            {
                AdvancedEntry = new(fixture.Store, 0, now, () => now) { Legion = new(slot, 1) }
            };
        async Task Solo(LocalEndgameAdmissionCommand request, LocalCommerceStatus status, bool prepare)
        {
            var cold = fixture.Cold();
            var current = await cold.ReadLocalEntryAsync(last.Id, second.Account.Epoch, token);
            var inventory = await cold.ReadAssetsAsync(current, token);
            var context = new CommandContext(last.Id, new(true, 0, null,
                new IModuleState[] { current, inventory }.ToImmutableDictionary(s => s.GetType())));
            var effect = await executor.ExecuteAsync(request, context, token);
            using var pending = effect.Prepared;
            var actual = pending is null ? effect : pending.Commit() ?? pending.Success;
            var result = (LocalCommerceOutcome)actual.Outcome!;
            Check.True(result.Result == status, $"{result.Result}: {result.Reason}");
            Check.Equal(prepare, pending is not null);
        }
        async Task Verify(ushort solo, ushort cloister, ushort dusky, ushort preBakal = 0)
        {
            var cold = fixture.Cold();
            foreach (var participant in fixture.Members)
            {
                var original = participant.Account;
                var current = await cold.ReadLocalEntryAsync(original.OwnerGuid, original.Epoch, token);
                var assets = await cold.ReadAssetsAsync(current, token);
                var usage = await cold.ReadLegionEntriesAsync(current.Account, current.Selected!.Id, week, token);
                ushort ispins = original.OwnerGuid == last.Id ? solo : (ushort)0;
                Check.Equal(ispins, usage.Ispins);
                Check.Equal(cloister, usage.Cloister);
                Check.Equal(dusky, usage.Dusky);
                Check.Equal(preBakal, usage.PreBakal);
                int charges = ispins + cloister + dusky;
                Check.Equal((ushort)(156 - charges * 30), current.Selected.Gameplay.Progression.Fatigue);
                Check.Equal(charges, assets.Receipts.Count);
                Check.Equal(10u, assets.Items.Single().Count);
            }
        }

        var ispins = Charge(Client110LegionSlot.Ispins);
        await fixture.Sql("CREATE TRIGGER fail_legion_entry BEFORE INSERT ON foundation_state FOR EACH ROW BEGIN IF NEW.`key` LIKE 'client110-legion-entry:%' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='entry rollback'; END IF; END");
        try { await Solo(ispins, LocalCommerceStatus.PersistenceFailure, false); }
        finally { await fixture.Sql("DROP TRIGGER fail_legion_entry"); }
        await Verify(0, 0, 0);
        await Solo(ispins, LocalCommerceStatus.EndgameAdmitted, true);
        await Solo(ispins, LocalCommerceStatus.EndgameAdmitted, false);
        await Solo(Charge(Client110LegionSlot.Ispins), LocalCommerceStatus.Rejected, false);
        await Verify(1, 0, 0);

        await using var world = new LocalPartyWorld();
        var players = new List<LocalPartyDungeonCoordinatorTests.Player>();
        foreach (var session in new[] { first, last })
        {
            var initial = fixture.Members.Single(m => m.Account.OwnerGuid == session.Id);
            var account = await fixture.Store.ReadLocalEntryAsync(session.Id, initial.Account.Epoch, token);
            var player = new LocalPartyDungeonCoordinatorTests.Player(session);
            await player.Publish(account, await fixture.Store.ReadAssetsAsync(account, token),
                new LocalChannelState(LocalChannelKind.Town) { SelectionGeneration = 1 });
            players.Add(player);
        }
        var leader = players[0].Identity;
        Check.True((await world.InviteAsync(leader, players[1].Identity, 1)).Accepted);
        Check.True((await world.AnswerAsync(players[1].Identity, leader.Character, true)).Accepted);
        var coordinator = new LocalPartyDungeonCoordinator(world, fixture.Store, fixture.Store, fixture.Store,
            new LocalPartyDungeonCoordinatorTests.Towns(), new LocalPartyDungeonCoordinatorTests.DungeonCatalog());
        Client110PartyEndgameAdmission Party(Client110LegionSlot slot) =>
            new(world.For(leader)!, null, 0, now, Charge(slot)) { Clock = () => now };
        Check.False((await coordinator.AdmitEndgamePartyAsync(leader, Party(Client110LegionSlot.Ispins), token)).Accepted);
        await Verify(1, 0, 0);
        var cloister = Party(Client110LegionSlot.Cloister);
        await fixture.Sql($"CREATE TRIGGER fail_legion_member BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.id={players[1].Identity.Character} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='party rollback'; END IF; END");
        try { Check.False((await coordinator.AdmitEndgamePartyAsync(leader, cloister, token)).Accepted); }
        finally { await fixture.Sql("DROP TRIGGER fail_legion_member"); }
        await Verify(1, 0, 0);
        Check.True((await coordinator.AdmitEndgamePartyAsync(leader, cloister, token)).Accepted);
        Check.False((await coordinator.AdmitEndgamePartyAsync(leader, cloister, token)).Accepted);
        await Verify(1, 1, 0);
        Check.True((await coordinator.AdmitEndgamePartyAsync(leader, Party(Client110LegionSlot.Dusky), token)).Accepted);
        await Verify(1, 1, 1);

        var team = players.Select(p => p.Account).ToImmutableArray();
        var attempt = Guid.NewGuid();
        await Check.ThrowsAsync<InvalidDataException>(() =>
            fixture.Store.EnterPreBakalAsync(team, attempt, week, 1, () => now.AddDays(7), token));
        await Verify(1, 1, 1);
        await fixture.Store.EnterPreBakalAsync(team, attempt, week, 1, () => now, token);
        await fixture.Cold().EnterPreBakalAsync(team, attempt, week, 1, () => now, token);
        await Check.ThrowsAsync<InvalidDataException>(() =>
            fixture.Store.EnterPreBakalAsync(team, Guid.NewGuid(), week, 1, () => now, token));
        await Verify(1, 1, 1, 1);
        var nextWeek = Client110LegionEntries.CurrentWeek(now.AddDays(7));
        var reset = await fixture.Cold().ReadLegionEntriesAsync(team[0].Account, leader.Character, nextWeek, token);
        Check.Equal(new Client110LegionEntries(nextWeek), reset);
    }
}
