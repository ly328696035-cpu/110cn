using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110QuestStoryContinuationTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} pvf
            &&Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is {Length:>0} profile)
        {
            yield return ("110CN natural story 1-110 with late archer change and both Q12884 answers",()=>Client110NaturalStoryTests.Run(pvf,profile));
            yield return ("110CN past quests bridge five missing histories across all awakened professions",()=>PastRoutes(pvf,profile));
            yield return ("110CN Exile guide accepts only completed modes and archer hunts require Adventure",()=>GuideRoutes(pvf,profile));
        }
        yield return ("110CN Elvenmere area clear quest completes at the area's last floor", ElvenmereAreaClearFloor);
        yield return ("110CN Northmyre independent classes may prove their own connected unchained awakening objective", IndependentAwakeningObjectives);
        yield return ("110CN already-awakened Northmyre story opens its fourteen branches and quest 21095", ActualResources);
    }

    private static LocalCharacter Actor(byte job,byte growth,byte level=110)
        =>new(1,0,"Journey",job,level,1,1,new(ImmutableDictionary<string,long>.Empty),
            22,4,657,242,5,0,"SYNTHETIC")
        {
            Gameplay=LocalGameplayProfile.Empty with {Initialized=true,
                Progression=LocalProgressionState.Empty with {GrowType=growth}}
        };

    private static Task PastRoutes(string path,string profile)
    {
        using var provider=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);quests.Prepare();
        var skills=new LocalSkillCatalog(provider);
        var jobs=Enumerable.Range(0,17).Select(n=>(byte)n).ToArray();
        skills.Prepare(jobs);
        int branches=0,missing=0;
        foreach(byte job in jobs)
        for(byte branch=0;branch<=5;branch++)
        {
            if(job is 9 or 10?branch!=0:branch==0||!skills.SupportsBranch(job,branch))continue;
            branches++;
            foreach(int stage in new[]{1,2,3})
            {
                var actor=Actor(job,(byte)((stage<<4)|branch));
                var after=LocalPastQuestsRules.Complete(actor,quests.PastQuests,default);
                var flags=after.Gameplay.Quests.Cleared;
                Check.True(flags.ContainsKey(13488)&&flags.ContainsKey(21095),$"missing story {job}/{branch}/{stage}");
                Check.True(LocalQuestsRules.AcceptanceIssue(after,quests.Get(13721)!,quests)==null);
                Check.True(ReferenceEquals(after,LocalPastQuestsRules.Complete(after,quests.PastQuests,default)));
                Check.Equal(actor.Gameplay.Progression,after.Gameplay.Progression);
                if(job is not (9 or 10 or 16)&&!(job==6&&branch==2))continue;
                Check.False(new ushort[]{3423,3424,21096,21137,3410}.Any(flags.ContainsKey));
                var chapter=LocalPastQuestsRules.SkipEpicChapter(actor,quests.PastQuests,12876,13488,default);
                Check.True(chapter.Gameplay.Quests.Cleared.ContainsKey(13488));
                foreach(byte level in new byte[]{51,75,100,110})
                {
                    if(stage==2&&level<75||stage==3&&level<100)continue;
                    var restored=LocalPastQuestsRules.Complete(actor with {Level=level},quests.PastQuests,default);
                    Check.True(restored.Gameplay.Quests.Cleared.ContainsKey(21095));
                    Check.Equal(actor.Gameplay.Progression,restored.Gameplay.Progression);
                    if(job==6)Check.True(restored.Gameplay.Quests.Cleared.ContainsKey(3237));
                    if(level==110)Check.True(restored.Gameplay.Quests.Cleared.ContainsKey(13488));
                    missing++;
                }
            }
        }
        Check.Equal(65,branches);Check.Equal(45,missing);
        foreach(var actor in new[]{Actor(9,0),Actor(10,0),Actor(16,0),Actor(16,1),Actor(16,2),Actor(16,0x11,50)})
            Check.False(LocalPastQuestsRules.Complete(actor,quests.PastQuests,default).Gameplay.Quests.Cleared.ContainsKey(21095));
        var saved=Actor(16,0x12);
        var state=LocalQuestState.Empty with {Cleared=LocalQuestState.Empty.Cleared.Add(12884,2)};
        saved=saved with {Gameplay=saved.Gameplay with {Quests=state}};
        var choices=LocalPastQuestsRules.Complete(saved,quests.PastQuests,default).Gameplay.Quests.Cleared;
        Check.Equal((byte)2,choices[12884]);Check.True(choices.ContainsKey(12885)&&!choices.ContainsKey(12912));
        var active=state with {Active=state.Active.Add(21137,LocalQuestsRules.InitialActive(quests.Get(21137)!))};
        var pending=LocalPastQuestsRules.Complete(saved with {Gameplay=saved.Gameplay with {Quests=active}},quests.PastQuests,default);
        Check.True(pending.Gameplay.Quests.Active.ContainsKey(21137)&&!pending.Gameplay.Quests.Cleared.ContainsKey(21095));
        return Task.CompletedTask;
    }

    private static Task GuideRoutes(string path,string profile)
    {
        using var provider=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);quests.Prepare(new ushort[]{9167,21102,21139});
        var actor=Actor(16,1);
        var assets=new LocalAssetsSnapshot(Guid.NewGuid(),1,actor.Id,actor.Revision,[]);
        void Test(ushort id,LocalQuestDungeonEvent ev,uint left)
        {
            var active=LocalQuestsRules.InitialActive(quests.Get(id)!);
            var state=LocalQuestState.Empty with {Active=LocalQuestState.Empty.Active.Add(id,active)};
            var started=actor with {Gameplay=actor.Gameplay with {Quests=state}};
            var progress=LocalQuestsRules.AdvanceDungeon(started,assets,ev,quests);
            Check.Equal(left,progress.Gameplay.Quests.Active[id].Remaining.Single());
            Check.True(ReferenceEquals(progress,LocalQuestsRules.AdvanceDungeon(progress,assets,ev,quests)));
        }
        var clear=new LocalQuestDungeonEvent("final",100000386,LocalQuestDungeonEventKind.DungeonCleared);
        foreach(int dungeon in new[]{100000386,100000381,100002668})
        {
            Test(9167,clear with {Dungeon=dungeon},0);
            Test(9167,clear with {Dungeon=dungeon,Kind=LocalQuestDungeonEventKind.RoomCleared},1);
        }
        Test(9167,clear with {Dungeon=100000380},1);
        Check.False(LocalQuestsRules.MatchesClearDungeonIndex(quests.Get(9167)! with {Id=9168},100000381));
        foreach(ushort id in new ushort[]{21102,21139})
        {
            var kill=new LocalQuestDungeonEvent("monster",53,LocalQuestDungeonEventKind.MonsterKilled,62110,Difficulty:1);
            Test(id,kill,0);
            Test(id,kill with {Difficulty=0},1);
            Test(id,kill with {MonsterCode=62111},1);
            Test(id,kill with {Dungeon=52},1);
        }
        return Task.CompletedTask;
    }

    private static Task ActualResources()
    {
        string path=Environment.GetEnvironmentVariable("DNF110_PVF_PATH")??@"C:\Games\110CN\110CN\Script.pvf";
        string profile=Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")
            ??@"C:\Games\110CN\analysis-20261123\startup-recovery\resource-material-scan-20261123-192026\Client110Profile.json";
        if(!File.Exists(path)||!File.Exists(profile))return Task.CompletedTask;

        (ushort Id,byte Job)[] branches=
            [(3357,11),(3362,1),(3367,0),(3372,7),(3377,2),(3382,5),(3387,3),
             (3392,8),(3398,4),(3403,14),(3408,6),(3413,12),(3418,13),(6875,15)];
        const ushort previous=3355, next=21095, firstAwakening=3368;
        using var provider=new PvfResourceProvider(path,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog=new LocalQuestCatalog(provider);
        catalog.Prepare(branches.Select(branch=>branch.Id).Concat(new ushort[]{previous,next,firstAwakening}));
        var nextQuest=catalog.Get(next)!;
        Check.True(nextQuest is {UnsupportedReason:null});
        var actor=new LocalCharacter(1,0,"Northmyre",0,110,1,0,new(ImmutableDictionary<string,long>.Empty),
            22,4,657,242,5,0,"SYNTHETIC")
        {
            Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Quests=LocalQuestState.Empty with
                {Cleared=ImmutableDictionary<ushort,byte>.Empty.Add(previous,1)}}
        };
        var index=provider.ReadIndex("quest",1024*1024);
        var assets=new LocalAssetsSnapshot(Guid.NewGuid(),1,actor.Id,actor.Revision,[]);
        foreach(var (id,job) in branches)
        {
            var quest=catalog.Get(id)!;
            Check.True(quest is {UnsupportedReason:null,AwakeningAward:null,AdvancementChain:0}, $"Q{id} must be an ordinary story branch");
            var branch=actor with {Job=job};
            var raw=provider.ReadText(index.Entries[id],1024*1024);
            var unknownRevision=LocalQuestCatalog.Parse(id,raw+"\n",retainUnsupportedEligibility:true,isClient110:true);
            Check.True(LocalQuestsRules.AcceptanceIssue(WithStage(branch,0),quest,catalog) is not null, $"Unawakened Q{id}");
            Check.True(LocalQuestsRules.AcceptanceIssue(WithStage(branch with {Job=16},1),quest,catalog) is not null, $"Wrong job Q{id}");
            Check.True(LocalQuestsRules.AcceptanceIssue(WithStage(branch,2),unknownRevision,catalog) is not null, $"Unknown source Q{id}");

            foreach(byte stage in new byte[]{1,2,3})
            {
                var candidate=WithStage(branch,stage);
                var issue=LocalQuestsRules.AcceptanceIssue(candidate,quest,catalog);
                Check.True(issue is null, $"Q{id} at awakening {stage}: {issue}");
                Check.True(Client110QuestsCommerceModule.BuildAvailableQuestIds(candidate,catalog).Contains(id), $"Q{id} missing from manual");
                Check.True(LocalQuestsRules.AcceptanceIssue(candidate,nextQuest,catalog) is not null);
                var accepted=LocalQuestsRules.Accept(candidate,assets,quest,catalog);
                Check.True(accepted.Gameplay.Quests.Active.ContainsKey(id));
                var completed=LocalQuestsRules.MarkCompleted(accepted,quest);
                Check.Equal(candidate.Gameplay.Progression.GrowType,completed.Gameplay.Progression.GrowType);
                Check.True(LocalQuestsRules.AcceptanceIssue(completed,nextQuest,catalog) is null, $"Q{id} does not open Q{next}");
            }
        }
        var award=catalog.Get(firstAwakening)!;
        Check.True(award is {UnsupportedReason:null,AwakeningAward.Stage:1});
        Check.True(LocalQuestsRules.AcceptanceIssue(WithStage(actor,0),award,catalog) is null);
        foreach(byte stage in new byte[]{1,2,3})
            Check.True(LocalQuestsRules.AcceptanceIssue(WithStage(actor,stage),award,catalog) is not null);
        return Task.CompletedTask;
    }

    private static Task ElvenmereAreaClearFloor()
    {
        var area1 = Quest(13742, [1]);
        Check.Equal(35, Client110ElvenmereQuestRules.RequiredFloor(area1));
        Check.False(Client110ElvenmereQuestRules.SatisfiedByFloor(area1, 34));
        Check.True(Client110ElvenmereQuestRules.SatisfiedByFloor(area1, 35));
        Check.Equal(60, Client110ElvenmereQuestRules.RequiredFloor(Quest(1, [2])));
        Check.Equal(85, Client110ElvenmereQuestRules.RequiredFloor(Quest(1, [3])));
        Check.Equal(100, Client110ElvenmereQuestRules.RequiredFloor(Quest(1, [4])));
        Check.True(Client110ElvenmereQuestRules.RequiredFloor(Quest(1, [0])) is null);
        Check.True(Client110ElvenmereQuestRules.RequiredFloor(area1 with { Client110Verified = false }) is null);
        Check.True(Client110ElvenmereQuestRules.RequiredFloor(area1 with { Data = [1, 0] }) is null);
        return Task.CompletedTask;
    }

    private static LocalQuestDefinition Quest(ushort id, int[] data)
        => new(id, LocalQuestKind.ClientAction, -1, ImmutableArray.CreateRange(data), "quest", 17, 110,
            -1, -1, -1, "side", 0, [], [], [], [], [], [], [], [],
            null, null)
        { Client110Verified = true, ObjectiveType = Client110ElvenmereQuestRules.ObjectiveType };

    private static Task IndependentAwakeningObjectives()
    {
        foreach ((ushort id, int job) in new (ushort, int)[] { (3423, 9), (3424, 10) })
        {
            var quest = new LocalQuestDefinition(id, LocalQuestKind.ClearMap, -1, [100008696], "quest", 50, 110,
                -1, -1, -1, "epic", 0, [[3355]], [], [], [new(job, 0, -1)], [], [], [], [],
                new(job, 0), null) { DestinationDungeons = [7123], Client110Verified = true };
            var room = new LocalDungeonRoom(0, 0, 100008696, []);
            var maze = new LocalDungeonDefinition(7123, 50, 1, 0, 0, room)
                { Rooms = [room], QuestConnections = ImmutableHashSet.Create(id) };
            var run = LocalDungeonState.Empty with { Definition = maze };
            LocalQuestsRules.RequireDungeonObjective(quest, run);
            Check.Throws<InvalidDataException>(() => LocalQuestsRules.RequireDungeonObjective(quest with { Client110Verified = false }, run));
            Check.Throws<InvalidDataException>(() => LocalQuestsRules.RequireDungeonObjective(quest, run with
                { Definition = maze with { QuestConnections = ImmutableHashSet<ushort>.Empty } }));
            Check.Throws<InvalidDataException>(() => LocalQuestsRules.RequireDungeonObjective(quest with { AwakeningAward = new(job == 9 ? 10 : 9, 0) }, run));
        }
        return Task.CompletedTask;
    }
    private static LocalCharacter WithStage(LocalCharacter c,byte stage)
        =>c with {Gameplay=c.Gameplay with {Progression=c.Gameplay.Progression with {GrowType=(byte)((stage<<4)|1)}}};
}
