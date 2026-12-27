using System.Collections.Immutable;
using System.Security.Cryptography;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    private sealed record SourceRoster(LocalRaidLobbyDefinition Lobby,StageProgram Program,LocalChannelKind Kind,
        LocalItemTemplate Ticket,int Attempts);

    // Only the battle itself is simulated. Read current 110CN roles, stage rules,
    // cards, title rewards and ticket costs through the regular resource catalogs.
    private static async Task SourceRaidClaims(string pvf,byte type)
    {
        ushort[] ids=type switch
        {
            0=>[6742,6743,6744],1=>[6755,6756,6757],2=>[7004,7005],3=>[8919,8923,8924],
            _=>throw new ArgumentOutOfRangeException(nameof(type))
        };
        var kind=type switch {0=>LocalChannelKind.Anton,1=>LocalChannelKind.Luke,2=>LocalChannelKind.Fiendwar,_=>LocalChannelKind.Prey};
        string digest;
        using(var stream=File.OpenRead(pvf))digest=Convert.ToHexString(SHA256.HashData(stream));
        using var provider=new PvfResourceProvider(pvf,Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH"),
            sourceSha256:digest,stableSource:true,budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);
        ushort[] prepared=type==3?[..ids,8921]:ids;
        quests.Prepare(prepared);
        var rows=ids.Select(id=>quests.Get(id)!).ToArray();
        int attempts=type switch {2=>10,3=>30,_=>15};
        var raids=new LocalRaidResourceCatalog(provider);raids.Prepare();
        var stages=new LocalRaidStageCatalog(provider,raids,new StageArchiveIdentity(digest,new FileInfo(pvf).Length));stages.Prepare();
        var lobbies=new LocalRaidLobbyCatalog(provider,raids);lobbies.Prepare();
        var rewards=LocalRaidSourceRewardCatalog.CreateSourceRewardV1(provider,raids,stages,new LocalPvfGiftBoxCatalog(provider),unlimitedChallenges:true);
        rewards.Prepare();
        var lobby=lobbies.Get(type)!;
        var program=stages.Programs.Single(p=>p.RaidType==type);
        var ticket=lobby.NormalEntryCosts.Single();
        Check.Equal(1u,ticket.Count);
        var items=new LocalPvfItemTemplates(provider);
        items.Prepare(prepared.Select(id=>quests.Get(id)!.Rewards.Single().Template).Append(ticket.Item));
        var roster=new SourceRoster(lobby,program,kind,items.Get(ticket.Item)!,attempts);
        await using var f=await Fixture.Create(type<=1?2:1,_=>rewards,client110Raid:type,roster:roster);
        var now=f.Request.InitializationImage.ActivatedAtUtc;
        var progression=new LocalProgressionCatalog(provider);
        progression.Prepare([f.Request.Members[0].ExpectedAccount.Selected!.Job]);
        var executor=new LocalQuestsExecutor(f.Store,quests,progression,items.Get,new Idle(),clock:()=>now);
        var cursors=f.Request.Members.Select(_=>LocalQuestAcceptReplay.Empty).ToArray();
        async Task<LocalGameplayOutcome> Send(int index,SessionCommand command,LocalGameplayStatus expected)
        {
            var current=await Refresh(f,f.Request.Members[index]);
            IModuleState[] states=[current.ExpectedAccount,current.BeforeAssets,cursors[index],current.Channel];
            var ctx=new CommandContext(current.Identity.OwnerGuid,new(true,0,null,states.ToImmutableDictionary(s=>s.GetType())));
            var effect=await executor.ExecuteAsync(command,ctx,default);
            using var write=effect.Prepared;
            var result=(LocalGameplayOutcome)(write?.Success??effect).Outcome!;
            Check.True(result.Result==expected,$"Raid {type} {command} expected {expected}, got {result.Result} {result.Reason}");
            Check.True(write?.Commit() is null);cursors[index]=result.QuestReplay??cursors[index];return result;
        }
        int Recipient(ushort id)=>id is 6742 or 6755?1:0;
        for(int index=0;index<f.Request.Members.Length;index++)
        foreach(var q in rows)
        {
            Check.True(LocalRaidPhaseQuestRules.Tracks(q));
            var accepted=await Send(index,new LocalQuestAcceptCommand(q.Id),LocalGameplayStatus.Accepted);
            var active=accepted.Account.Selected!.Gameplay.Quests.Active[q.Id];
            var rejected=new LocalRaidQuestPhase(Guid.NewGuid(),type,type==2?(byte)0:(byte)1,now.AddMinutes(1));
            Check.True(ReferenceEquals(active,LocalRaidPhaseQuestRules.Recount(q,active,
                [rejected with {StageIndex=(byte)(1-rejected.StageIndex)},rejected with {RaidType=7},
                 rejected with {Mode=LocalRaidMode.Squad},rejected with {Mode=LocalRaidMode.Hard}])));
            await Send(index,new LocalQuestCompleteCommand(q.Id),LocalGameplayStatus.Rejected);
        }
        if(type==3)
        {
            // Five ordinary dungeon clear notifications cannot substitute for a tower wave.
            var accepted=await Send(0,new LocalQuestAcceptCommand(8921),LocalGameplayStatus.Accepted);
            var c=accepted.Account.Selected!;
            var assets=(await Refresh(f,f.Request.Members[0])).BeforeAssets;
            for(int n=0;n<5;n++)
                Check.True(ReferenceEquals(c,LocalQuestsRules.AdvanceDungeon(c,assets,
                    new($"defence-{n}",4988,LocalQuestDungeonEventKind.DungeonCleared),quests)));
            await Send(0,new LocalQuestCompleteCommand(8921),LocalGameplayStatus.Rejected);
        }
        if(type==1)
            Check.Throws<InvalidDataException>(()=>LocalRaidPhaseQuestRules.ValidateObjective(6755,"title",0,[],[15],"item",
                "作为攻坚队队长， 通关卢克团队模式15次。 (第二阶段为基础)"));
        for(int n=1;n<=attempts;n++)
        {
            now=now.AddMinutes(5);
            var old=f.Request;
            var members=ImmutableArray.CreateBuilder<LocalRaidSharedAdmissionMember>();
            foreach(var member in old.Members)members.Add(await Refresh(f,member));
            var raid=old.Raid with {RaidId=Guid.NewGuid(),Members=old.Raid.Members.Select((m,i)=>
                m with {CharacterRevision=members[i].BeforeAssets.Revision}).ToImmutableArray()};
            var parties=old.Parties.Select(p=>p with {PartyId=Guid.NewGuid(),RaidId=raid.RaidId}).ToImmutableArray();
            var image=LocalRaidInitialization.Prepare(program,old.InitializationImage.Scope with {RaidId=raid.RaidId},
                members.Select(m=>m.Identity.Uid).ToImmutableArray(),Guid.NewGuid(),0,now,1,123).Image;
            f.Request=old with {Raid=raid,Parties=parties,InitializationImage=image,Members=members.ToImmutable()};
            var runtime=await CommittedRewardRuntime(f);
            var original=runtime.CompletedPhases[0];
            var roles=LocalRaidRecruiting.CaptureQuestRoles(raid,runtime,parties);
            foreach(var source in rewards.Get(type).Phases.OrderBy(p=>p.StageIndex))
            {
                byte phase=source.StageIndex;
                var counts=members.ToImmutableDictionary(m=>m.Identity.Uid,_=>checked((uint)Math.Max(1,source.MinimumClears)));
                var participation=runtime.Participation with {PhaseClears=runtime.Participation.PhaseClears.SetItem(phase,counts)};
                var stage=original.Stage with {Scope=image.Scope with {StageIndex=phase,PhaseGeneration=phase+1}};
                if(type==3&&phase==0&&n==2)
                {
                    var actual=PreyBattles(program,stage.Scope,members[0].Identity.Uid)[7];
                    participation=actual with {PhaseClears=participation.PhaseClears.SetItem(0,
                        counts.SetItem(members[0].Identity.Uid,checked((uint)actual.ClearEvidence.Count)))};
                }
                var capture=original with {Stage=stage,Participation=participation,CompletedAt=now.AddMinutes(phase+1),QuestRoles=roles,
                    FiendwarConditions=LocalFiendwarQuestRules.AtVictory(stage,runtime.Mechanics.FiendwarDomain)};
                runtime=runtime with {CompletedPhases=runtime.CompletedPhases.SetItem(phase,capture),Participation=participation};
                using(var write=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,phase),default))
                {
                    Check.True(write.Completion.Members.All(m=>m.Eligible==source.HasRewards));
                    if(type==3&&phase==0)
                    {
                        var member=write.Completion.Members.Single();
                        Check.False(member.Eligible);
                        Check.Equal(n==2?LocalRaidQuestFlags.PreyInterceptors:LocalRaidQuestFlags.None,member.QuestFlags);
                    }
                    write.Commit();
                }
                if(type==3&&phase==0&&n==1)await Send(0,new LocalQuestCompleteCommand(8921),LocalGameplayStatus.Rejected);
                if(phase==0&&n==attempts&&type!=2)
                    await Send(Recipient(ids[0]),new LocalQuestCompleteCommand(ids[0]),LocalGameplayStatus.Rejected);
            }
            if(n==1)
            {
                byte last=(byte)(program.Stages.Length-1);
                foreach(var member in members)await ClaimPhase(f,member,raid.RaidId,last);
                for(int index=0;index<members.Count;index++)
                {
                    var refreshed=await Send(index,new LocalDailyQuestRefreshCommand(true),LocalGameplayStatus.Initialized);
                    foreach(var q in rows)
                    {
                        var active=refreshed.Account.Selected!.Gameplay.Quests.Active[q.Id];
                        Check.Equal(LocalRaidPhaseQuestRules.Required(q)-(index==Recipient(q.Id)?1u:0u),active.Remaining.Single());
                    }
                }
            }
        }
        if(type==3)
        {
            var command=new LocalQuestCompleteCommand(8921);
            var paid=await Send(0,command,LocalGameplayStatus.Completed);
            Check.Equal(1u,paid.Assets!.Items.Single(i=>i.Template.TemplateId==quests.Get(8921)!.Rewards.Single().Template).Count);
            var replay=await Send(0,command,LocalGameplayStatus.Completed);
            Check.True(LocalItemRules.SameAssets(paid.Assets,replay.Assets!));
        }
        foreach(var q in rows)
        {
            int index=Recipient(q.Id);var cmd=new LocalQuestCompleteCommand(q.Id);
            if(type<=1)await Send(1-index,cmd,LocalGameplayStatus.Rejected);
            var paid=await Send(index,cmd,LocalGameplayStatus.Completed);
            Check.Equal(1u,paid.Assets!.Items.Single(i=>i.Template.TemplateId==q.Rewards.Single().Template).Count);
            Check.False(paid.Assets.Items.Any(i=>i.Template.TemplateId==ticket.Item));
            var replay=await Send(index,cmd,LocalGameplayStatus.Completed);
            Check.True(LocalItemRules.SameAssets(paid.Assets,replay.Assets!));
        }
    }
}
