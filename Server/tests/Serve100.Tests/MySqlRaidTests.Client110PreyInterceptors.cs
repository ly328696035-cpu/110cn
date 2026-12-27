using System.Collections.Immutable;
using Serve100.Game;
using Area=Serve100.Tests.RaidPreyRuntimeTests;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    // Replay real 110CN tower actions and owner presence transitions. Dungeon combat
    // is simulated, with its clear evidence bound to the admitted run and members.
    private static LocalRaidSharedParticipation[] PreyBattles(StageProgram program,StageExecutionScope scope,ushort uid)
    {
        var d=PreyAreaSpawnDefinition.Freeze(program,PreyDungeonTypeBindings.Freeze(program));
        var init=LocalRaidInitialization.Prepare(program,scope,[uid],Guid.NewGuid(),100,DateTimeOffset.FromUnixTimeSeconds(1000),10,123);
        var f=new Area.Fixture(program,d,PreyAreaSpawnPolicy.LocalV1(10,0),init.Mechanics.PreyAreas!,
            new(scope,10,100,init.Image.Symbols.ToImmutableDictionary(v=>v.Symbol.Key,v=>v.Value),init.Before.Dungeons,null),new(scope,0,[]));
        var towers=f.Areas.Areas.Where(p=>p.Value.TypeRaw==1).ToArray();
        Check.True(d.DispatchesDefence&&towers.Length==2&&f.Areas.Areas.Values.All(s=>s.Dispatch is null));
        var player=new LocalPlayerIdentity(null!,"prey",Guid.NewGuid(),1,uid,1,1,3,1);
        var counts=LocalRaidSharedParticipation.Empty;
        void Encounter(int area,bool victory)
        {
            int id=f.Areas.Areas[area].Dungeon;
            var r=new PreyAreaRunBinding(area,new(id),Guid.NewGuid(),Guid.NewGuid(),[uid]);
            f=Area.Observe(f,new(scope,f.Presence.Version+1,[r]));
            var run=new LocalRaidSharedRun(r.PartyId,1,1,player,r.RunId,new(3,0,(uint)id,new('D',64),null!,null),
                1,402,403,LocalDungeonPhase.Loading,null!,1,true,false,[new(player,0,LocalRaidSharedMemberLife.Loading)],[],[]);
            counts=LocalPreyQuestRules.ObserveEntry(counts,new(scope,[uid]){PreyAreas=f.Areas,PreyPresence=f.Presence},run);
            var after=new PreyAreaPresence(scope,f.Presence.Version+1,[]);
            var proof=Area.Proof(f,r,victory?PreyAreaRunEndKind.Cleared:PreyAreaRunEndKind.GaveUp);
            var end=Area.Run(f,new PreyAreaRunEnded(proof),after,tick:f.Context.ClockTick,unix:f.Areas.LastUnixSeconds);
            f=Area.Apply(f,end,after,tick:f.Context.ClockTick);
            if(!victory)return;
            var key=new LocalRaidSharedClearKey(scope.PhaseGeneration,r.RunId);
            var fence=new LocalRaidSharedRunFence(scope.RaidId,1,scope.PhaseGeneration,r.PartyId,r.RunId,1,scope.SourceIdentity,new('B',64));
            var evidence=new LocalRaidSharedClearEvidence(fence,0,(uint)id,new('D',64),402,403,[402],[uid],uid,null,[],f.Context.ClockTick,1);
            counts=counts with {ClearEvidence=counts.ClearEvidence.Add(key,evidence),ClearedRuns=counts.ClearedRuns.Add(key)};
        }
        Encounter(towers[0].Key,false);
        Encounter(f.Areas.Areas.Single(p=>p.Value.Dungeon==4988).Key,true);
        Check.Equal(0,counts.PreyEncounters.Count);
        var phases=new List<LocalRaidSharedParticipation>{counts};
        for(int n=0;n<8;n++)
        {
            int tower=4993+n%2;
            var reserve=Area.Actions(f).OfType<StagePreyReserveSpawn>().First(a=>a.RawA==tower&&a.RawB==180);
            long tick=f.Context.ClockTick;
            f=Area.Apply(f,Area.Run(f,new PreyAreaReserve(reserve),tick:tick,unix:f.Areas.LastUnixSeconds),tick:tick);
            var target=f.Areas.Reservations[tower];
            var wave=Area.Run(f,new PreyAreaSpawn(Area.Spawn(f,tower)),tick:target.DueTick,unix:target.DeadlineUnixSeconds);
            Check.True(wave.Outcome is null&&wave.Dungeons.Single().StateAfter==StageDungeonState.Open);
            f=Area.Apply(f,wave,tick:target.DueTick);
            var slot=f.Areas.Areas[target.TargetArea];
            Check.True(slot is {Dungeon:>=4988 and <=4990,TypeRaw:5}&&slot.Dispatch?.Tower==tower);
            Check.True(towers.All(p=>p.Value==f.Areas.Areas[p.Key]));
            Check.Equal(n,counts.PreyEncounters.Count);
            Encounter(target.TargetArea,n<5);
            Check.Equal(n+1,counts.PreyEncounters.Count);
            phases.Add(counts);
        }
        return phases.ToArray();
    }

    private static void PreyInterceptorTitle(StageProgram program,LocalRaidSharedPhaseCompletion clear,LocalQuestDefinition quest,
        ushort uid,DateTimeOffset now)
    {
        var scope=clear.Stage.Scope with {RaidType=3,SourceIdentity=StageRuntimeKernel.SourceIdentity(program)};
        var captures=PreyBattles(program,scope,uid);
        var stage=clear.Stage with {Scope=scope};
        LocalRaidQuestFlags Flags(LocalRaidSharedParticipation counts,ushort actor)=>
            LocalRaidPhaseQuestRules.Conditions(clear with {Stage=stage,Participation=counts},actor);
        var qualified=LocalRaidQuestFlags.PreyInterceptors;
        foreach(int n in new[]{0,4,8})Check.Equal(LocalRaidQuestFlags.None,Flags(captures[n],uid));
        foreach(int n in new[]{5,6,7})Check.Equal(qualified,Flags(captures[n],uid));
        var five=captures[5];
        Check.Equal(LocalRaidQuestFlags.None,Flags(five,11));
        var key=five.PreyEncounters.Keys.First();
        var proof=five.ClearEvidence[key];
        foreach(var mismatch in new[]{proof with {Participants=[11]},proof with {Basis=LocalRaidSharedClearBasis.SourceKickClear},
            proof with {Fence=proof.Fence with {PartyId=Guid.NewGuid()}}})
            Check.Equal(LocalRaidQuestFlags.None,Flags(five with {ClearEvidence=five.ClearEvidence.SetItem(key,mismatch)},uid));
        var active=LocalQuestsRules.InitialActive(quest,now);
        Check.True(LocalRaidPhaseQuestRules.Tracks(quest)&&active.Remaining is [5]);
        Check.True(LocalRaidPhaseQuestRules.Legacy(quest,active with {RaidAcceptedAt=null,Remaining=[1]}));
        var fact=new LocalRaidQuestPhase(scope.RaidId,3,0,now.AddSeconds(1)){QuestFlags=qualified};
        Check.True(ReferenceEquals(active,LocalRaidPhaseQuestRules.Recount(quest,active,
            [fact with {CompletedAt=now},fact with {StageIndex=1},fact with {QuestFlags=0},fact with {Mode=LocalRaidMode.Guide}])));
        var done=LocalRaidPhaseQuestRules.Recount(quest,active,[fact,fact]);
        Check.True(done.Remaining is [0]&&done.Receipts.SetEquals([fact.Key]));
    }
}
