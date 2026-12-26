using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;
using static Serve100.Protocol.Client110DungeonAndLifePackets;

namespace Serve100.Tests;

internal static class Client110FarmHandlerTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
        {
            yield return ("110CN farm Host MySQL native planting, recovery after lost ACK, replay and day boundary",
                () => Run(pvf, profile));
            yield return ("110CN farm tutorial MySQL saved progress grants one seed bag and handles rollback",
                () => Lesson(pvf, profile));
        }
    }

    private sealed class Clock(long now) : TimeProvider
    {
        public long Now = now;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }

    private sealed class Bootstrap : ICommandExecutor
    {
        public QuestCinematicTests.Fixture Fixture { get; set; } = null!;
        public ICommandExecutor Farm { get; set; } = null!;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is ObserveFrameCommand { Name: "FarmBootstrap" }
                ? ValueTask.FromResult(new CommandEffect("FarmBootstrap",
                    new LocalSocialOutcome("Seeded", [Fixture.Account, Fixture.Assets, Fixture.Replay])))
                : Farm.ExecuteAsync(command, context, token);
    }

    private static async Task Lesson(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = Client110FarmCatalog.Create(provider, new LocalPvfItemTemplates(provider));
        var bootstrap = new Bootstrap();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        var layout = (IClient110DungeonAndLifeStore)f.AssetsStore;
        bootstrap.Fixture = f;
        var skills = new LocalSkillsExecutor(f.AssetsStore, new LocalGameplayRulesTests.SkillsCatalog(), f.Progression, f.Executor());
        bootstrap.Farm = new Client110FarmExecutor((IClient110FarmStore)f.AssetsStore, catalog, skills, TimeProvider.System);
        await f.Position(136, 0, 100, 100);
        await session.SubmitAsync(new ObserveFrameCommand("FarmBootstrap"));
        var handler = Client110BridgeModule.Routes().Single(x => x.Key.Opcode == 1907).Value;
        var replies = new List<WirePacket>();
        var context = new RouteContext(session, (bytes, _) =>
        {
            replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        ushort seq = 0;
        async Task Dispatch(byte step, bool accept, bool fresh = true)
        {
            replies.Clear();
            var body = new PacketWriter(5).U32(400001302).U8(step).Bytes();
            await handler.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer,
                1, 1907, ++seq, false, body, []), context with { NativeRequestIsNew = fresh }, default);
            f.Sync(session);
            ushort[] order = !accept ? [1907] : step == 53 ? [13, 1907, 2082] : [1907, 2082];
            Check.True(replies.Select(x => x.Opcode).SequenceEqual(order));
            Check.Bytes(accept ? new byte[] { 1 } : new byte[] { 0, 1, 0 }, replies.Single(x => x.Class == 1).Body);
            if (accept) Check.Equal(step, f.Account.Selected!.Gameplay.DungeonAndLifeTutorials![400001302]);
        }
        Task<Client110DungeonAndLifeState> Read() => layout.ReadAsync(f.Account.Account, default);
        Check.True(await layout.TryMutateAsync(f.Account, state => state with { Buildings = [new(2, 5, 5)] }, default));
        foreach (byte save in new byte[] { 1, 3, 16, 25, 32, 40 }) await Dispatch(save, true);
        await Dispatch(53, false);
        Check.True(await layout.TryMutateAsync(f.Account, state => Client110DungeonAndLifeRules.TryApplyBuild(
            state, 1, 2, 0, 0, 0, 20, 10, 10, 0, 0, out _), default));
        await Dispatch(53, false, false);
        var before = f.Account;
        var original = f.Assets;
        await f.ExecuteMySqlAsync("CREATE TRIGGER reject_lesson BEFORE UPDATE ON foundation_state FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='lesson rollback'");
        await Dispatch(53, false);
        await f.ExecuteMySqlAsync("DROP TRIGGER reject_lesson");
        Check.True(!(await Read()).TutorialSeedGranted);
        Check.Equal((byte)40, f.Account.Selected!.Gameplay.DungeonAndLifeTutorials![400001302]);
        Check.True(!(await f.AssetsStore.ReadAssetsAsync(f.Account, default)).Items.Any(x => x.Template.TemplateId == 10333134));
        await Dispatch(53, true);
        var revision = f.Assets.Revision;
        await Dispatch(53, true);
        Check.Equal(revision, f.Assets.Revision);
        var saved = await Read();
        Check.True(saved.TutorialSeedGranted);
        var replay = Client110FarmRules.Plan(before, original, saved, new LocalDungeonAndLifeTutorialCommand(400001302, 53),
            catalog, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Check.True(replay is not null && ReferenceEquals(replay.Assets, original));
        await f.Reconnect(Guid.NewGuid());
        Check.Equal((byte)53, f.Account.Selected!.Gameplay.DungeonAndLifeTutorials![400001302]);
        var bag = f.Assets.Items.Single(x => x.Template.TemplateId == 10333134);
        Check.Equal(1u, bag.Count);
        var boxes = new LocalPvfGiftBoxCatalog(provider);
        boxes.Prepare([10333134]);
        var opened = LocalGiftBoxRules.Open(f.Account, f.Assets, bag.Slot, [], boxes.Get(10333134)!, DateTimeOffset.UtcNow);
        Check.Equal(3u, opened.Items.Single(x => x.Template.TemplateId == 10332626).Count);
    }

    private static async Task Run(string pvf, string profile)
    {
        const uint field = 20, seed = 10332626, fruit = 10332583;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = Client110FarmCatalog.Create(provider, new LocalPvfItemTemplates(provider));
        Check.True(catalog.Seeds.Count == 12 && catalog.Fountain.Count == 20);
        var bootstrap = new Bootstrap();
        var clock = new Clock(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        var layout = (IClient110DungeonAndLifeStore)f.AssetsStore;
        bootstrap.Fixture = f;
        bootstrap.Farm = new Client110FarmExecutor((IClient110FarmStore)f.AssetsStore, catalog, f.Executor(), clock);
        await f.Position(136, 0, 100, 100);
        var grant = LocalAssetsRules.PlanGrant(f.Account, f.Assets,
            LocalGiftBoxRules.Grant(catalog.Items[seed], 3, clock.GetUtcNow()));
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, grant, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        await session.SubmitAsync(new ObserveFrameCommand("FarmBootstrap"));
        var handler = new Client110DungeonAndLifeModule(layout).Routes().Single(x => x.Key.Opcode == FarmOpcode).Value;
        var replies = new List<WirePacket>();
        bool disconnect = false;
        var context = new RouteContext(session, (bytes, _) =>
        {
            var packet = PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient);
            if (disconnect && packet.Opcode == FarmOpcode) throw new IOException("Test lost ACK");
            replies.Add(packet);
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        async Task Dispatch(byte action, ushort seq, bool accept, bool fresh = true)
        {
            replies.Clear();
            var body = new PacketWriter(9).U8(action).U32(field).U32(seed).Bytes();
            var result = await handler.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer,
                1, FarmOpcode, seq, false, body, []), context with { NativeRequestIsNew = fresh }, default);
            f.Sync(session);
            Check.Equal(accept ? "Client110FarmCommitted" : "Client110FarmRejected", result.Outcome);
            Check.True(replies.All(x => x.Sequence == seq));
            ushort[] order = !accept ? [1924] : action switch
            {
                1 => [13, 2096, 2090, 1924],
                2 => [2096, 1924, 2090],
                _ => [13, 2096, 1924, 2090]
            };
            Check.True(replies.Select(x => x.Opcode).SequenceEqual(order));
            Check.Bytes(accept ? FarmAccepted() : FarmRejected(), replies.Single(x => x.Class == 1).Body);
            if (accept && action != 2) Check.Bytes(Client110AssetsSkillsModule.OrdinaryBagPacket110(f.Assets), replies[0].Body);
        }
        Task<Client110DungeonAndLifeState> Read() => layout.ReadAsync(f.Account.Account, default);
        async Task Project(uint id, uint time)
        {
            replies.Clear();
            await Client110DungeonAndLifeModule.ProjectEntryAsync(context, 100, layout, default, catalog);
            Check.True(replies.Select(x => x.Opcode).SequenceEqual(new ushort[] { 2089, 2086, 2096, 2090 }));
            Check.Bytes(FarmNotice([new(field, id, time, 0)]), replies.Last().Body);
        }
        await Dispatch(1, 10, false); // no active plot
        Check.True(await layout.TryMutateAsync(f.Account, state => state with { Buildings = [new(2, 4, 4), new(field, 12, 12)] }, default));
        await Project(uint.MaxValue, uint.MaxValue);
        Check.Bytes(PlayPointNotice(60), replies[2].Body);
        await Dispatch(1, 11, true);
        Check.Bytes(PlayPointNotice(56), replies[1].Body);
        await Project(seed, (uint)(clock.Now + 300));
        await Dispatch(3, 12, false);
        await Dispatch(2, 13, true);
        await Dispatch(1, 11, false, false);
        Check.True((await Read()).Crops.IsEmpty);
        await Dispatch(1, 14, true);
        await Dispatch(2, 13, false, false);
        Check.True((await Read()).Crops.Length == 1);
        clock.Now += 300;
        await Dispatch(2, 15, false);
        disconnect = true;
        await Check.ThrowsAsync<IOException>(() => Dispatch(3, 16, true));
        f.Sync(session);
        disconnect = false;
        await Project(uint.MaxValue, uint.MaxValue);
        await Dispatch(3, 17, false);
        var db = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
        Check.Equal(1u, db.Items.Single(x => x.Template.TemplateId == seed).Count);
        Check.Equal(1u, db.Items.Single(x => x.Template.TemplateId == fruit).Count);

        var before = new DateTimeOffset(2026, 12, 26, 5, 59, 59, TimeSpan.FromHours(8)).ToUnixTimeSeconds();
        var legacy = new Client110DungeonAndLifeState { PlayPoint = 3, Buildings = [new(2, 4, 4), new(field, 12, 12), new(5, 25, 12, 2)] };
        var plant = new Client110FarmCommand(1, field, seed);
        Check.True(Client110FarmRules.Plan(f.Account, db, legacy, plant, catalog, before) is null);
        Check.Equal(10, catalog.FieldLevels.Count);
        Check.True(!catalog.FieldLevels.ContainsKey(22) && catalog.FieldLevels[24] == 2);
        var locked = legacy with { PlayPoint = 4, Buildings = [new(2, 4, 4), new(24, 12, 12)] };
        Check.True(Client110FarmRules.Plan(f.Account, db, locked, plant with { FieldId = 24 }, catalog, before) is null);
        Check.True(Client110FarmRules.Plan(f.Account, db, locked with { Buildings = [new(2, 4, 4, 2), new(24, 12, 12)] },
            plant with { FieldId = 24 }, catalog, before) is not null);
        var planned = Client110FarmRules.Plan(f.Account, db, legacy with { PlayPoint = 4 }, plant, catalog, before)!;
        Check.Equal((uint)(before + 285), planned.Next.Crops.Single().ReadyAt);
        Check.Equal(0u, Client110FarmRules.AvailablePoints(planned.Next, catalog, before));
        Check.Equal(62u, Client110FarmRules.AvailablePoints(planned.Next, catalog, before + 1));
        Check.True(Client110DungeonAndLifeRules.TryApplyBuild(planned.Next, 3, 2, 0, 0, 0, field, 12, 12, 0, 0, out _) is null);
        Check.True(Client110DungeonAndLifeRules.TryApplyBuild(planned.Next, 1, 2, 0, 0, 0, field, 13, 12, 0, 0, out _) is null);
    }
}
