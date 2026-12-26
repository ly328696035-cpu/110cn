using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalDungeonSettlementTests
{
    private sealed class GuildResultRoute(string status) : IFrameHandler
    {
        public ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
            => ValueTask.FromResult(new RouteResult(status));
    }

    private static async Task GuildSettlement()
    {
        var bootstrap = new SyntheticBootstrapExecutor();
        await using var session = new GameSession(16, bootstrap);
        await using var f = await Seed("guildclear", owner: session.Id);
        bootstrap.Fixture = f;
        var definition = new LocalGuildDefinition(300000, new string('A', 64));
        f.Store.BindGuildDefinition(definition);
        void Save(IPreparedLocalAssetsWrite write)
        {
            using (write)
            {
                write.Commit();
                f.Account = write.ProposedAccount;
                f.Assets = write.ProposedAssets;
            }
        }
        var gold = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [], new(Gold: 300000));
        Save(await f.Store.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, gold, default));
        Save(await f.Store.PrepareGuildCreateAsync(f.Account, f.Assets, "Victory", definition, default));
        ushort actor = f.Account.Selected!.Id;
        uint guild = f.Account.Selected.Gameplay.Guild!.Id;
        var ext = new Client110GuildStateStore(persistence: f.Store);
        async Task Project(string status, int expectedNotices)
        {
            await session.SubmitAsync(new SyntheticBootstrapCommand());
            var frames = new List<WirePacket>();
            var context = LocalGuildGrowthHostTests.Context(session, frames) with { Client110Bridge = true };
            var builder = new RouteTableBuilder();
            builder.AddUnique(RouteTableBuilder.GameKey(46), new GuildResultRoute(status), "Play");
            Client110GuildRuntimeBridge.Apply(builder, ext, f.Store);
            var route = builder.Build().Single(item => item.Key.Opcode == 46).Value;
            await route.HandleAsync(LocalGuildGrowthHostTests.Packet(46, 7, []), context, default);
            Check.Equal(expectedNotices, frames.Count);
            Check.True(frames.All(frame => frame.Opcode == 70 && frame.Sequence == 7));
        }
        async Task<Client110GuildRecord> Load()
        {
            var cold = new Client110GuildStateStore(persistence: await f.ColdStoreAsync());
            return cold.Read(guild, DateTimeOffset.UtcNow, record => record);
        }

        Check.Equal(LocalDungeonSettlementStatus.Rejected, (await Execute(f, Play())).Result);
        await Kill(f, 402);
        await Kill(f, 403);
        Check.Equal(LocalDungeonSettlementStatus.Entered, (await Execute(f, Boss(owner: actor))).Result);
        Check.Equal(0, (await Load()).MileageHistory.Count);
        await Project("LocalDungeonSettlementResultDeferred", 0);
        await Project("LocalDungeonSettlementPersistenceFailure", 0);
        await Project("LocalDungeonSettlementCompleted", 0); // no durable result yet
        Check.Equal(0, (await Load()).MileageHistory.Count);
        var executor = new LocalDungeonSettlementExecutor(f.Store, f.Store, new FoundationExecutor());
        var aborted = await executor.ExecuteAsync(Play(), f.Context, default);
        Check.True(aborted.Prepared is not null);
        aborted.Prepared!.Dispose();
        Check.Equal(0, (await Load()).MileageHistory.Count);
        Check.True(!(await f.Store.ReadAssetsAsync(f.Account, default)).Receipts.ContainsKey(LocalDungeonSettlementRules.ResultKey(f.Run)));

        // A real failure while saving the extension must also roll back the result.
        await using (var db = await f.OpenSqlAsync())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TRIGGER guild_award_fail BEFORE UPDATE ON foundation_state FOR EACH ROW
                BEGIN
                    IF OLD.`key` = 'client110:guild:extension:v1' THEN
                        SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='guild award persistence failure';
                    END IF;
                END
                """;
            await cmd.ExecuteNonQueryAsync();
            try
            {
                Check.Equal(LocalDungeonSettlementStatus.PersistenceFailure, (await Execute(f, Play())).Result);
            }
            finally
            {
                cmd.CommandText = "DROP TRIGGER guild_award_fail";
                await cmd.ExecuteNonQueryAsync();
            }
        }
        Check.Equal(0, (await Load()).MileageHistory.Count);
        Check.True(!(await f.Store.ReadAssetsAsync(f.Account, default)).Receipts.ContainsKey(LocalDungeonSettlementRules.ResultKey(f.Run)));
        Check.Equal(LocalDungeonSettlementStatus.Completed, (await Execute(f, Play())).Result);
        await Project("LocalDungeonSettlementCompleted", 1);
        await Project("LocalGuildPartyCompleted", 1);
        await Project("LocalOrdinaryPartyResultReplay", 1);
        await Project("LocalDungeonSettlementRejected", 0);
        var earned = await Load();
        Check.Equal(1, earned.MileageHistory.Count);
        Check.Equal(5000UL, earned.Experience);
        Check.Equal(500u, earned.PublicFunds);
        Check.Equal(10u, earned.GuildPoints);
        Check.Equal(5000u, earned.Members[actor].TotalContribution);
        Check.Equal(30u, earned.Members[actor].GuildCoin);
        Check.Equal(f.Account.Selected.Name, earned.MileageHistory.Single().CharacterName);
        f.Store = await f.ColdStoreAsync();
        _ = new Client110GuildStateStore(persistence: f.Store);
        f.Assets = await f.Store.ReadAssetsAsync(f.Account, default);
        Check.True(f.Assets.Receipts.ContainsKey(LocalDungeonSettlementRules.ResultKey(f.Run)));
        Check.Equal(LocalDungeonSettlementStatus.ResultReplay, (await Execute(f, Play())).Result);
        Check.Equal(LocalDungeonSettlementStatus.ResultReplay, (await Execute(f, Play(1))).Result);
        var changedRank = new LocalDungeonPlayResultCommand(22, Play().CompleteBody.SetItem(10, 22));
        Check.Equal(LocalDungeonSettlementStatus.Rejected, (await Execute(f, changedRank)).Result);
        Check.Equal(1, (await Load()).MileageHistory.Count);
        Check.Equal(30u, (await Load()).Members[actor].GuildCoin);
    }
}
