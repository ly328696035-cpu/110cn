using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;
using Weekly = Serve100.Game.Client110AdvancedDungeonWeeklyRules;

namespace Serve100.Tests;

internal static partial class LocalPartyDungeonStoreTests
{
    private sealed class SoloTicket(LocalItemTemplate ticket) : ILocalItemTemplates
    {
        public LocalItemTemplate? Get(uint id) => ticket.TemplateId == id ? ticket : null;
    }

    private static async Task SoloAdvancedCosts(bool noblesse)
    {
        var owner = Guid.NewGuid();
        await using var fixture = await Fixture.Create([owner]);
        var member = fixture.Members.Single();
        var token = fixture.Token;
        var account = member.Account;
        var actor = account.Selected!.Id;
        var now = DateTimeOffset.UtcNow;
        long week = Weekly.CurrentWeek(now);
        var store = (IClient110AdvancedDungeonStore)fixture.Store;
        var executor = new LocalCommerceExecutor(fixture.Store, new Client110BakalRaidTests.DummyCommerceCatalog(),
            new SoloTicket(member.Assets!.Items.Single().Template), new FoundationExecutor(), clock: () => now);
        uint dungeon = noblesse ? Weekly.NoblesseBoardFinalDungeonId : Weekly.WhiteCloudValleyDungeonId;
        ushort cost = noblesse ? (ushort)60 : (ushort)30;
        Client110NoblessePersistedState? proposed = null;
        if (noblesse)
        {
            // Previous releases persisted a run counter without a reward run ID.
            var old = await store.MutateNoblesseAsync(account.Account, s => s with
            {
                ActiveCharacterId = actor, Difficulty = 1, RunCounter = 2, RewardDeliverySequence = 1
            }, token);
            proposed = old with
            {
                RoomState = 1, BoardInitialized = true, RunCounter = 3, RewardRunId = Guid.NewGuid(),
                Areas = Enumerable.Range(0, 48).Select(i => new Client110NoblessePersistedArea((uint)i, 0, 0, 0, 0, 0, 0)).ToImmutableArray()
            };
        }
        var start = new LocalEndgameAdmissionCommand("adv:test:" + Guid.NewGuid().ToString("N"),
            noblesse ? "贵族机要" : "白云溪谷", cost, OptionalTicketIds: [110u])
        {
            PriorityTicketIds = [110u],
            AdvancedEntry = new(store, dungeon, now, () => now, proposed)
        };
        async Task Submit(LocalEndgameAdmissionCommand request, LocalCommerceStatus status, bool prepare)
        {
            var cold = fixture.Cold();
            var current = await cold.ReadLocalEntryAsync(owner, account.Epoch, token);
            var inventory = await cold.ReadAssetsAsync(current, token);
            var context = new CommandContext(owner, new(true, 0, null,
                new IModuleState[] { current, inventory }.ToImmutableDictionary(s => s.GetType())));
            var effect = await executor.ExecuteAsync(request, context, token);
            using var pending = effect.Prepared;
            var actual = pending is null ? effect : pending.Commit() ?? pending.Success;
            var outcome = (LocalCommerceOutcome)actual.Outcome!;
            Check.True(outcome.Result == status, $"{outcome.Result}: {outcome.Reason}");
            Check.Equal(prepare, pending is not null);
        }
        async Task Verify(byte count)
        {
            var cold = fixture.Cold();
            var current = await cold.ReadLocalEntryAsync(owner, account.Epoch, token);
            var inventory = await cold.ReadAssetsAsync(current, token);
            var advanced = (IClient110AdvancedDungeonStore)cold;
            var weekly = await advanced.ReadWeeklyAsync(account.Account, token);
            Check.Equal(count, Weekly.ReadUsage(weekly, week, actor, dungeon).EntryUsed);
            Check.Equal((byte)0, Weekly.ReadUsage(weekly, week, actor, dungeon).RewardUsed);
            Check.Equal(10u - count, inventory.Items.Single().Count);
            Check.Equal((ushort)(156 - cost * count), current.Selected!.Gameplay.Progression.Fatigue);
            Check.Equal(count, inventory.Receipts.Count);
            if (noblesse)
            {
                var saved = await advanced.ReadNoblesseAsync(account.Account, token);
                Check.Equal(2 + count, saved.RunCounter);
                Check.Equal(1, saved.RewardDeliverySequence);
                Check.Equal(count == 1 ? proposed!.RewardRunId : Guid.Empty, saved.RewardRunId);
                Check.Equal(count == 1, saved.UsedEnhancedTicket);
                Check.Equal(count == 1, saved.BoardInitialized);
                Check.Equal(48 * count, saved.Areas.Length);
            }
            else Check.Equal(count, Weekly.ReadUsage(weekly, week, actor, Weekly.SolidarisDungeonId).EntryUsed);
        }

        // Fail the last write, after the ticket and fatigue have already been staged.
        string operation = noblesse ? "UPDATE" : "INSERT";
        string prefix = noblesse ? "client110-noblesse" : "client110-adv-weekly";
        await fixture.Sql($"CREATE TRIGGER fail_solo_entry BEFORE {operation} ON foundation_state FOR EACH ROW BEGIN IF NEW.`key` LIKE '{prefix}:%' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='solo rollback'; END IF; END");
        try { await Submit(start, LocalCommerceStatus.PersistenceFailure, false); }
        finally { await fixture.Sql("DROP TRIGGER fail_solo_entry"); }
        await Verify(0);
        await Submit(start with
        {
            FreeFatigueTicketIds = [110u], AdvancedEntry = start.AdvancedEntry with { Clock = () => now.AddDays(7) }
        }, LocalCommerceStatus.PersistenceFailure, true);
        await Verify(0);
        await Submit(start, LocalCommerceStatus.EndgameAdmitted, true);
        await Verify(1);
        await Submit(start, LocalCommerceStatus.EndgameAdmitted, false);
        await Verify(1);
        var fresh = start with { DeliveryKey = "adv:test:" + Guid.NewGuid().ToString("N") };
        if (noblesse)
        {
            // A new key must not be able to overwrite the in-progress run.
            await Submit(fresh, LocalCommerceStatus.Rejected, false);
            await Verify(1);
        }
        else
        {
            await Submit(fresh with
            {
                ContentName = "索利达里斯", AdvancedEntry = start.AdvancedEntry with { DungeonId = Weekly.SolidarisDungeonId }
            }, LocalCommerceStatus.EndgameAdmitted, true);
            await Verify(2);
            await Submit(fresh with { DeliveryKey = "adv:test:" + Guid.NewGuid().ToString("N") }, LocalCommerceStatus.Rejected, false);
            await Verify(2);

            // The two entries above use the old counter-only shape, shared between the two maps.
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            async Task Clear(Guid runId, uint map, byte expected)
            {
                var cold = (IClient110AdvancedDungeonStore)fixture.Cold();
                await cold.MutateWeeklyAsync(account.Account,
                    state => Weekly.RecordCardClear(state, week, actor, map, runId), token);
                var saved = await ((IClient110AdvancedDungeonStore)fixture.Cold()).ReadWeeklyAsync(account.Account, token);
                foreach (var id in new[] { dungeon, Weekly.SolidarisDungeonId })
                {
                    var usage = Weekly.ReadUsage(saved, week, actor, id);
                    Check.Equal((byte)2, usage.EntryUsed);
                    Check.Equal(expected, usage.RewardUsed);
                    Check.True(usage.CardClearRuns?.Count == expected && usage.CardClearRuns.Contains(runId));
                }
                Check.Equal((byte)0, Weekly.ReadUsage(saved, week + 1, actor, map).RewardUsed);
            }
            await Clear(first, dungeon, 1);
            await Clear(first, dungeon, 1);
            await Clear(second, Weekly.SolidarisDungeonId, 2);
            await Clear(first, dungeon, 2);
        }
    }
}
