using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    private static Task SpecialRaidConditions()
    {
        const ushort uid=11,other=12;
        var raid=Guid.NewGuid();
        var scope=new StageExecutionScope(Guid.NewGuid(),1,raid,6,1,2,new('B',64));
        var stage=new StageExecutionState(scope,2,10,true,ImmutableDictionary<int,int>.Empty,
            ImmutableDictionary<StageDungeonId,StageDungeonState>.Empty,ImmutableDictionary<StageTimerKey,StagePendingTimer>.Empty,[],0);
        var participation=LocalRaidSharedParticipation.Empty with {DeathCounts=ImmutableDictionary<ushort,uint>.Empty.Add(other,1)};
        var final=new LocalRaidSharedPhaseCompletion(stage,participation,2,new('A',64),DateTimeOffset.UtcNow);
        Check.Equal(LocalRaidQuestFlags.None,LocalRaidPhaseQuestRules.Conditions(final,uid));
        final=final with {QuestRoles=new(uid,[other])};
        var skips=LocalRaidQuestFlags.NoPhantomClear|LocalRaidQuestFlags.NoRoxyKill;
        Check.Equal(skips|LocalRaidQuestFlags.RaidLeader|LocalRaidQuestFlags.Deathless,LocalRaidPhaseQuestRules.Conditions(final,uid));
        Check.Equal(skips|LocalRaidQuestFlags.PartyLeader,LocalRaidPhaseQuestRules.Conditions(final,other));
        foreach(uint dungeon in new uint[]{100000243,100000244,100000355,100000356,100000274})
        {
            var run=Guid.NewGuid();
            var fence=new LocalRaidSharedRunFence(raid,1,1,Guid.NewGuid(),run,1,scope.SourceIdentity,new('D',64));
            var proof=new LocalRaidSharedClearEvidence(fence,0,dungeon,new('E',64),402,403,[402],[other],other,null,[],1,2);
            var actual=participation with {ClearEvidence=participation.ClearEvidence.Add(new(1,run),proof)};
            var result=LocalRaidPhaseQuestRules.Conditions(final with {Participation=actual},uid);
            Check.Equal(dungeon==100000274,result.HasFlag(LocalRaidQuestFlags.NoPhantomClear));
            Check.True(result.HasFlag(LocalRaidQuestFlags.NoRoxyKill));
        }
        var killed=final with {Participation=participation with {RoxyKilled=true}};
        Check.False(LocalRaidPhaseQuestRules.Conditions(killed,uid).HasFlag(LocalRaidQuestFlags.NoRoxyKill));
        var ozma=final with {Stage=stage with {Scope=scope with {RaidType=7}},
            Participation=participation with {OzmaRestrictedEntrants=[uid],OzmaCoinPayers=[other]}};
        Check.Equal(LocalRaidQuestFlags.RaidLeader|LocalRaidQuestFlags.NoCoinSpent,LocalRaidPhaseQuestRules.Conditions(ozma,uid));
        Check.Equal(LocalRaidQuestFlags.NoRestrictedEntry,LocalRaidPhaseQuestRules.Conditions(ozma,other));
        foreach(int level in new[]{0,1,2,3})
        foreach(byte phase in new byte[]{0,1})
        {
            var captured=ozma with {Stage=ozma.Stage with {Scope=ozma.Stage.Scope with {StageIndex=phase},Symbols=stage.Symbols.Add(201,level)}};
            var result=LocalRaidPhaseQuestRules.Conditions(captured,uid);
            Check.Equal(level>=1,result.HasFlag(LocalRaidQuestFlags.ChaosOne));
            Check.Equal(level>=2,result.HasFlag(LocalRaidQuestFlags.ChaosTwo));
        }
        return Task.CompletedTask;
    }

    private static async Task SpecialRaidClaims(string pvf,byte type)
    {
        using var provider=new PvfResourceProvider(pvf,Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH"),
            budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);
        ushort[] ids=type==6?[8729,8730,8731,8732,8733]:[7028,7029,7031,7033,12435];
        quests.Prepare(ids);
        var rows=ids.Select(id=>quests.Get(id)!).ToArray();
        var items=new LocalPvfItemTemplates(provider);
        items.Prepare(rows.Select(q=>q.Rewards.Single().Template).ToArray());
        await using var f=await Fixture.Create(1,p=>new SirocoQuestRewards(p),twoStages:true,client110Raid:type);
        var first=f.Request.Members.Single();
        ushort uid=first.Identity.Uid;
        var now=f.Request.InitializationImage.ActivatedAtUtc;
        var progression=new LocalProgressionCatalog(provider);
        progression.Prepare([first.ExpectedAccount.Selected!.Job]);
        var executor=new LocalQuestsExecutor(f.Store,quests,progression,items.Get,new Idle(),clock:()=>now);
        var cursor=LocalQuestAcceptReplay.Empty;
        async Task<LocalGameplayOutcome> Send(SessionCommand cmd,LocalGameplayStatus expected)
        {
            var current=await Refresh(f,first);
            IModuleState[] states=[current.ExpectedAccount,current.BeforeAssets,cursor,current.Channel];
            var context=new CommandContext(first.Identity.OwnerGuid,new(true,0,null,states.ToImmutableDictionary(s=>s.GetType())));
            var effect=await executor.ExecuteAsync(cmd,context,default);
            using var write=effect.Prepared;
            var result=(LocalGameplayOutcome)(write?.Success??effect).Outcome!;
            Check.True(result.Result==expected,$"{cmd} expected {expected}, got {result.Result} {result.Reason}");
            Check.True(write?.Commit() is null);
            cursor=result.QuestReplay??cursor;
            return result;
        }
        var before=await Refresh(f,first);
        var extra=LocalAssetsRules.PlanGrant(before.ExpectedAccount,before.BeforeAssets,new LocalAssetGrant(Fixture.Ticket,20,new(0,0)));
        var hero=before.ExpectedAccount.Selected!;
        if(type==7)hero=hero with {Gameplay=hero.Gameplay with {Quests=hero.Gameplay.Quests with
            {Cleared=hero.Gameplay.Quests.Cleared.SetItem(12422,1)}}};
        using(var grant=await f.Store.PrepareGameplayChangeAsync(before.ExpectedAccount,before.BeforeAssets,hero,extra,default))
            grant.Commit();
        foreach(var q in rows)
        {
            Check.True(LocalRaidPhaseQuestRules.Tracks(q)&&q.UnsupportedReason is null);
            var accepted=await Send(new LocalQuestAcceptCommand(q.Id),LocalGameplayStatus.Accepted);
            var character=accepted.Account.Selected!;
            var active=character.Gameplay.Quests.Active[q.Id];
            var legacy=active with {RaidAcceptedAt=null,Remaining=[0],Receipts=["ordinary-clear"]};
            Check.True(LocalRaidPhaseQuestRules.Legacy(q,legacy));
            var clear=LocalQuestsRules.AdvanceDungeon(character,accepted.Assets!,new("ordinary-clear",101,LocalQuestDungeonEventKind.DungeonCleared),quests);
            Check.True(ReferenceEquals(character,clear));
            var fact=new LocalRaidQuestPhase(Guid.NewGuid(),type,1,now.AddMinutes(1)){QuestFlags=(LocalRaidQuestFlags)1023};
            var unchanged=LocalRaidPhaseQuestRules.Recount(q,active,
                [fact with {CompletedAt=now},fact with {Mode=LocalRaidMode.Guide},fact with {Mode=LocalRaidMode.Squad},
                 fact with {QuestFlags=0},fact with {RaidType=(byte)(type==6?7:6)}]);
            Check.True(ReferenceEquals(active,unchanged));
            var hard=LocalRaidPhaseQuestRules.Recount(q,active,[fact with {Mode=LocalRaidMode.Hard}]);
            Check.Equal(type==7,ReferenceEquals(active,hard));
            await Send(new LocalQuestCompleteCommand(q.Id),LocalGameplayStatus.Rejected);
        }
        int required=type==6?15:5;
        for(int i=0;i<=required;i++)
        {
            now=now.AddHours(1);
            f.Request=Request(f,await Refresh(f,first),now);
            var runtime=await CommittedRewardRuntime(f);
            var original=runtime.CompletedPhases[0];
            foreach(byte phase in new byte[]{0,1})
            {
                var capture=original with
                {
                    Stage=original.Stage with {Scope=original.Stage.Scope with {StageIndex=phase,PhaseGeneration=phase+1},
                        Symbols=original.Stage.Symbols.SetItem(201,phase==0?1:2)},
                    CompletedAt=now.AddMinutes(phase+1),QuestRoles=i==0?null:new(uid,[uid])
                };
                runtime=runtime with {CompletedPhases=runtime.CompletedPhases.SetItem(phase,capture)};
                if(i==required&&phase==1)
                {
                    using(var discarded=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,phase),default)){}
                    await Send(new LocalQuestCompleteCommand(type==6?(ushort)8729:(ushort)7029),LocalGameplayStatus.Rejected);
                    if(type==7)await Send(new LocalQuestCompleteCommand(12435),LocalGameplayStatus.Rejected);
                }
                using var write=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,phase),default);
                var completion=write.Completion;
                LocalRaidRewardRules.Validate(JsonSerializer.Deserialize<LocalRaidRewardCompletion>(JsonSerializer.Serialize(completion))!);
                if(i==0)Check.False(completion.Manifest.Contains("QuestFlags",StringComparison.Ordinal));
                write.Commit();
            }
            if(i==0)foreach(var q in rows)await Send(new LocalQuestCompleteCommand(q.Id),LocalGameplayStatus.Rejected);
            if(i==1)
            {
                var refreshed=await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Initialized);
                foreach(var q in rows)
                {
                    var active=refreshed.Account.Selected!.Gameplay.Quests.Active[q.Id];
                    Check.True(active.Remaining.All(n=>n==LocalRaidPhaseQuestRules.Required(q)-1),$"Q{q.Id} wrong special progress");
                }
            }
        }
        foreach(var q in rows)
        {
            var cmd=new LocalQuestCompleteCommand(q.Id);
            var paid=await Send(cmd,LocalGameplayStatus.Completed);
            Check.Equal(1u,paid.Assets!.Items.Single(i=>i.Template.TemplateId==q.Rewards.Single().Template).Count);
            var replay=await Send(cmd,LocalGameplayStatus.Completed);
            Check.True(LocalItemRules.SameAssets(paid.Assets!,replay.Assets!));
        }
    }
}
