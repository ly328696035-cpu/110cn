using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Party = Serve100.Tests.LocalPartyDungeonCoordinatorTests;

namespace Serve100.Tests;

internal static class BlackSquadEntryTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return ("110CN Black Purgatory admission retains legacy thirty fatigue and rejects unbound fees", Legacy);
        yield return ("110CN Black Purgatory admission prechecks level quota quest designation and fatigue before C1851", Preflight);
        yield return ("110CN Black Purgatory admission revocation during countdown releases the whole selection for retry", Cancel);
        yield return ("110CN Black Purgatory admission capsule evidence survives rollback, replay and shared quota checks", Capsule);
    }

    public static IEnumerable<(string,Func<Task>)> FullCases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is not {Length:>0} pvf
            ||Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is not {Length:>0} profile)yield break;
        yield return ("110CN Black Purgatory admission weekly and daily reward resources stay available alongside Exile",()=>
        {
            using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
            var rewards=BlackExileRewardTests.PrepareActualRewards(provider);
            foreach(uint id in new uint[]{100000521,100000526,100000527,100002663,100000522,100000523,100000524,100000525})
                Check.True(rewards.Get(id) is {Rows.IsEmpty:false});
            return Task.CompletedTask;
        });
        yield return ("110CN Black Purgatory admission actual PVF all four modes at eight fatigue with journal reload",()=>
        {
            using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
            var catalog=new LocalBlackPurgatoryCatalog(provider);Check.Equal(4,catalog.Prepare());
            foreach(var mode in catalog.Modes)
            {
                Check.Equal((ushort)8,mode.Rules.NeedFatigue);
                Check.True(mode.Mazes.All(m=>m.Dungeon.EntryFatigueCost==8&&m.Dungeon.RoomFatigueCost==0));
                VerifyPlan(mode,8);
            }
            return Task.CompletedTask;
        });
    }

    private static readonly DateTimeOffset Now=new(2026,11,13,12,0,0,TimeSpan.FromHours(8));

    private static Task Legacy()
    {
        var legacy=new BlackPurgatoryEntryTests.MemoryCatalog(5).Mode;
        VerifyPlan(legacy,30);
        VerifyPlan(ClientMode() with {Rules=ClientMode().Rules with {UnlimitedChallenges=true}},8);
        return Task.CompletedTask;
    }

    private static LocalBlackPurgatoryModeDefinition ClientMode()
    {
        var source=new BlackPurgatoryEntryTests.MemoryCatalog(5).Mode;
        return source with {Rules=source.Rules with {NeedFatigue=8},Mazes=source.Mazes.Select(m=>m with
            {Dungeon=m.Dungeon with {EntryFatigueCost=8}}).ToImmutableArray()};
    }

    private static void VerifyPlan(LocalBlackPurgatoryModeDefinition mode,ushort cost)
    {
        var (account,assets)=LocalEvildomWarAdmissionTests.Source();
        var template=account.Selected!;
        var actor=template with {Gameplay=template.Gameplay with
        {
            Progression=template.Gameplay.Progression with {Fatigue=cost,FatigueDay=LocalProgressionRules.DayKey(Now)},
            Quests=template.Gameplay.Quests with {Cleared=template.Gameplay.Quests.Cleared.Add(12392,1)}
        }};
        account=account with {Selected=actor,Characters=[actor]};
        Guid challenge=Guid.NewGuid();
        var dungeon=LocalBlackPurgatoryLayoutRules.Create(mode,challenge).Dungeon;
        var run=new LocalDungeonState(account.OwnerGuid,account.Epoch,actor.Id,LocalDungeonPhase.Loading,-73,[dungeon.Id],dungeon,12)
        {
            RunId=challenge,SharedPartyGeneration=Guid.NewGuid(),Room=dungeon.Start,ActorFirst=402,
            RequestedDungeon=dungeon.Id,PartyMemberCount=mode.Mode==0?(byte)4:(byte)1
        };
        var identity=new LocalBlackPurgatoryRunIdentity(challenge,challenge,run.SharedPartyGeneration,mode.Mode,
            dungeon.Id,dungeon.MazeIndex,dungeon.ResourceHash,mode.SourceHash,12,402,dungeon.Start.X,dungeon.Start.Y,
            dungeon.Start.MapId,mode.Mode==0?[actor.Id,101,102,103]:[actor.Id]);
        run=run with {BlackPurgatoryEntry=identity};
        var plan=LocalBlackPurgatoryEntryRules.Plan(account,assets,run,mode,1,Now);
        LocalBlackPurgatoryEntryRules.ValidatePlan(account,assets,plan);
        Check.Equal(cost,plan.Receipt.FatigueCost);Check.Equal((ushort)0,plan.Character.Gameplay.Progression.Fatigue);
        Check.Equal(cost,actor.Gameplay.Progression.Fatigue);
        foreach(ushort wrong in new ushort[]{0,7,9,cost==8?(ushort)30:(ushort)8})
        {
            var invalid=mode with {Rules=mode.Rules with {NeedFatigue=wrong}};
            Check.Throws<InvalidDataException>(()=>LocalBlackPurgatoryEntryRules.Plan(account,assets,run,invalid,1,Now));
        }
        LocalAssetsSnapshot Reload(LocalBlackPurgatoryEntryReceipt receipt)
        {
            long next=assets.Revision+1;
            var input=JsonSerializer.Serialize(receipt);
            return plan.Assets with {Revision=next,Receipts=plan.Assets.Receipts.ToImmutableDictionary(row=>row.Key,
                row=>row.Value with {Revision=next,Input=input})};
        }
        var saved=Reload(plan.Receipt);
        var counts=LocalBlackPurgatoryEntryRules.Read(saved,Now);
        Check.Equal(mode.Rules.UnlimitedChallenges?(byte)0:(byte)1,counts.DailyUsed);
        Check.Equal(counts.DailyUsed,counts.WeeklyUsed);
        Check.Equal(cost,LocalBlackPurgatoryEntryRules.Require(account,saved,run).FatigueCost);
        foreach(ushort bad in new ushort[]{0,7,9,cost==8?(ushort)30:(ushort)8})
        {
            var tampered=Reload(plan.Receipt with {FatigueCost=bad,FatigueBefore=bad,FatigueAfter=0});
            Check.Throws<InvalidDataException>(()=>LocalBlackPurgatoryEntryRules.Read(tampered,Now));
        }
    }

    private sealed class Catalog(LocalBlackPurgatoryModeDefinition value) : ILocalBlackPurgatoryCatalog
    {
        public ImmutableArray<LocalBlackPurgatoryModeDefinition> Modes=>[value];
        public LocalBlackPurgatoryModeDefinition? Get(ushort mode)=>mode==value.Mode?value:null;
    }

    private sealed class Store(Party.MemoryStore source) : ILocalBlackPurgatoryStore
    {
        public int Commits;
        public bool Rollback;
        public ValueTask<IPreparedLocalPartyDungeonWrite> PrepareBlackPurgatoryAsync(
            ImmutableArray<LocalBlackPurgatoryMemberCommit> members,CancellationToken token)
        {
            var m=members.Single();
            LocalBlackPurgatoryStorageRules.Validate(m);
            var next=LocalReceiptChanges.MapNewReceipts(m.Before,m.Assets,r=>r with {Revision=m.Before.Revision+1})
                with {Revision=m.Before.Revision+1};
            var account=LocalAssetsRules.ProposedGameplayAccount(m.Expected,m.Before,m.Character,next);
            return ValueTask.FromResult<IPreparedLocalPartyDungeonWrite>(new Write(this,source,new(account,next)));
        }
        private sealed class Write(Store owner,Party.MemoryStore source,LocalPartyDungeonMemberResult row)
            : IPreparedLocalPartyDungeonWrite
        {
            public ImmutableArray<LocalPartyDungeonMemberResult> ProposedMembers=>[row];
            public void Commit()
            {
                if(owner.Rollback)throw new LocalEntryPersistenceException("KnownRollback",new IOException("test"));
                source.Accounts[row.Account.Account]=row;
                owner.Commits++;
            }
            public void Dispose() {}
        }
    }
    private static Client110AccelerationRoster Designation(Party.Player player)
        =>new(player.Account.Account,player.Session.Id,player.Account.Epoch,[player.Account.Selected!.Id]);

    private static async Task<(LocalBlackPurgatoryCoordinator Owner,Store Store)> Setup(Party.Fixture f,bool capsule=false)
    {
        var player=f.Players.Single();
        var actor=player.Account.Selected!;
        actor=actor with {Gameplay=actor.Gameplay with {Progression=actor.Gameplay.Progression with
            {Fatigue=8,FatigueDay=LocalProgressionRules.DayKey(Now)}}};
        var account=player.Account with {Phase=LocalEntryPhase.Selected,Selected=actor,Characters=[actor]};
        var assets=f.Store.Accounts[account.Account].Assets;
        if(capsule)
        {
            var source=Guid.NewGuid();
            var receipt=new LocalRewardReceipt($"level100-capsule:{source:N}:{assets.Revision}",
                JsonSerializer.Serialize(new {Request=new LocalLevel100CapsuleCommand(65,0,0,193,1,0,18),Source=source,
                    Template=490016725u,Hash=new string('A',64),Target=100}),
                JsonSerializer.Serialize(new {Version=1,Level=100,Experience=100UL,Sp=12,Tp=10,Grow=1}),assets.Revision);
            assets=assets with {Receipts=assets.Receipts.Add(receipt.Key,receipt)};
        }
        f.Store.Accounts[account.Account]=new(account,assets);
        await player.Publish(account,assets,new LocalChannelState(LocalChannelKind.SpecialLobby,true,new(85,2,350,220,5))
            {SpecialChannelId=73,SelectionGeneration=1,RelaxedClient110Admission=true});
        var set=await f.World.SetAsync(f.Leader,LocalPartyPreferences.Default with
            {SemiRaidType=8,SemiRaidMode=5,Difficulty=5,Capacity=1});
        Check.True(set.Accepted,set.Reason??"squad rejected");
        var store=new Store(f.Store);
        return (new LocalBlackPurgatoryCoordinator(f.World,f.Store,f.Store,store,new Catalog(ClientMode()),
            timeProvider:f.Clock,clock:()=>Now),store);
    }
    private static async Task Preflight()
    {
        await using var f=await Party.Fixture.Create(1,73);
        var (owner,store)=await Setup(f);
        var p=f.Players.Single();
        // A strict channel or dropped level can invalidate recapture. Exercise the already queued request.
        var queued=f.Leader;
        async Task Rejected()
        {
            var result=await owner.ExecuteAsync(queued,new LocalBlackPurgatoryStartCommand());
            Check.True(!result.Accepted&&owner.For(queued) is null);
            Check.Equal(0,store.Commits);
        }
        await Rejected();
        await p.Publish(Designation(p) with {Epoch=p.Account.Epoch+1});
        await Rejected();
        var channel=p.Session.Snapshot.Get<LocalChannelState>()!;
        await p.Publish(Designation(p),channel with {RelaxedClient110Admission=false});
        await Rejected();
        await p.Publish(channel);
        await p.Change(c=>c with {Level=99},f.Store);
        await Rejected();
        await p.Change(c=>c with {Level=100,Gameplay=c.Gameplay with
            {Progression=c.Gameplay.Progression with {Fatigue=7}}},f.Store);
        await Rejected();
    }
    private static async Task Cancel()
    {
        await using var f=await Party.Fixture.Create(1,73);
        var (owner,store)=await Setup(f);
        var p=f.Players.Single();await p.Publish(Designation(p));
        var armed=await owner.ExecuteAsync(f.Leader,new LocalBlackPurgatoryStartCommand());
        Check.Equal("StartArmed",armed.Status);
        await p.Publish(Designation(p) with {CharacterIds=[]});
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        var command=new LocalBlackPurgatoryClockCommand(armed.State!.ChallengeId);
        var cancelled=await owner.ExecuteAsync(f.Leader,command);
        Check.True(!cancelled.Accepted&&cancelled.Status=="EntryCancelled");
        Check.Equal(LocalDungeonPhase.Idle,p.Session.Snapshot.Get<LocalDungeonState>()!.Phase);
        Check.Equal((ushort)8,p.Account.Selected!.Gameplay.Progression.Fatigue);Check.Equal(0,store.Commits);
        await p.Publish(Designation(p));
        var retry=await owner.ExecuteAsync(f.Leader,new LocalBlackPurgatoryStartCommand());
        Check.Equal("StartArmed",retry.Status);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        Check.Equal("ClockIgnored",(await owner.ExecuteAsync(f.Leader,command)).Status);
        var ok=await owner.ExecuteAsync(f.Leader,new LocalBlackPurgatoryClockCommand(retry.State!.ChallengeId));
        Check.Equal("EntryStarted",ok.Status);Check.Equal(1,store.Commits);
        Check.True(p.Account.Selected!.Gameplay.Quests.Cleared.IsEmpty);
    }
    private static async Task Capsule()
    {
        await using var f=await Party.Fixture.Create(1,73);
        var (owner,store)=await Setup(f,capsule:true);
        var armed=await owner.ExecuteAsync(f.Leader,new LocalBlackPurgatoryStartCommand());
        Check.Equal("StartArmed",armed.Status);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        var command=new LocalBlackPurgatoryClockCommand(armed.State!.ChallengeId);
        store.Rollback=true;
        var failed=await owner.ExecuteAsync(f.Leader,command);
        Check.True(!failed.Accepted);Check.Equal(0,store.Commits);
        Check.Equal((ushort)8,f.Players.Single().Account.Selected!.Gameplay.Progression.Fatigue);
        Check.Equal(LocalBlackPurgatoryPhase.Starting,owner.For(f.Leader)!.Phase);
        store.Rollback=false;
        var entered=await owner.ExecuteAsync(f.Leader,command);
        Check.True(entered.Accepted,entered.Reason??"entry rejected");
        Check.Equal("EntryStarted",entered.Status);Check.Equal(1,store.Commits);
        var replay=await owner.ExecuteAsync(f.Leader,new LocalDungeonEnterCommand(100000527,true,0){Difficulty=2});
        Check.Equal("EntryReplay",replay.Status);Check.Equal(1,store.Commits);
        var account=f.Players.Single().Account;
        var assets=f.Store.Accounts[account.Account].Assets;
        Check.Equal((ushort)0,account.Selected!.Gameplay.Progression.Fatigue);
        Check.True(account.Selected.Gameplay.Quests.Cleared.IsEmpty);
        Check.Equal(1,assets.Receipts.Count(p=>p.Key.StartsWith("level100-capsule:",StringComparison.Ordinal)));
        Check.Equal((byte)1,LocalBlackPurgatoryEntryRules.Read(assets,Now).DailyUsed);
    }
}
