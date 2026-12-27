using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110AdvancedAndNoblesseTests
{
    private static async Task GaeBolgSharedExitReturnsWholeParty()
    {
        await VerifyGaeBolgPartyAsync(1645, [1]);
        await VerifyGaeBolgPartyAsync(42, []);
    }

    private static async Task GaeBolgSharedClearBeforeProjection() => await VerifyGaeBolgPartyAsync(39, []);

    private static async Task VerifyGaeBolgPartyAsync(ushort opcode, byte[] body)
    {
        bool combat = opcode == 39;
        const uint finalFloor = 100003325;
        await using var world = new LocalPartyWorld();
        await using var leader = new GameSession(32, new LocalPartyDungeonGuardExecutor(new SeedExecutor()));
        await using var follower = new GameSession(32, new LocalPartyDungeonGuardExecutor(new SeedExecutor()));
        GameSession[] sessions = [leader, follower];
        var store = new LocalPartyDungeonCoordinatorTests.MemoryStore();
        var towns = new GaeBolgAdmissionTown();
        var catalog = new GaeBolgExitCatalog(combat);
        var quests = new LocalGuildPartyDungeonTests.Quests();
        ICommandExecutor Planner(ILocalAssetsStore assets, ILocalGuildDungeonStore guild)
        {
            var entry = new LocalDungeonExecutor(store, towns, catalog, new FoundationExecutor(), assets, quests,
                clientDelegatedCombat: true);
            return new LocalDungeonCombatExecutor(assets, quests, new Client110AdvancedDungeonNaturalFlowTests.Level110Progression(),
                new LocalGuildPartyDungeonTests.Experience(), entry, enabled: true, new LocalGuildPartyDungeonTests.Drops(),
                enableServerQuestDropRolls: false, nativeDropOnly: true);
        }
        var coordinator = new LocalPartyDungeonCoordinator(world, store, store, store, towns, catalog, quests,
            peerReady: _ => true, guildEventPlannerFactory: Planner, seedSource: () => 718);
        await using var partyHost = new LocalPartyDungeonHost(world, coordinator);
        var parties = new LocalPartyModule(world, partyHost);
        var channel = new LocalChannelState(LocalChannelKind.SpecialLobby, Ready: true,
            Position: new(170, 2, 600, 200, 0)) { SpecialChannelId = 88 };
        for (int i = 0; i < sessions.Length; i++)
        {
            var session = sessions[i];
            ushort id = (ushort)(8200 + i);
            var character = MakeTestCharacter(110, 1, 0, id, $"GaeBolgExit{id}");
            var account = new LocalAccountSnapshot($"cloud:{id}", session.Id, 1,
                LocalEntryPhase.Selected, [character], character);
            var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, id, character.Revision, []);
            store.Accounts[account.Account] = new(account, assets);
            await session.SubmitAsync(new SeedStateCommand(account, channel, assets));
        }

        var leaderId = LocalPartyIdentity.Capture(leader, 88)!;
        var followerId = LocalPartyIdentity.Capture(follower, 88)!;
        Check.True((await world.SetAsync(leaderId, LocalPartyPreferences.Default)).Accepted);
        Check.True((await world.InviteAsync(leaderId, followerId, 0)).Accepted);
        Check.True((await world.AnswerAsync(followerId, leaderId.Character, true)).Accepted);
        var selected = await coordinator.ExecuteAsync(leaderId, new LocalDungeonSelectCommand(finalFloor));
        Check.True(selected.Accepted, selected.Reason ?? "Shared selector must open");
        var entered = await coordinator.ExecuteAsync(leaderId,
            new LocalDungeonEnterCommand(finalFloor, true, 0));
        Check.True(entered.Accepted, entered.Reason ?? "Shared F4 must start");
        var active = coordinator.For(leaderId)!;
        var duringLoad = await coordinator.ExecuteAsync(followerId, new LocalDungeonReturnCommand());
        Check.True(!duringLoad.Accepted && duringLoad.Status == "ExitDenied");
        var prematureMovie = await coordinator.ExecuteAsync(followerId, new LocalPartyMovieReturnCommand(active.Run.RunId, finalFloor));
        Check.True(!prematureMovie.Accepted && prematureMovie.Status == "MovieReturnDenied");
        Check.Equal(active.Run.RunId, coordinator.For(followerId)!.Run.RunId);
        var now = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        var weekly = new InMemoryClient110AdvancedDungeonStore();
        var accounts = sessions.Select(s => s.Snapshot.Get<LocalAccountSnapshot>()!).ToArray();
        Task<Client110AdvancedDungeonWeeklyState>[]? firstBatch = null;
        List<WirePacket>[] output = [[], []];
        RouteContext[] peers = [];
        peers = sessions.Select((session, index) => new RouteContext(session, (raw, _) =>
        {
            output[index].Add(DecodeFrame(raw));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask)
        {
            ChannelId = 88,
            Client110Bridge = true,
            OnlinePeers = () => peers,
            FindOnlinePeer = id => peers.FirstOrDefault(peer => peer.Session.Id == id),
            TrySendBatch = (frames, guard) =>
            {
                if (!guard()) return false;
                if (combat)
                    firstBatch ??= accounts.Select(a => weekly.ReadWeeklyAsync(a.Account, default)).ToArray();
                output[index].AddRange(frames.Select(DecodeFrame));
                return true;
            }
        }).ToArray();
        if (combat)
        {
            foreach (var id in new[] { leaderId, followerId })
            {
                var loaded = await coordinator.ExecuteAsync(id, new LocalDungeonLoadedCommand());
                Check.True(loaded.Accepted, loaded.Reason ?? "Shared F4 must load");
            }
            var run = coordinator.For(leaderId)!.Run;
            Check.True(!run.DungeonCleared);
            long week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(now);
            foreach (var account in accounts)
                await weekly.MutateWeeklyAsync(account.Account, previous =>
                    Client110AdvancedDungeonWeeklyRules.RecordEntry(previous, week, account.Selected!.Id, finalFloor), default);

            var guild = new LocalGuildDungeonModule(coordinator, new LocalGuildPartyDungeonTests.Store(store),
                new LocalGuildPartyDungeonTests.Catalog(), quests);
            var key = new RouteKey(TransportKind.Game, PacketDirection.ClientToServer, 1, 39);
            var fallback = new DelegateHandler((_, _) => throw new InvalidOperationException("Shared C39 route bypassed"));
            var shared = guild.Client110SharedCombatRoutes([new(key, fallback)]);
            var handler = Client110AdvancedDungeonModule.Routes(shared, () => now, parties: world,
                partyDungeons: coordinator, advancedStore: weekly).Single(route => route.Key == key).Value;
            var death = LocalGuildPartyDungeonTests.Death(LocalDungeonNavigation.ActorBase(run), followerId.Character);
            var request = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 39, 39, false,
                death.CompleteBody.ToArray(), []);
            var result = await parties.HandleAsync(request, handler, peers[1], default);
            Check.True(coordinator.For(leaderId)!.Run.DungeonCleared, result.Outcome);
            Check.True(output.All(frames => frames.Any(frame => frame is { Class: 0, Opcode: 38 })),
                "Both members must receive the final monster death");
            // The in-memory store snapshots immutable state at ReadWeeklyAsync invocation, before enqueue.
            Check.True(firstBatch is not null, "C39 must use the shared projection queue");
            for (int i = 0; i < accounts.Length; i++)
            {
                var actor = accounts[i].Selected!;
                var saved = await firstBatch![i];
                var usage = Client110AdvancedDungeonWeeklyRules.ReadUsage(saved, week, actor.Id, finalFloor);
                Check.Equal((byte)1, usage.RewardUsed);
                var reward = saved.DirectRewards.Single();
                Check.Equal(actor.Id, reward.CharacterId);
                Check.Equal(run.RunId, reward.RunId);
                Check.Equal(finalFloor, reward.DungeonId);
            }
            return;
        }

        var cleared = active with
        {
            Run = active.Run with { Phase = LocalDungeonPhase.Ready, DungeonCleared = true },
            Loaded = sessions.Select(session => session.Id).ToImmutableHashSet()
        };
        var reservations = new List<SessionReservation>();
        try
        {
            foreach (var owner in sessions.Append(world.Owner).OrderBy(session => session.Id))
                reservations.Add(await owner.ReserveAsync());
            var effects = reservations.Select(reservation =>
            {
                var snapshot = reservation.Snapshot;
                IModuleState state = reservation.Session == world.Owner
                    ? snapshot.Get<LocalPartyDungeonWorldState>()! with
                    {
                        Cohorts = snapshot.Get<LocalPartyDungeonWorldState>()!.Cohorts.SetItem(active.Roster.Generation, cleared)
                    }
                    : snapshot.Get<LocalDungeonState>()! with
                    {
                        Phase = LocalDungeonPhase.Ready,
                        DungeonCleared = true
                    };
                return new CommandEffect("TestClearedF4", new LocalPartyDungeonPublication([state]));
            }).ToArray();
            SessionCoordination.Commit(reservations, effects, () => { });
        }
        finally
        {
            foreach (var reservation in reservations)
                await reservation.DisposeAsync();
        }

        var pass = new DelegateHandler((_, _) => ValueTask.FromResult(new RouteResult("TestPass", null)));
        var routes = Client110AdvancedDungeonModule.Routes(
            new ushort[] { 36, 39, 42, 1645 }.Select(op => new KeyValuePair<RouteKey, IFrameHandler>(
                new(TransportKind.Game, PacketDirection.ClientToServer, 1, op), pass)),
            () => now,
            parties: world, partyDungeons: coordinator).ToDictionary();
        await DispatchAsync(0, 39, []);
        Check.True(output.All(frames => frames.Any(frame => frame is { Class: 0, Opcode: 2362 })));
        foreach (var frames in output)
            frames.Clear();

        await DispatchAsync(1, opcode, body);
        Check.True(coordinator.For(leaderId) is null && coordinator.For(followerId) is null,
            $"C{opcode} must close the canonical shared F4 run");
        Check.Equal(2, world.For(leaderId)?.Members.Length ?? 0);
        for (int i = 0; i < sessions.Length; i++)
        {
            Check.True(sessions[i].Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle });
            Check.True(sessions[i].Snapshot.Get<LocalTownRecovery>() is not null);
            int town = output[i].FindIndex(frame => frame is { Class: 0, Opcode: 24 }
                && BinaryPrimitives.ReadUInt32LittleEndian(frame.Body) == 170
                && BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(4)) == 2);
            int rewardState = output[i].FindIndex(frame => frame is { Class: 0, Opcode: 2361 }
                && BinaryPrimitives.ReadInt32LittleEndian(frame.Body.AsSpan(4)) == 5);
            int reward = output[i].FindIndex(frame => frame is { Class: 0, Opcode: 2362 });
            Check.True(town >= 0 && rewardState > town && reward > rewardState,
                $"C{opcode} must project town, reward state and rewards in order for member {i}");
            Check.True(!output[i].Any(frame => frame is { Class: 1, Opcode: 42 or 1645 }));
        }

        // 另一名队员迟到的跳过影片请求不能再退一次图或重发奖励。
        foreach (var frames in output) frames.Clear();
        await DispatchAsync(0, 1645, [1]);
        Check.True(output[0].Any(frame => frame is { Class: 0, Opcode: 2361 }
            && BinaryPrimitives.ReadInt32LittleEndian(frame.Body.AsSpan(4)) == 5));
        Check.True(!output.SelectMany(frames => frames).Any(frame => frame.Opcode is 24 or 2362));
        // 不退出队伍、不切角色，二人落地各领一次翻牌投影，下一次移动即可回到待机。
        for (int i = 0; i < sessions.Length; i++)
        {
            output[i].Clear();
            await DispatchAsync(i, 36, [2]);
            Check.Equal(1, output[i].Count(frame => frame is { Class: 0, Opcode: 2362 }));
        }
        output[0].Clear();
        await DispatchAsync(0, 36, [2]);
        Check.True(output[0].Any(frame => frame is { Class: 0, Opcode: 2361 }
            && BinaryPrimitives.ReadInt32LittleEndian(frame.Body.AsSpan(4)) == 7));
        Check.True(!output[0].Any(frame => frame.Opcode == 2362));
        Check.Equal(2, world.For(leaderId)?.Members.Length ?? 0);


        ValueTask<RouteResult> DispatchAsync(int sender, ushort op, byte[] payload)
        {
            var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, op, op, false, payload, []);
            return parties.HandleAsync(packet, routes[packet.Key], peers[sender], CancellationToken.None);
        }
    }

    private sealed class GaeBolgExitCatalog(bool combat) : ILocalDungeonCatalog
    {
        public ImmutableArray<uint> Available(int gate, byte level) => gate == 355 ? [100003325] : [];

        public LocalDungeonDefinition? Get(int gate, uint id, byte level)
        {
            if (gate != 355 || id != 100003325)
                return null;
            var room = new LocalDungeonRoom(0, 0, LocalDungeonCombatRules.GaeBolgPhase1To2BossMapId,
                combat ? [new(LocalDungeonCombatRules.GaeBolgHerzMonsterCode, 110, 3)] : []);
            return new(id, 110, 0, 0, 0, room) { Rooms = [room], MaximumPartyMembers = 4, ResourceHash = SampleHash };
        }
    }
}
