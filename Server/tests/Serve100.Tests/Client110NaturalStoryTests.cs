using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

// Offline 110CN scenario. Static room monsters, ordinary clear and quest XP only.
// Simulate callback delivery and commit revisions, without NPC movement, a database or a client.
internal sealed class Client110NaturalStoryTests
{
    private readonly LocalQuestCatalog quests;
    private readonly LocalProgressionCatalog progression;
    private readonly LocalSkillCatalog skills;
    private readonly LocalGameplayCharacterTemplates templates;
    private readonly LocalDungeonExperienceCatalog experience;
    private readonly LocalTownRoutes towns;
    private readonly LocalPvfItemTemplates items;
    private readonly LocalQuestDefinition[] story;
    private readonly Dictionary<ushort,LocalDungeonDefinition> maps;
    private readonly HashSet<uint> needed;
    private LocalCharacter actor=null!;
    private LocalAssetsSnapshot assets=null!;
    private LocalAccountSnapshot Account=>new(LocalAccountSnapshot.LocalAccount,assets.Owner,assets.Epoch,LocalEntryPhase.TownReady,[actor],actor);

    private Client110NaturalStoryTests(PvfResourceProvider provider,byte[] jobs)
    {
        quests=new(provider);quests.Prepare();
        var characters=new LocalCharacterTemplates(provider);characters.Prepare();
        var tutorials=new LocalTutorialCatalog(provider);tutorials.Prepare();
        skills=new(provider);skills.Prepare(jobs);
        progression=new(provider);progression.Prepare(jobs);
        templates=new(characters,skills,progression,tutorials:tutorials);
        towns=new(provider){RelaxedClient110QuestGates=true};towns.Prepare();
        experience=new(provider);experience.Prepare();
        // The separate arena chain starts at 4740. It has no prerequisite on the main story.
        story=quests.All.Where(x=>x.Grade=="epic"&&x.MinimumLevel<110&&x.Id!=4740)
            .OrderBy(x=>x.MinimumLevel).ThenBy(x=>x.Id).ToArray();
        var definitions=new LocalDungeonCatalog(provider,quests,tutorials:tutorials).PreparedDefinitions();
        maps=story.Where(x=>!x.DestinationDungeons.IsEmpty).ToDictionary(x=>x.Id,x=>definitions
            .Where(d=>x.DestinationDungeons.Contains((int)d.Id)&&d.QuestConnections.Contains(x.Id)).OrderBy(d=>d.Difficulty).First());
        needed=story.SelectMany(x=>x.Materials).Select(row=>row.Template).Append(LocalCommunicatorRules.ItemId).ToHashSet();
        items=new(provider);items.Prepare(needed);
    }

