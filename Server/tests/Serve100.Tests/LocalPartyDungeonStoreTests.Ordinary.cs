using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Tests;

internal static partial class LocalPartyDungeonStoreTests
{
    private static async Task OrdinaryPartyDeath(bool checkpoint, uint dungeonId = 42, bool countsForBladeDaily = false, bool rejoin = false)
    {
        await using var first=new GameSession(16,new LocalPartyDungeonCoordinatorTests.Publisher());
        await using var second=new GameSession(16,new LocalPartyDungeonCoordinatorTests.Publisher());
        await using var fixture=await Fixture.Create([first.Id,second.Id]);
        await using var world=new LocalPartyWorld();
        var players=new List<LocalPartyDungeonCoordinatorTests.Player>();
        var weekly = Client110ChnWeeklyMissionTests.SampleCatalog() with
        {
            LimitLevel = 1,
            DungeonTypesById = ImmutableDictionary<uint, ImmutableHashSet<string>>.Empty.Add(dungeonId, ["dark temple dungeon"]),
            ProperDungeonIds = [dungeonId]
        };
        var attendance = Client110AttendanceEventCatalogData.Empty with { Weekly2208 = new(7, 4, 1, 3, [], [], null) };
        var growth = Client110GrowthSupportCatalogData.Empty with
        {
            SongOfBlade851 = new(2, 1, 110, 110, [],
            [
                new(17, 4, "clear proper dungeon", [], 4, new(110, 1), new(110, 1), "clear"),
                new(22, 3, "kill monster proper dungeon", [], 400, new(110, 1), new(110, 1), "kill")
            ])
        };
        if (!checkpoint)
        {
            fixture.Store.BindClient110PartyEvents(attendance, growth, weekly);
            fixture.Store.InitializeClient110MainMission(new([], [], [100002950], [], 1, [], "proper"));
        }
        foreach(var session in new[]{first,second})
        {
            var account=fixture.Members.Single(m=>m.Account.OwnerGuid==session.Id).Account;
            var character=account.Selected! with {Town=1,Area=0,Revision=account.Selected!.Revision+1};
            using(var position=await fixture.Store.PrepareSaveAsync(account,account with {Selected=character},false,fixture.Token))
            {position.Commit();account=position.Proposed;}
            var assets=await fixture.Store.ReadAssetsAsync(account,fixture.Token);
            character=account.Selected! with {Gameplay=account.Selected!.Gameplay with {Progression=account.Selected.Gameplay.Progression with
                {Fatigue=156,FatigueDay=LocalProgressionRules.DayKey(DateTimeOffset.UtcNow)}}};
            if(checkpoint)
            {
                var oldRoom=new LocalDungeonRoom(0,0,100,[]);
                var oldRun=new LocalDungeonState(account.OwnerGuid,account.Epoch,character.Id,LocalDungeonPhase.Ready,11,[42],
                    new(42,1,0,0,0,oldRoom){ResourceHash=new('F',64)}){RunId=Guid.NewGuid(),Room=oldRoom};
                character=LocalDungeonCheckpoint.Capture(character,oldRun);
                Check.True(character.Gameplay.DungeonCheckpoint is not null);
            }
            using var seed=await fixture.Store.PrepareGameplayChangeAsync(account,assets,character,assets,fixture.Token);
            seed.Commit();
            var player=new LocalPartyDungeonCoordinatorTests.Player(session);
            account = seed.ProposedAccount;
            assets = seed.ProposedAssets;
            if (!checkpoint)
            {
                var now = DateTimeOffset.UtcNow;
                var selection = Client110ChnWeeklyMissionRules.Plan(new(1, Client110ChnWeeklyMissionOperation.SelectMissions,
                    Category: 5, MissionIds: [26, 36, 30, 35]), account, assets, Client110ChnWeeklyMissionState.Empty, weekly, null, now).Plan!;
                using var picked = await fixture.Store.PrepareClient110ChnWeeklyMissionAsync(account, assets, selection, fixture.Token);
                picked.Commit();
                account = picked.ProposedAccount;
                assets = picked.ProposedAssets;
                var plan = Client110GrowthSupportRules.Plan(account, assets, null,
                    new(2, Client110GrowthSupportOperation.SongOfBlade851Designate), growth, null, now);
                using var designated = await fixture.Store.PrepareClient110GrowthSupportAsync(account, assets, plan, fixture.Token);
                designated.Commit();
                account = designated.ProposedAccount;
                assets = designated.ProposedAssets;
            }
            await player.Publish(account,assets,new LocalChannelState(LocalChannelKind.Town){SelectionGeneration=1});
            players.Add(player);
        }
        var leader=players[0].Identity;
        Check.True((await world.InviteAsync(leader,players[1].Identity,1)).Accepted);
        Check.True((await world.AnswerAsync(players[1].Identity,leader.Character,true)).Accepted);
        var towns=new LocalPartyDungeonCoordinatorTests.Towns();
        var catalog=new LocalPartyDungeonCoordinatorTests.DungeonCatalog();
        var rooms=catalog.Definition.Rooms.Select(r=>r with {Monsters=r.Monsters.Select(m=>m with {BlocksRoom=true}).ToImmutableArray()}).ToImmutableArray();
        catalog.Definition=catalog.Definition with {Id=dungeonId,ResourceHash=new('A',64),Start=rooms[0],Rooms=rooms};
        var quests=new LocalGuildPartyDungeonTests.Quests();
        ICommandExecutor Planner(ILocalAssetsStore assets,ILocalGuildDungeonStore guild)
        {
            var entry=new LocalDungeonExecutor(fixture.Store,towns,catalog,new FoundationExecutor(),assets,quests,true);
            return new LocalDungeonCombatExecutor(assets,quests,new LocalGuildPartyDungeonTests.Progression(),
                new LocalGuildPartyDungeonTests.Experience(),entry,true,new LocalGuildPartyDungeonTests.Drops(),
                enableServerQuestDropRolls:false,nativeDropOnly:true);
        }
        var coordinator=new LocalPartyDungeonCoordinator(world,fixture.Store,fixture.Store,fixture.Store,towns,catalog,quests,
            peerReady:_=>true,guildEventPlannerFactory:Planner,recordClient110RecentPartners:true);
        async Task Call(LocalPartyIdentity who,SessionCommand command)
        {var result=await coordinator.ExecuteAsync(who,command,fixture.Token);Check.True(result.Accepted,result.Reason??result.Status);}
        await Call(leader,new LocalDungeonSelectCommand(0));
        if(checkpoint)
        {
            string retained=await fixture.Facts();
            await fixture.Sql($"CREATE TRIGGER fail_checkpoint_entry BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.id={players[1].Identity.Character} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='checkpoint entry rollback'; END IF; END");
            try
            {
                var rejected=await coordinator.ExecuteAsync(leader,new LocalDungeonEnterCommand(42,true,0),fixture.Token);
                Check.True(!rejected.Accepted);Check.Equal(retained,await fixture.Facts());
                Check.True(players.All(p=>p.Account.Selected!.Gameplay.DungeonCheckpoint is not null));
            }
            finally{await fixture.Sql("DROP TRIGGER fail_checkpoint_entry");}
        }
        await Call(leader,new LocalDungeonEnterCommand(dungeonId,true,0));
        if(checkpoint)foreach(var player in players)
        {
            Check.True(player.Account.Selected!.Gameplay.DungeonCheckpoint is null);
            var cold=await fixture.Cold().ReadLocalEntryAsync(player.Account.OwnerGuid,player.Account.Epoch,fixture.Token);
            Check.True(cold.Selected!.Gameplay.DungeonCheckpoint is null);
            Check.Equal((ushort)155,cold.Selected.Gameplay.Progression.Fatigue);
        }
        foreach(var player in players)await Call(player.Identity,new LocalDungeonLoadedCommand());
        var run=coordinator.For(leader)!.Run;
        await using var loginSession=rejoin?new GameSession(16,new LocalPartyDungeonCoordinatorTests.Publisher()):null;
        if(rejoin)
        {
            var guest=players[1];
            var party=world.For(leader)!;
            var old=guest.Session.Snapshot.Get<LocalDungeonState>()!;
            var resume=LocalPartyRejoinState.Capture(guest.Account,old)!;
            var prior=guest.Account;
            second.Cancel();
            await second.Completion.WaitAsync(fixture.Token);
            Check.True((await coordinator.CloseAsync(second.Id,fixture.Token)).Accepted);
            await fixture.Store.ReleaseOwnerAsync(second.Id,fixture.Token);
            await Call(leader,LocalGuildPartyDungeonTests.Death(run.ActorFirst,leader.Character));
            LocalAccountSnapshot login;
            using(var owner=await fixture.Store.PrepareLoginAsync(loginSession!.Id,prior.Account,fixture.Token))
            {owner.Commit();login=owner.Proposed;}
            using(var select=await fixture.Store.PrepareSaveAsync(login,login with
                {Phase=LocalEntryPhase.TownReady,Selected=login.Characters.Single()},false,fixture.Token))
            {select.Commit();login=select.Proposed;}
            var bag=await fixture.Store.ReadAssetsAsync(login,fixture.Token);
            Check.Equal(prior.Selected!.Id,login.Selected!.Id);
            Check.True(login.Epoch>prior.Epoch);
            var returned=players[1]=new LocalPartyDungeonCoordinatorTests.Player(loginSession);
            await returned.Publish(login,bag,LocalDungeonState.Empty,new LocalChannelState(LocalChannelKind.Town){SelectionGeneration=2});
            var facts=await fixture.Facts();
            var rejoined=await coordinator.RejoinOrdinaryAsync(returned.Identity,party.Id,party.Generation,1,resume,fixture.Token);
            Check.True(rejoined.Accepted,rejoined.Reason??"Missing rejoin");
            Check.Equal(facts,await fixture.Facts());
            var restored=loginSession.Snapshot.Get<LocalDungeonState>()!;
            Check.Equal(old.FactOwner,restored.FactOwner);
            Check.Equal(old.FactEpoch,restored.FactEpoch);
            Check.True(restored.GroundDrops.IsEmpty&&restored.DeadActors.Contains(run.ActorFirst));
            Check.True(first.Snapshot.Get<LocalDungeonState>()!.GroundDrops.Count>0);
            Check.False(bag.Receipts.ContainsKey(LocalDungeonCombatRules.DeathKey(restored,run.Room!,run.ActorFirst)));
            Check.Equal(0u,LocalDungeonSettlementRules.RewardWeight(login,bag,restored));
        }
        else
        {
            var death=LocalGuildPartyDungeonTests.Death(run.ActorFirst,players[1].Identity.Character);
            string before=await fixture.Facts();
            await fixture.Sql($"CREATE TRIGGER fail_ordinary_member BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.id={players[1].Identity.Character} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='ordinary rollback'; END IF; END");
            try
            {
                var failure=await coordinator.ExecuteAsync(players[1].Identity,death,fixture.Token);
                Check.True(!failure.Accepted);
                Check.Equal(before,await fixture.Facts());
                Check.True(players.All(p=>p.Session.Snapshot.Get<LocalDungeonState>()!.DeadActors.IsEmpty));
            }
            finally{await fixture.Sql("DROP TRIGGER fail_ordinary_member");}
            await Call(players[1].Identity,death);
            string committed=await fixture.Facts();
            await Call(leader,death);
            Check.Equal(committed,await fixture.Facts());
            foreach(var player in players)
            {
                var cold=fixture.Cold();
                var account=await cold.ReadLocalEntryAsync(player.Account.OwnerGuid,player.Account.Epoch,fixture.Token);
                var assets=await cold.ReadAssetsAsync(account,fixture.Token);
                var current=player.Session.Snapshot.Get<LocalDungeonState>()!;
                var receipt=LocalDungeonCombatRules.ReadCommittedDeath(account,assets,current,current.Room!,run.ActorFirst);
                Check.Equal(1,receipt.Drops.Length);
                Check.True(current.DeadActors.Contains(run.ActorFirst));
            }
        }
        if (checkpoint) return;
        async Task CheckProgress(int expected)
        {
            foreach (var p in players)
            {
                var cold = fixture.Cold();
                var saved = await cold.ReadLocalEntryAsync(p.Account.OwnerGuid, p.Account.Epoch, fixture.Token);
                var history = saved.Selected!.Gameplay.Client110RecentPartners ?? [];
                Check.Equal(expected, history.Length);
                var partners = await cold.ReadRecentPartnersAsync(saved, fixture.Token);
                Check.Equal(expected, partners.Count);
                if (expected == 1)
                {
                    var other = players.Single(other => other != p);
                    var identity = LocalClient110FriendIdentity.From(1, other.Account, other.Account.Selected!);
                    Check.Equal(identity, history.Single().Identity);
                    Check.Equal(dungeonId, history.Single().Dungeon);
                    Check.Equal(identity, partners.Single().Identity);
                    Check.Equal(other.Account.Selected!.Name, partners.Single().Name);
                    Check.Equal(history.Single(), p.Account.Selected!.Gameplay.Client110RecentPartners!.Value.Single());
                }
                var checkIn = await cold.ReadClient110AttendanceEventsAsync(p.Account, fixture.Token);
                Check.Equal(expected, checkIn?.Weekly2208.DungeonClearCount ?? 0);
                var state = (await cold.ReadClient110ChnWeeklyMissionAsync(p.Account, fixture.Token))!.FindCharacter(p.Identity.Character)!;
                Check.Equal((ushort)expected, state.Slots[0].Progress);
                Check.Equal((ushort)expected, state.Slots[3].Progress);
                var blade = (await cold.ReadClient110GrowthSupportAsync(p.Account, fixture.Token))!.SongOfBlade851.GetProgress(p.Identity.Character);
                Check.Equal(countsForBladeDaily ? expected : 0, blade.GetProgress(17));
                Check.Equal(dungeonId == 100002950 ? expected + (rejoin&&p==players[1]?0:1) : 0, blade.GetProgress(22));
            }
        }
        await Call(leader, new LocalDungeonMoveCommand(1, 0));
        foreach (var p in players) await Call(p.Identity, new LocalDungeonLoadedCommand());
        var boss = LocalGuildPartyDungeonTests.Death(LocalDungeonNavigation.ActorBase(coordinator.For(leader)!.Run), players[1].Identity.Character);
        await CheckProgress(0);
        await fixture.Sql($"CREATE TRIGGER fail_party_clear BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.id={players[1].Identity.Character} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='last participant failure'; END IF; END");
        try
        {
            var failed = await coordinator.ExecuteAsync(players[1].Identity, boss, fixture.Token);
            Check.True(!failed.Accepted);
            Check.True(!coordinator.For(leader)!.Run.DungeonCleared);
            await CheckProgress(0);
        }
        finally { await fixture.Sql("DROP TRIGGER fail_party_clear"); }
        var clear = await coordinator.ExecuteAsync(players[1].Identity, boss, fixture.Token);
        Check.True(clear.Accepted, clear.Reason ?? clear.Status);
        Check.True(clear.Members.Length == 2 && clear.Members.All(m => m.ClearProgress is
            { Attendance.Weekly2208.DungeonClearCount: 1, Weekly: not null, Growth: not null }));
        foreach (var m in clear.Members)
            Check.Equal(dungeonId == 100002950 ? (rejoin&&m.Identity==players[1].Identity?1:2) : 0, m.ClearProgress!.Growth!.SongOfBlade851.GetProgress(m.Identity.Character).GetProgress(22));
        await CheckProgress(1);
        await Call(leader, boss);
        await CheckProgress(1);
    }
}
