using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalDungeonSettlementTests
{
    private static async Task AwakeningStageAdmission(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var skills = new LocalSkillCatalog(provider);
        skills.Prepare([0]);
        var catalog = new LocalDungeonCatalog(provider, quests);
        var definitions = catalog.PreparedDefinitions();
        await Run(9563, 9582, 39, 5, 7, 51, 4, "6E250000");
        await Run(9563, 9582, 39, 5, 7, 51, 4, "6E250000", reconnect: true);
        await Run(9554, 9583, 12, 0, 17, 75, 0x14, "6F250000");
        await Run(9563, 9582, 39, 5, 7, 51, 4, "6E250000", exhausted: true);
        await Run(9554, 9583, 12, 0, 17, 75, 0x14, "6F250000", exhausted: true);

        async Task Run(uint prior, uint target, ushort town, ushort area, int gate, byte level, byte grow, string id,
            bool reconnect = false, bool exhausted = false)
        {
            await using var f = await Seed("acceleration-awakening-" + prior, dungeonId: prior);
            var source = definitions.Single(d => d.Id == prior);
            var room = f.Run.Room!;
            f.Run = f.Run with { Gate = gate, Definition = source with { Start = room, Rooms = [], BossX = 0,
                BossY = 0, MinimumLevel = 1, Client110LevelAccelerationExperience = (uint)(level - 1) * 100 } };
            var initial = f.Account.Selected!;
            var now = DateTimeOffset.UtcNow;
            var progress = initial.Gameplay.Progression with { GrowType = grow, FatigueDay = LocalProgressionRules.DayKey(now) };
            if (exhausted)
            {
                Check.True(source.EntryFatigueCost > 0);
                progress = LocalProgressionRules.ChargeFatigue(progress with { Fatigue = source.EntryFatigueCost },
                    now, entry: true, cost: source.EntryFatigueCost);
            }
            var today = initial with { Gameplay = initial.Gameplay with { Progression = progress } };
            using (var write = await f.Store.PrepareGameplayChangeAsync(f.Account, f.Assets, today, f.Assets, default))
            { write.Commit(); f.Account = write.ProposedAccount; f.Assets = write.ProposedAssets; }
            var character = f.Account.Selected!;
            var atGate = character with { Town = town, Area = area, X = 125, Y = 284, Revision = character.Revision + 1 };
            using (var write = await f.Store.PrepareSaveAsync(f.Account, f.Account with { Selected = atGate, Characters = [atGate] }, false, default))
            { write.Commit(); f.Account = write.Proposed; }
            f.Assets = await f.Store.ReadAssetsAsync(f.Account, default);
            await Kill(f, 402);
            await Kill(f, 403);
            Check.Equal(LocalDungeonSettlementStatus.Entered, (await Execute(f, Boss())).Result);
            Check.Equal(LocalDungeonSettlementStatus.Completed, (await ClearPlay(f)).Result);
            Check.Equal(level, f.Account.Selected!.Level);
            var before = f.Account.Selected.Gameplay.Progression;
            var roster = new Client110AccelerationRoster(f.Account.Account, f.Account.OwnerGuid, f.Account.Epoch, [character.Id]);
            var clock = new CardClock();
            var owner = new LocalDungeonSettlementExecutor(f.Store, f.Store, new LocalRevivalExecutor(f.Store,
                new LocalDungeonExecutor(f.Store, towns, catalog, new FoundationExecutor(), f.Store, quests,
                    clientDelegatedCombat: true)), timeProvider: clock, skills: skills);
            async Task Send(SessionCommand command, object expected, bool designated = true)
            {
                var context = f.Context;
                if (designated)
                    context = context with { Snapshot = context.Snapshot with
                        { Modules = context.Snapshot.Modules!.Add(typeof(Client110AccelerationRoster), roster) } };
                var response = f.Apply(await owner.ExecuteAsync(command, context, default)).Outcome;
                var matched = response switch
                {
                    LocalDungeonOutcome d => expected.Equals(d.Result),
                    LocalDungeonSettlementOutcome s => expected.Equals(s.Result),
                    _ => false
                };
                if (!matched)
                    throw new InvalidDataException($"Awakening {target} {command.GetType().Name} expected {expected}, got " +
                        (response is LocalDungeonOutcome d ? $"{d.Result} {d.Reason}" :
                         response is LocalDungeonSettlementOutcome s ? $"{s.Result} {s.Reason}" : "no outcome"));
                if (command is LocalDungeonCardSkipCommand or LocalDungeonCardLayoutCommand
                    or LocalDungeonFreeCardCommand or LocalDungeonCardTimeoutCommand)
                    Check.Equal(designated ? LocalDungeonRechallengeStatus.Allowed : LocalDungeonRechallengeStatus.FatigueUnavailable,
                        ((LocalDungeonSettlementOutcome)response!).Rechallenge);
            }
            var exit = new LocalDungeonSettlementExitCommand(1, 0, [1, 0, 1]);
            if (exhausted)
            {
                Check.Equal((ushort)0, before.Fatigue);
                var snapshot = f.Context.Snapshot;
                snapshot = snapshot with { Modules = snapshot.Modules!.Add(typeof(Client110AccelerationRoster), roster) };
                Check.True(!Client110AccelerationAwakening.CanChain(snapshot, f.Account, f.Run with { Gate = gate + 1 }));
                Check.True(!Client110AccelerationAwakening.CanChain(snapshot, f.Account,
                    f.Run with { Definition = source with { Client110LevelAccelerationNextDungeon = 0 } }));
                Check.True(!Client110AccelerationAwakening.CanChain(snapshot, f.Account,
                    f.Run with { Gate = 4, Definition = definitions.Single(d => d.Id == 9511) }));
                var skip = new LocalDungeonCardSkipCommand { Client110Bridge = true };
                await Send(skip, LocalDungeonSettlementStatus.CardSkipObserved, designated: false);
                await Send(exit, LocalDungeonSettlementStatus.Rejected, designated: false);
                Check.True(f.Settlement is { ResultSent: true, ExitOption: null } && f.Run.DungeonCleared);
                await Send(skip, LocalDungeonSettlementStatus.CardSkipObserved);
                await Send(new LocalDungeonCardLayoutCommand { Client110Bridge = true }, LocalDungeonSettlementStatus.Layout);
                if (target == 9582)
                    await Send(Free() with { Client110Bridge = true }, LocalDungeonSettlementStatus.FreeCard);
                else
                {
                    clock.Tick += 4000;
                    await Send(new LocalDungeonCardTimeoutCommand(f.Run.RunId, f.Settlement!.FreeCardOpenedAt!.Value)
                        { Client110Bridge = true }, LocalDungeonSettlementStatus.FreeCard);
                }
            }
            await Send(exit, LocalDungeonSettlementStatus.Exited);
            Check.Equal(target, f.Settlement!.AccelerationNextDungeon);
            if (exhausted)
                await Send(exit, LocalDungeonSettlementStatus.ExitReplay);
            // 9582 is the observed 110CN C15/C16 pair. 9583 uses the same layout and the second PVF link.
            var select = new LocalDungeonSelectCommand(LocalDungeonPackets.ReadSelector(Convert.FromHexString(id))) { Client110Native = true };
            var request = RequestParser.Enter(Convert.FromHexString(id + "0200000000FFFF00000000000000000000"));
            var enter = new LocalDungeonEnterCommand(request.Dungeon, Client110DungeonModule.SupportedOptions110(request), request.QuestHint)
                { Difficulty = request.Difficulty, ChallengeStage = request.Field5 };
            if (reconnect)
            {
                var store = await f.ColdStoreAsync();
                f.Account = await store.ReadLocalEntryAsync(f.Account.OwnerGuid, f.Account.Epoch, default);
                f.Assets = await store.ReadAssetsAsync(f.Account, default);
                f.Run = LocalDungeonState.Empty;
                f.Settlement = null;
            }
            await Send(select, LocalDungeonStatus.Rejected, false);
            await Send(select, LocalDungeonStatus.SelectorOpened);
            await Send(enter, LocalDungeonStatus.Rejected, false);
            await Send(enter, LocalDungeonStatus.EntryStarted);
            await Send(enter, LocalDungeonStatus.EntryReplay);
            await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
            for (byte x = 1; x <= f.Run.Definition!.BossX; x++)
            {
                await Send(new LocalDungeonMoveCommand(x, 0), LocalDungeonStatus.RoomStarted);
                await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
                var scene = f.Run.Scene!;
                ushort first = LocalDungeonNavigation.SceneActorBase(f.Run);
                for (int i = 0; i < scene.Monsters.Length; i++)
                    if (scene.Monsters[i].BlocksRoom) await Kill(f, checked((ushort)(first + i)));
            }
            if (target == 9582)
            {
                Check.True(!f.Run.DungeonCleared);
                await Send(new LocalDungeonMoveCommand(2, 0) { Layer = true, Sequence = 20 }, LocalDungeonStatus.RoomStarted);
                await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
                Check.Equal(53762u, f.Run.Scene!.MapId);
                await Kill(f, LocalDungeonNavigation.SceneActorBase(f.Run));
            }
            Check.True(f.Run.DungeonCleared);
            ushort actor = LocalDungeonNavigation.SceneActorBase(f.Run);

            if (reconnect)
            {
                await Send(new LocalDungeonMoveCommand(2, 0) { Layer = true, Sequence = 21 }, LocalDungeonStatus.RoomStarted);
                await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
                Check.Equal(53727u, f.Run.Scene!.MapId);
            }
            await Send(Confirmation(actor, character.Id), LocalDungeonSettlementStatus.Entered);
            await Send(Play(), LocalDungeonSettlementStatus.Rejected, false);
            await Sql(f, "CREATE TRIGGER awakening_fail BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback'");
            await Send(Play(), LocalDungeonSettlementStatus.PersistenceFailure);
            Check.Equal(grow, f.Account.Selected!.Gameplay.Progression.GrowType);
            await Sql(f, "DROP TRIGGER awakening_fail");
            await Send(Play(), LocalDungeonSettlementStatus.Completed);
            await Send(Play(), LocalDungeonSettlementStatus.ResultReplay);
            var cold = await f.ColdStoreAsync();
            var saved = (await cold.ReadLocalEntryAsync(f.Account.OwnerGuid, f.Account.Epoch, default)).Selected!;
            Check.Equal((byte)(grow + 16), saved.Gameplay.Progression.GrowType);
            if (target == 9582)
                Check.True(saved.Gameplay.Skills.Any(row => row.Id == 88 && row.Level == 1));
            Check.Equal(before.Experience, saved.Gameplay.Progression.Experience);
            Check.Equal(before.Fatigue, saved.Gameplay.Progression.Fatigue);
            var active = saved with { Client110LevelAcceleration = true };
            Check.True(!catalog.AvailableForCharacter(gate, active).Contains(target));
            Check.True(catalog.AvailableForCharacter(target == 9582 ? 6 : 19, active).Contains(target == 9582 ? 9531u : 9555u));
        }
    }
}