    internal static Task Run(string archive,string profile)
    {
        using var provider=new PvfResourceProvider(archive,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var jobs=Enumerable.Range(0,17).Select(n=>(byte)n).ToArray();
        var route=new Client110NaturalStoryTests(provider,jobs);
        int completed=0;
        foreach(byte job in jobs)
        for(byte branch=0;branch<=5;branch++)
        {
            if(job is 9 or 10?branch!=0:branch==0||!route.skills.SupportsBranch(job,branch))continue;
            foreach(byte choice in new byte[]{0,1})
            {
                route.Follow(job,branch,choice);
                completed++;
            }
        }
        Check.Equal(130,completed);
        return Task.CompletedTask;
    }

    private void Follow(byte job,byte branch,byte choice)
    {
        var template=templates.Get(job,0)!;
        var profile=template.Gameplay;
        if(profile.Tutorial is {Completed:false} tutorial)
            profile=profile with {Tutorial=tutorial with {Completed=true,ReturnPoint=new(38,1,450,234,5)}};
        actor=new(1,0,"Journey",job,1,1,1,template.Stats,38,1,450,234,5,0,"SYNTHETIC"){Gameplay=profile};
        assets=new(Guid.NewGuid(),1,actor.Id,actor.Revision,[]);
        var trace=$"job {job}/{branch}, answer {choice}";
        while(!Cleared(13488))
        {
            var q=story.FirstOrDefault(x=>x.MinimumLevel<=actor.Level&&!Cleared(x.Id)&&LocalQuestsRules.AcceptanceIssue(actor,x,quests)==null)
                ??throw new InvalidDataException($"Story blocked {trace} at level {actor.Level} after {actor.Gameplay.Quests.Cleared.Count} quests");
            if(q.Id is 3145 or 4873 or 3355 or 21096 or 21137 or 21095 or 12422 or 12876 or 12884 or 13488)
                Check.True(Available(q.Id),$"{trace} missing Q{q.Id}");
            actor=LocalQuestsRules.Accept(actor,assets,q,quests,advanceTownRange:false);
            if(maps.TryGetValue(q.Id,out var dungeon))Battle(q,dungeon);
            Interact(q,choice);
            Check.Equal(0u,LocalQuestsRules.Remaining(actor,assets,q,quests));
            Complete(q);
            if(job==16&&q.Id==3355)
            {
                Check.Equal((byte)0,actor.Gameplay.Progression.GrowType);
                Check.False(Available(21096)||Available(21137)||Available(21095));
                // Also test a late first change at the exact 50-level minimum, independently
                // from the experience-driven route which may already exceed that threshold.
                var at50=actor with {Level=50};
                LocalCharacter Choose(LocalCharacter source)
                {
                    var changed=LocalClassChangeRules.Change(source,branch,skills,progression);
                    var projected=Client110QuestsCommerceModule.BuildAvailableQuestIds(changed,quests,assets);
                    Check.True(projected.Contains(branch==1?(ushort)21096:(ushort)21137));
                    Check.False(projected.Contains(branch==1?(ushort)21137:(ushort)21096));
                    Check.True(ReferenceEquals(changed,LocalClassChangeRules.Change(changed,branch,skills,progression)));
                    Check.Throws<InvalidDataException>(()=>LocalClassChangeRules.Change(changed,(byte)(3-branch),skills,progression));
                    return changed;
                }
                _=Choose(at50);
                actor=Choose(actor);
            }
            if(job is not (9 or 10 or 16)&&actor.Level>=15&&actor.Gameplay.Progression.GrowType==0)
                actor=LocalClassChangeRules.Change(actor,branch,skills,progression);
        }
        Check.True(Cleared(3145)&&Cleared(21095)&&Cleared(12422)&&Cleared(12876)&&Cleared(12896)&&Cleared(13136),trace);
        Check.True(Cleared(13130)==(job!=15)&&Cleared(13356)==(job==15),trace);
        Check.Equal((byte)(choice+1),actor.Gameplay.Quests.Cleared[12884]);
        Check.True(Cleared(12912)==(choice==0)&&Cleared(12885)==(choice==1));
        Check.True(actor.Level==110&&Available(13721),trace);
        bool Cleared(ushort id)=>actor.Gameplay.Quests.Cleared.ContainsKey(id);
        bool Available(ushort id)=>Client110QuestsCommerceModule.BuildAvailableQuestIds(actor,quests,assets).Contains(id);
    }

    private void Gain(uint award)
    {
        var xp=LocalProgressionRules.AddExperience(actor.Job,actor.Level,actor.Stats,actor.Gameplay.Progression,award,progression);
        actor=actor with {Level=xp.Level,Stats=xp.Stats,Gameplay=LocalSkillBuilds.ApplyProgression(actor.Gameplay,xp.Progression)};
    }
    private void Grant(params LocalAssetGrant[] grants)
    {
        var plan=LocalAssetsRules.PlanGrant(Account,assets,grants);
        assets=plan with {Items=plan.Items.Select(row=>row.InstanceId==Guid.Empty?row with {InstanceId=Guid.NewGuid()}:row).ToImmutableArray()};
    }
    private void Record(LocalAssetsSnapshot plan,LocalCharacter after)
    {
        long revision=assets.Revision+1;
        assets=LocalReceiptChanges.MapNewReceipts(assets,plan,row=>row with {Revision=revision}) with {Revision=revision};
        actor=after with {Revision=revision};
    }
    private void Complete(LocalQuestDefinition q)
    {
        if(q.Kind is LocalQuestKind.Seeking or LocalQuestKind.SeekAndMeetNpc)
        {
            var rows=q.Materials.Select(m=>new LocalAssetDebit(assets.Items.Single(i=>i.Template.TemplateId==m.Template).InstanceId,m.Count));
            assets=LocalAssetsRules.Consume(Account,assets,rows.ToArray());
        }
        // Keep only fixed rewards needed by later objectives, including Q13595's communicator.
        foreach(var gift in q.Rewards.Where(row=>needed.Contains(row.Template)))
            Grant(new LocalAssetGrant(items.Get(gift.Template)!,gift.Count,new(0,0)));
        var before=actor.Gameplay;
        byte level=actor.Level;
        actor=LocalQuestsRules.MarkCompleted(actor,q);
        Check.Equal((byte)0,q.PercentExperienceAward);
        Gain(quests.ExperienceReward(q,level));
        if(q.AwakeningAward is not null||!q.SkillEffects.IsEmpty||!q.CascadeClear.IsEmpty
            ||actor.Level!=level&&(actor.Gameplay.Progression.GrowType&15)!=0)
        {
            byte grow=actor.Gameplay.Progression.GrowType;
            var advanced=LocalSkillsRules.Advance(actor.Job,actor.Level,actor.Gameplay,grow,skills);
            actor=actor with {Stats=progression.Growth(actor.Job,actor.Level,grow,actor.Stats),
                Gameplay=LocalSkillsRules.ApplyQuestEffects(actor.Job,actor.Level,before,advanced,q.SkillEffects,skills)};
        }
    }

    private void Interact(LocalQuestDefinition q,byte choice)
    {
        if(q.Kind is LocalQuestKind.Question or LocalQuestKind.ReachRange)
        {
            if(q.NpcRangeTarget is {Town:>0} target)
                actor=actor with {Town=target.Town,Area=target.Area,X=target.X,Y=target.Y};
            if(q.Kind==LocalQuestKind.Question)
            {
                actor=LocalQuestQuestions.Answer(actor,assets,q,choice,quests,towns);
                return;
            }
            if(q.Data.Length==6)actor=actor with {Town=(ushort)q.Data[0],Area=(ushort)q.Data[1],X=(ushort)q.Data[2],Y=(ushort)q.Data[3]};
        }
        if(q.Kind is LocalQuestKind.MeetNpc or LocalQuestKind.ReachRange or LocalQuestKind.Seeking or LocalQuestKind.SeekAndMeetNpc
            ||q.Kind==LocalQuestKind.Cinematic&&q.DungeonCinematicTarget==null)
            actor=LocalQuestsRules.Trigger(actor,assets,q,0,0,quests,towns:towns);
        if(q.Id==LocalCommunicatorRules.QuestId)
        {
            var item=assets.Items.Single(i=>i.Template.TemplateId==LocalCommunicatorRules.ItemId);
            var plan=LocalCommunicatorRules.Plan(Account,assets,q,new(item.Slot,0,0,LocalCommunicatorRules.Client110Action,0,0),123456,towns);
            Record(plan.Assets,plan.Character);
            LocalCommunicatorRules.RequireCompleted(actor,assets,q,towns);
        }
    }
    private void Battle(LocalQuestDefinition q,LocalDungeonDefinition dungeon)
    {
        Check.True(dungeon.MinimumLevel<=actor.Level);
        var rooms=dungeon.Rooms.Append(dungeon.Start).DistinctBy(r=>(r.X,r.Y)).ToArray();
        uint kills=0;
        var runId=Guid.NewGuid();
        LocalDungeonState Loaded(LocalDungeonRoom room)=>new(assets.Owner,assets.Epoch,actor.Id,LocalDungeonPhase.Ready,0,[],dungeon,1)
            {RunId=runId,Room=room,InitializedRooms=[(room.X,room.Y)]};
        foreach(var room in rooms)
        foreach(var m in room.Monsters)
        {
            uint amount=experience.Reward(dungeon,m,actor.Level);
            Gain(amount);
            kills=checked(kills+amount);
            if(q.Kind==LocalQuestKind.Seeking&&q.DropRules.Any(rule=>rule.Code==m.Code))
            {
                var plan=LocalQuestDrops.Plan(Account,assets,Loaded(room),$"story-{q.Id}-{m.Code}",m.Code,1,quests,items.Get);
                if(!plan.Grants.IsEmpty)Grant(plan.Grants.ToArray());
            }
            if(q.Kind is LocalQuestKind.HuntMonster or LocalQuestKind.HuntEnemy&&q.Data[2]==m.Code)
                Event(new($"monster-{q.Id}-{m.Code}",(int)dungeon.Id,LocalQuestDungeonEventKind.MonsterKilled,(int)m.Code));
        }
        if(LocalDungeonClearExperienceRules.Eligible(dungeon))
            Gain(LocalDungeonClearExperienceRules.Award([kills,0,0,0],experience.ClearExperience,0));
        if(q.DungeonCinematicTarget is {} movie)
        {
            var room=rooms.First(r=>r.MapId==movie.Map||r.CinematicLayer?.MapId==movie.Map);
            var run=Loaded(room) with {InitializedLayers=[(room.X,room.Y)],InCinematicLayer=room.MapId!=movie.Map};
            var account=Account;
            var reported=LocalQuestsRules.Trigger(actor,assets,q,0,0,quests,run,account);
            Record(LocalQuestCinematic.Record(account,assets,reported,q,run),reported);
            LocalQuestCinematic.RequireCompleted(actor,assets,q,run,Account);
        }
        if(q.Kind==LocalQuestKind.ClearMap)
        {
            LocalQuestsRules.RequireDungeonObjective(q,LocalDungeonState.Empty with {Definition=dungeon},quests);
            Event(new($"room-{q.Id}",(int)dungeon.Id,LocalQuestDungeonEventKind.RoomCleared,MapId:(uint)q.Data[0],Difficulty:dungeon.Difficulty));
        }
        if(q.Kind==LocalQuestKind.ClearCondition)
        {
            if(q.Subtype==11&&q.Data[2]>1)
            {
                Check.Equal(7u,LocalQuestsRules.Remaining(actor,assets,q,quests));
                foreach(var room in rooms)
                    Event(new($"room-{q.Id}-{room.X}-{room.Y}",(int)dungeon.Id,LocalQuestDungeonEventKind.RoomCleared,MapId:room.MapId));
            }
            else Event(new($"clear-{q.Id}",(int)dungeon.Id,LocalQuestDungeonEventKind.DungeonCleared));
        }
        void Event(LocalQuestDungeonEvent ev)
        {
            actor=LocalQuestsRules.AdvanceDungeon(actor,assets,ev,quests);
            Check.True(ReferenceEquals(actor,LocalQuestsRules.AdvanceDungeon(actor,assets,ev,quests)));
        }
    }
}
