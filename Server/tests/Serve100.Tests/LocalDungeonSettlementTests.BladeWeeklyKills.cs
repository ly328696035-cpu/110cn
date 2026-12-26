using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Tests;

internal static partial class LocalDungeonSettlementTests
{
    private static async Task BladeWeeklyKills()
    {
        const uint dungeon = 100002950;
        var room = new LocalDungeonRoom(0, 0, 901,
            [new(11, 1, 0), new(12, 1, 0), new(13, 1, 0), new(14, 1, 0), new(15, 1, 3)]);
        await using var f = await Seed("blade22", room, dungeonId: dungeon);
        var growth = Client110GrowthSupportCatalogData.Empty with
        {
            SongOfBlade851 = new(2, 1, 110, 110, [],
                [new(22, 3, "kill monster proper dungeon", [], 400, new(110, 1), new(110, 1), "kill")])
        };
        f.Store.BindClient110PartyEvents(null, growth, null);
        f.Store.InitializeClient110MainMission(new([], [], [(int)dungeon], [], 1, [], "proper"));
        ushort character = f.Account.Selected!.Id;
        var now = DateTimeOffset.UtcNow;
        async Task Save(Client110GrowthSupportCommand command)
        {
            var previous = await f.Store.ReadClient110GrowthSupportAsync(f.Account, default);
            var plan = Client110GrowthSupportRules.Plan(f.Account, f.Assets, previous, command, growth, null, now);
            using var write = await f.Store.PrepareClient110GrowthSupportAsync(f.Account, f.Assets, plan, default);
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        async Task<int> Count() => (await (await f.ColdStoreAsync()).ReadClient110GrowthSupportAsync(f.Account, default))!
            .SongOfBlade851.GetProgress(character).GetProgress(22);

        await Save(new(0, Client110GrowthSupportOperation.SongOfBlade851Designate));
        await Save(new(0, Client110GrowthSupportOperation.SongOfBlade851GameplayProgress,
            ProgressKind: Client110GrowthProgressKind.MonsterKill, ProgressTargetId: dungeon, ProgressDelta: 396));
        Check.Equal(396, await Count());
        var executor = new LocalDungeonCombatExecutor(f.Store, f.Quests, new LocalGameplayRulesTests.ProgressionCatalog(),
            new Exp(), new FoundationExecutor(), enabled: true);
        ushort first = LocalDungeonNavigation.ActorBase(f.Run);
        LocalDungeonDeathCommand Report(int i) => Death((uint)(first + i), character);
        var batch = new LocalDungeonDeathBatchCommand([Report(0), Report(1)]);
        var attempt = await executor.ExecuteAsync(batch, f.Context, default);
        Check.True(attempt.Prepared is not null);
        attempt.Prepared!.Dispose();
        Check.Equal(396, await Count());

        var committed = f.Apply(await executor.ExecuteAsync(batch, f.Context, default));
        Check.True(committed.Outcome is LocalDungeonDeathBatchOutcome { Apply: true, Items.Length: 2 });
        Check.True(!f.Run.DungeonCleared);
        Check.Equal(398, await Count());
        var replay = f.Apply(await Combat(f, Report(1)));
        Check.True(replay.Outcome is LocalDungeonCombatOutcome { Result: LocalDungeonCombatStatus.Replay });
        Check.Equal(398, await Count());
        await Kill(f, (ushort)(first + 2));
        Check.Equal(399, await Count());
        var finish = f.Apply(await executor.ExecuteAsync(new LocalDungeonDeathBatchCommand([Report(3), Report(4)]), f.Context, default));
        Check.True(finish.Outcome is LocalDungeonDeathBatchOutcome { Apply: true, Items.Length: 2 });
        Check.True(f.Run.DungeonCleared);
        Check.Equal(400, await Count());
    }
}
