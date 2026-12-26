using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    private static async Task Client110Action(string pvf,ushort id,bool dungeon=false)
    {
        using var provider=new PvfResourceProvider(pvf,Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH"),
            budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);
        bool title=id is 8728 or 7030;
        quests.Prepare([9164,9165,12312,16001,8746,8728,7030]);
        var q=quests.Get(id)!;
        Check.True(q.Client110Verified&&q.UnsupportedReason is null);
        var items=new LocalPvfItemTemplates(provider);
        items.Prepare([10329184,10329185,10329186,10329187,10316307,490018347,100331922,100332213]);
        await using var f=await Fixture.Create(1,p=>new SirocoQuestRewards(p),twoStages:true,
            client110Raid:id switch {7030=>7,8728=>6,_=>(byte?)null});
        var first=f.Request.Members.Single();var now=f.Request.InitializationImage.ActivatedAtUtc;
        var cursor=LocalQuestAcceptReplay.Empty;
        var progression=new LocalProgressionCatalog(provider);
        progression.Prepare([first.ExpectedAccount.Selected!.Job]);
        var executor=new LocalQuestsExecutor(f.Store,quests,progression,
            items.Get,new Idle(),clock:()=>now);
        async Task<LocalGameplayOutcome> Send(SessionCommand cmd,LocalGameplayStatus expected,params IModuleState[] extra)
        {
            var current=await Refresh(f,first);
            IModuleState[] states=[current.ExpectedAccount,current.BeforeAssets,cursor,current.Channel,..extra];
            var ctx=new CommandContext(first.Identity.OwnerGuid,new(true,0,null,states.ToImmutableDictionary(s=>s.GetType())));
            var effect=await executor.ExecuteAsync(cmd,ctx,default);using var write=effect.Prepared;
            var result=(LocalGameplayOutcome)(write?.Success??effect).Outcome!;
            Check.True(result.Result==expected,$"{cmd}: {result.Result} {result.Reason}");
            Check.True(write?.Commit() is null);cursor=result.QuestReplay??cursor;return result;
        }
        async Task Save(Func<LocalCharacter,LocalCharacter> edit)
        {
            var before=await Refresh(f,first);
            using var change=await f.Store.PrepareGameplayChangeAsync(before.ExpectedAccount,before.BeforeAssets,
                edit(before.ExpectedAccount.Selected!),before.BeforeAssets,default);
            change.Commit();
        }
        async Task<LocalRaidSharedRuntime> Start()
        {
            f.Request=Request(f,await Refresh(f,first),now);
            return await CommittedRewardRuntime(f);
        }
        async Task Settle(LocalRaidSharedRuntime runtime,byte phase,bool commit=true)
        {
            var original=runtime.CompletedPhases[0];
            var capture=original with {Stage=original.Stage with {Scope=original.Stage.Scope with {StageIndex=phase,PhaseGeneration=phase+1}},
                CompletedAt=now.AddMinutes(1+phase)};
            var settled=runtime with {CompletedPhases=runtime.CompletedPhases.SetItem(phase,capture)};
            using var write=await f.Store.PrepareSharedRaidCompletionAsync(new(settled,phase),default);
            if(commit)write.Commit();
        }
        await Save(c=>c with {Gameplay=c.Gameplay with {Quests=c.Gameplay.Quests with
            {Cleared=c.Gameplay.Quests.Cleared.Add(12312,1).Add(9164,1)}}});
        var claim=new LocalQuestCompleteCommand(id);var trigger=new LocalQuestTriggerCommand(id,0,1);
        if(id==16001||title)
        {
            var before=await Refresh(f,first);
            var extra=LocalAssetsRules.PlanGrant(before.ExpectedAccount,before.BeforeAssets,new LocalAssetGrant(Fixture.Ticket,title?30u:3u,new(0,0)));
            using(var grant=await f.Store.PrepareGameplayChangeAsync(before.ExpectedAccount,before.BeforeAssets,before.ExpectedAccount.Selected!,extra,default))
                grant.Commit();
            var historical=await Start();await Settle(historical,0);await Settle(historical,1);
            now=now.AddHours(1);
        }
        var accepted=await Send(new LocalQuestAcceptCommand(id),LocalGameplayStatus.Accepted);
        await Send(claim,LocalGameplayStatus.Rejected);
        await Send(trigger,LocalGameplayStatus.Rejected);
        if(title)
        {
            byte type=(byte)(id==8728?6:7),other=(byte)(id==8728?7:6);
            ushort otherId=(ushort)(id==8728?7030:8728);
            await Send(new LocalQuestAcceptCommand(otherId),LocalGameplayStatus.Accepted);
            var initial=accepted.Account.Selected!.Gameplay.Quests.Active[id];
            Check.True(accepted.Remaining==30&&initial.RaidAcceptedAt==now&&initial.Receipts.IsEmpty);
            var town=await Refresh(f,first);
            var ordinary=LocalQuestsRules.AdvanceDungeon(town.ExpectedAccount.Selected!,town.BeforeAssets,
                new("ordinary-clear",101,LocalQuestDungeonEventKind.DungeonCleared),quests);
            Check.True(ReferenceEquals(ordinary,town.ExpectedAccount.Selected));
            var normal=new LocalRaidQuestPhase(Guid.NewGuid(),type,1,now.AddMinutes(1));
            var counted=LocalRaidPhaseQuestRules.Recount(q,initial,[
                normal,normal,normal with {StageIndex=0},normal with {RaidId=Guid.NewGuid(),CompletedAt=now},
                normal with {RaidId=Guid.NewGuid(),RaidType=other},normal with {RaidId=Guid.NewGuid(),Mode=LocalRaidMode.Guide},
                normal with {RaidId=Guid.NewGuid(),Mode=LocalRaidMode.Squad},normal with {RaidId=Guid.NewGuid(),Mode=LocalRaidMode.Hard}
            ]);
            Check.Equal(id==8728?28u:29u,counted.Remaining.Single());
            await Save(c=>{
                var state=c.Gameplay.Quests;
                var old=initial with {Remaining=[id==8728?0u:1u],Receipts=["ordinary-clear"],RaidAcceptedAt=null};
                return c with {Gameplay=c.Gameplay with {Quests=state with {Active=state.Active.SetItem(id,old)}}};
            });
            now=now.AddMinutes(10);
            var upgraded=await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Initialized);
            var migrated=upgraded.Account.Selected!.Gameplay.Quests.Active[id];
            Check.True(migrated.RaidAcceptedAt==now&&migrated.Remaining is [30]&&migrated.Receipts.IsEmpty);
            await Send(claim,LocalGameplayStatus.Rejected);
            await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Unchanged);
            for(int index=1;index<=30;index++)
            {
                now=now.AddHours(1);
                var raid=await Start();
                await Settle(raid,0);
                if(index is 1 or 30)
                {
                    await Settle(raid,1,false);
                    await Send(claim,LocalGameplayStatus.Rejected);
                }
                await Settle(raid,1);
                if(index is 1 or 29)
                {
                    await Settle(raid,1);
                    var refresh=await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Initialized);
                    var progress=refresh.Account.Selected!.Gameplay.Quests.Active[id];
                    Check.True(progress.Remaining.Single()==30-index&&progress.Receipts.Count==index);
                    Check.True(refresh.Account.Selected.Gameplay.Quests.Active[otherId].Remaining is [30]);
                    await Send(claim,LocalGameplayStatus.Rejected);
                }
            }
            var paid=await Send(claim,LocalGameplayStatus.Completed);
            await Send(new LocalQuestCompleteCommand(otherId),LocalGameplayStatus.Rejected);
            uint reward=id==8728?100331922u:100332213u;
            Check.Equal(1u,paid.Assets!.Items.Single(i=>i.Template.TemplateId==reward).Count);
            await Send(new LocalQuestAcceptCommand(id),LocalGameplayStatus.Rejected);
        }
        else if(id==9165)
        {
            await Save(c=>{
                var state=c.Gameplay.Quests;var active=state.Active[id] with {Remaining=[0],Receipts=["client-action:0","stackable-use:200"]};
                return c with {Gameplay=c.Gameplay with {Quests=state with {Active=state.Active.SetItem(id,active)}}};
            });
            var old=await Refresh(f,first);
            Check.Equal(1u,LocalQuestsRules.Remaining(old.ExpectedAccount.Selected!,old.BeforeAssets,q,quests));
            await Send(claim,LocalGameplayStatus.Rejected);
            Check.Equal(12,q.Data.Length);
            items.Prepare(q.Data.Select(item=>(uint)item));
            foreach(int template in q.Data)
                Check.True(items.GetPotion((uint)template) is {Client110DungeonOnly:true,Client110ClientEffect:true},$"Potion {template}");
            const uint light=10329187;
            var inventory=LocalAssetsRules.PlanGrant(old.ExpectedAccount,old.BeforeAssets,new LocalAssetGrant(items.Get(light)!,1,new(0,0)));
            using(var grant=await f.Store.PrepareGameplayChangeAsync(old.ExpectedAccount,old.BeforeAssets,old.ExpectedAccount.Selected!,inventory,default))
                grant.Commit();
            var ready=await Refresh(f,first);
            var potion=new LocalPotionExecutor(f.Store,items,new Idle(),clock:()=>now.ToUnixTimeMilliseconds(),quests:quests);
            var slot=ready.BeforeAssets.Items.Single(i=>i.Template.TemplateId==light).Slot;
            var room=new LocalDungeonRoom(0,0,1,[]);
            var run=new LocalDungeonState(first.Identity.OwnerGuid,first.Identity.Epoch,first.Identity.Uid,LocalDungeonPhase.Ready,1,[],
                new(4000,1,0,0,0,room)){RunId=Guid.NewGuid(),Room=room,InitializedRooms=ImmutableHashSet.Create(((byte)0,(byte)0))};
            async Task Drink(bool commit)
            {
                IModuleState[] states=[ready.ExpectedAccount,ready.BeforeAssets,run];
                var ctx=new CommandContext(first.Identity.OwnerGuid,new(true,0,null,states.ToImmutableDictionary(s=>s.GetType())));
                var effect=await potion.ExecuteAsync(new LocalPotionUseCommand(1,slot,0,0x11,light),ctx,default);
                using var write=effect.Prepared;
                var result=(LocalPotionOutcome)(write?.Success??effect).Outcome!;
                Check.True(result is {Result:LocalPotionStatus.Used,QuestProgressChanged:true},result.Reason??"Potion did not progress");
                if(commit)Check.True(write!.Commit() is null);
            }
            await Send(claim,LocalGameplayStatus.Rejected,run);
            await Drink(false);
            await Send(claim,LocalGameplayStatus.Rejected);
            await Drink(true);
            IModuleState[] handIn=dungeon?[run]:[];
            await Send(trigger,LocalGameplayStatus.Progressed,handIn);
            var paid=await Send(claim,LocalGameplayStatus.Completed,handIn);
            foreach(uint item in new uint[]{10329184,10329185,10329186,10329187})
                Check.Equal(10u,paid.Assets!.Items.Single(i=>i.Template.TemplateId==item).Count);
        }
        else
        {
            Check.Equal(5u|(5u<<9),accepted.Remaining);
            var initial=accepted.Account.Selected!.Gameplay.Quests.Active[id];
            var normal=new LocalRaidQuestPhase(Guid.NewGuid(),6,0,now.AddMinutes(1));
            var counted=LocalRaidPhaseQuestRules.Recount(q,initial,[
                normal,normal,normal with {RaidId=Guid.NewGuid(),Mode=LocalRaidMode.Guide},
                normal with {RaidId=Guid.NewGuid(),CompletedAt=now},normal with {RaidId=Guid.NewGuid(),StageIndex=1,Mode=LocalRaidMode.Hard}
            ]);
            Check.True(counted.Remaining.SequenceEqual(new uint[]{4,4}));
            await Save(c=>{
                var state=c.Gameplay.Quests;var old=initial with {Remaining=[0],Receipts=["ordinary-clear"],RaidAcceptedAt=null};
                return c with {Gameplay=c.Gameplay with {Quests=state with {Active=state.Active.SetItem(id,old)}}};
            });
            now=now.AddMinutes(10);
            var upgraded=await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Initialized);
            var migrated=upgraded.Account.Selected!.Gameplay.Quests.Active[id];
            Check.True(migrated.RaidAcceptedAt==now&&migrated.Remaining.SequenceEqual(new uint[]{5,5})&&migrated.Receipts.IsEmpty);
            await Send(claim,LocalGameplayStatus.Rejected);
            await Send(new LocalQuestAcceptCommand(8746),LocalGameplayStatus.Accepted);
            for(int index=0;index<5;index++)
            {
                now=now.AddHours(1);var raid=await Start();
                if(index==0)
                {
                    await Settle(raid,0,false);
                    await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Unchanged);
                }
                await Settle(raid,0);await Settle(raid,0);
                await Send(claim,LocalGameplayStatus.Rejected);
                await Settle(raid,1);
                if(index==4)break; // The last settlement must be visible on hand-in without a town refresh.
                var refresh=await Send(new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Initialized);
                var remaining=refresh.Account.Selected!.Gameplay.Quests.Active;
                Check.True(remaining[id].Remaining.SequenceEqual(new uint[]{4u-(uint)index,4u-(uint)index}));
                Check.Equal((uint)Math.Max(1-index,0),remaining[8746].Remaining[0]);
            }
            var paid=await Send(claim,LocalGameplayStatus.Completed);
            Check.Equal(1u,paid.Assets!.Items.Single(i=>i.Template.TemplateId==10316307).Count);
        }
        var beforeReplay=await Refresh(f,first);
        await Send(claim,LocalGameplayStatus.Completed);
        var afterReplay=await Refresh(f,first);
        Check.Equal(beforeReplay.BeforeAssets.Revision,afterReplay.BeforeAssets.Revision);
        Check.True(LocalItemRules.SameAssets(beforeReplay.BeforeAssets,afterReplay.BeforeAssets));
    }
}
