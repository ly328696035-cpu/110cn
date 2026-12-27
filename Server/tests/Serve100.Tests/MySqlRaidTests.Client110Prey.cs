using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    private static Task PreyAndFiendwar(string pvf)
    {
        using var provider=new PvfResourceProvider(pvf,Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH"),
            budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);
        quests.Prepare([8919,8921,8923,8924,7004,7005]);
        using var archive=File.OpenRead(pvf);
        var stages=new LocalRaidStageCatalog(provider,new LocalRaidResourceCatalog(provider),
            new(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive)),archive.Length));
        stages.Prepare();
        Check.True(stages.TryGetOrdinary(2,out var program));
        const ushort uid=10;
        var scope=new StageExecutionScope(Guid.NewGuid(),1,Guid.NewGuid(),2,0,1,new('B',64));
        var stage=new StageExecutionState(scope,2,10,true,ImmutableDictionary<int,int>.Empty,
            ImmutableDictionary<StageDungeonId,StageDungeonState>.Empty,ImmutableDictionary<StageTimerKey,StagePendingTimer>.Empty,[],0);
        var domain=FiendwarDomainPlanner.Create(scope,program,[uid],123);
        var frame=new StageDomainPlanningContext(scope,stage.Version,stage.ClockTick,stage.Symbols,stage.Dungeons,null);
        var empty=LocalRaidSharedParticipation.Empty;
        var now=DateTimeOffset.UtcNow;
        var clear=new LocalRaidSharedPhaseCompletion(stage,empty,1,new('A',64),now.AddSeconds(1)){QuestRoles=new(uid,[uid])};
        LocalRaidQuestFlags Fiend(FiendwarDomainSnapshot? snapshot)
            =>LocalRaidPhaseQuestRules.Conditions(clear with
                {FiendwarConditions=LocalFiendwarQuestRules.AtVictory(stage,snapshot)},uid);
        var both=LocalRaidQuestFlags.NoBaseWarning|LocalRaidQuestFlags.NoRadarOrTurret;
        Check.Equal(LocalRaidQuestFlags.None,Fiend(null));
        Check.Equal(both,Fiend(domain));
        foreach(int index in new[]{7,2})
        {
            var action=new StageFiendwarWarningEnemy(index,new("warning",1,2,new('C',64)));
            var delta=FiendwarDomainPlanner.Plan(program,frame,domain,action,Guid.NewGuid(),"test",0,null);
            var warned=delta.OfType<LocalRaidFiendwarActionRequest>().Single().After;
            Check.Equal(index==2?LocalRaidQuestFlags.NoRadarOrTurret:both,Fiend(warned with {WarningAreas=[]}));
        }
        foreach(int area in new[]{15,17})
            Check.Equal(LocalRaidQuestFlags.NoBaseWarning,Fiend(domain with {CapturedFacilities=[area]}));

        Check.True(stages.TryGetOrdinary(3,out var ordinary));
        PreyInterceptorTitle(ordinary,clear,quests.Get(8921)!,uid,now);
        var prey=clear with {Stage=stage with {Scope=scope with {RaidType=3,StageIndex=1,PhaseGeneration=2}}};
        var eligible=LocalRaidPhaseQuestRules.Conditions(prey,uid);
        Check.Equal(LocalRaidQuestFlags.NoGrandGarden|LocalRaidQuestFlags.Deathless,eligible);
        var died=prey with {Participation=empty with {DeathCounts=empty.DeathCounts.Add(uid,1)}};
        Check.Equal(LocalRaidQuestFlags.NoGrandGarden,LocalRaidPhaseQuestRules.Conditions(died,uid));
        foreach(uint dungeon in new uint[]{5002,291100396})
        {
            var run=Guid.NewGuid();
            var fence=new LocalRaidSharedRunFence(scope.RaidId,1,2,Guid.NewGuid(),run,1,scope.SourceIdentity,new('D',64));
            var proof=new LocalRaidSharedClearEvidence(fence,1,dungeon,new('E',64),402,403,[402],[11],11,null,[],1,2);
            var broken=prey with {Participation=empty with {ClearEvidence=empty.ClearEvidence.Add(new(2,run),proof)}};
            Check.Equal(LocalRaidQuestFlags.Deathless,LocalRaidPhaseQuestRules.Conditions(broken,uid));
        }
        foreach(var (id,count) in new (ushort,uint)[]{(8919,30),(8923,10),(8924,1)})
        {
            var q=quests.Get(id)!;
            var active=LocalQuestsRules.InitialActive(q,now);
            Check.True(LocalRaidPhaseQuestRules.Tracks(q)&&q.UnsupportedReason is null&&active.Remaining.Single()==count);
            var fact=new LocalRaidQuestPhase(scope.RaidId,3,1,now.AddSeconds(5)){QuestFlags=eligible};
            var early=LocalRaidPhaseQuestRules.Recount(q,active,[fact with {StageIndex=0},fact with {CompletedAt=now}]);
            Check.True(ReferenceEquals(active,early));
            var committed=LocalRaidPhaseQuestRules.Recount(q,active,[fact,fact,fact with {RaidType=6}]);
            Check.Equal(count-1,committed.Remaining.Single());
            var all=Enumerable.Range(0,(int)count).Select(n=>fact with {RaidId=Guid.NewGuid(),Mode=LocalRaidMode.Guide}).ToImmutableArray();
            Check.Equal(0u,LocalRaidPhaseQuestRules.Recount(q,active,all).Remaining.Single());
        }
        return Task.CompletedTask;
    }
}
