using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Protocol;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Host;

namespace Serve100.Tests;

internal static partial class LocalDungeonSettlementTests
{
    private sealed class ClearExpCatalog(decimal multiplier=1) : ILocalDungeonClearExperienceCatalog
    {
        public LocalDungeonClearExperienceRate ClearExperience=>new(new('E',64),multiplier);
    }
    private static IEnumerable<(string,Func<Task>)> ClearExperienceRuleCases()
    {
        yield return("Dungeon EXP difficulty story qualification multiplier ordering and invalid PVF refusal",DifficultyStoryRules);
        yield return("Named EXP classification rank boundaries and native settlement rows",NamedRankRules);
        yield return("110CN level acceleration fixed clear requires a proof and rejects ordinary reward mixing",AccelerationProofRules);
        yield return("110CN level acceleration projects fixed clear EXP without free or paid cards",AccelerationProjection);
        yield return("Clear EXP PVF rates rounding limits restrictions and frozen proof",ClearExperienceRules);
    }
    private static IEnumerable<(string,Func<Task>)> ClearExperienceMySqlCases()
    {
        yield return("Named and rank EXP MySQL atomic award rollback frozen replay and lost COMMIT",NamedRankStorage);
        yield return("Named and rank EXP real TCP display matches committed progression and replay",()=>FreeGoldTcp(false,37,true,true));
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
        {
            yield return ("110CN Rotus next-stage C72 C15 C16 checks the actual link and charges only once", () => LinkedStageAdmission(pvf, profile));
            yield return ("110CN level acceleration awakening gates 9582 and 9583 admit real C15 C16 and save one advancement",
                () => AwakeningStageAdmission(pvf, profile));
            yield return ("110CN level acceleration memory coffin gate 100 third awakening admission layer rollback and replay",
                () => MemoryCoffin(pvf, profile));
            yield return ("110CN level acceleration memory coffin cancel and reopen requires manual C16 before charging fatigue",
                () => MemoryCoffin(pvf, profile, manualEntry: true));
        }
        yield return("110CN level acceleration MySQL clear grants once with rollback and cold replay",AccelerationSettlementStorage);
        yield return("Clear EXP MySQL atomic progression rollback cold replay and legacy receipts",ClearExperienceStorage);
        yield return("Clear EXP unknown COMMIT retains one award and permanent receipt",ClearExperienceUnknown);
        yield return("Clear EXP real TCP kill and clear experience agree with committed state",()=>FreeGoldTcp(false,37,true));
    }
    private const string ExperienceParameters="[monster exp bonusrate]\n1\n[dungeon difficulty exp bonusrate]\n1.3 2 2.5 3 4";
    private const string StoryParameters="[story mode]\n[difficulty size]\n1\n[increase exp rate]\n100 30\n[quest list]\n3148\n[/quest list]\n[/story mode]";
    private static Task DifficultyStoryRules()
    {
        var rates=LocalDungeonExperienceCatalog.ParseRates(ExperienceParameters);
        var ordinary=new LocalDungeonDefinition(9,8,0,0,0,new(0,0,1,[]));
        Check.Equal(1.3m,LocalDungeonExperienceCatalog.Multiplier(ordinary,rates));
        Check.True(LocalDungeonCatalog.ParseStoryExperience(StoryParameters,[]) is null);
        Check.True(LocalDungeonCatalog.ParseStoryExperience(StoryParameters,[7982]) is null);
        var story=ordinary with {QuestConnections=[3148],StoryExperience=LocalDungeonCatalog.ParseStoryExperience(StoryParameters,[3148])};
        Check.True(story.StoryExperience!.BonusPercents.SequenceEqual(new uint[]{100}));
        Check.Equal(2.6m,LocalDungeonExperienceCatalog.Multiplier(story,rates));
        Check.Equal(5.2m,LocalDungeonExperienceCatalog.Multiplier(story with {ExperienceMultiplier=2},rates));
        Check.Equal(2m,LocalDungeonExperienceCatalog.Multiplier(ordinary with {Difficulty=1},rates));
        Check.Throws<InvalidDataException>(()=>LocalDungeonExperienceCatalog.Multiplier(ordinary with {Difficulty=5},rates));
        Check.Throws<InvalidDataException>(()=>LocalDungeonExperienceCatalog.Multiplier(story with {Difficulty=1},rates));
        // A runtime definition whose story table does not cover the selected
        // native difficulty must lose the story profile, never throw in combat.
        // Multiplier stays strict; the runtime scope is the only relaxed path.
        var outOfRange=story with {Difficulty=1};
        Check.Throws<InvalidDataException>(()=>LocalDungeonExperienceCatalog.Multiplier(outOfRange,rates));
        var scoped=LocalDungeonExperienceCatalog.ScopeStoryExperience(outOfRange);
        Check.True(scoped.StoryExperience is null);
        Check.Equal(2m,LocalDungeonExperienceCatalog.Multiplier(scoped,rates));
        Check.True(ReferenceEquals(LocalDungeonExperienceCatalog.ScopeStoryExperience(story),story));
        Check.True(LocalDungeonExperienceCatalog.ScopeStoryExperience(ordinary).StoryExperience is null);
        Check.True(LocalDungeonExperienceCatalog.ScopeStoryExperience(
            story with {StoryExperience=new(default(System.Collections.Immutable.ImmutableArray<uint>))}).StoryExperience is null);
        foreach(string invalid in new[]{StoryParameters.Replace("100 30","-1 30"),StoryParameters.Replace("100 30","1.5 30"),
            StoryParameters.Replace("100 30",""),StoryParameters.Replace("[difficulty size]\n1","[difficulty size]\n0")})
            Check.Throws<InvalidDataException>(()=>LocalDungeonCatalog.ParseStoryExperience(invalid,[3148]));
        foreach(string invalid in new[]{"",ExperienceParameters.Replace("1.3","-1"),ExperienceParameters.Replace("1.3","NaN"),
            ExperienceParameters+"\n[monster exp bonusrate]\n1"})
            Check.Throws<InvalidDataException>(()=>LocalDungeonExperienceCatalog.ParseRates(invalid));
        var levels=LocalDungeonExperienceCatalog.Parse("10 256");
        Check.Equal(665U,LocalDungeonExperienceCatalog.Reward(levels,10,10,0,LocalDungeonExperienceCatalog.Multiplier(story,rates)));
        Check.Equal(2660U,LocalDungeonExperienceCatalog.Reward(levels,10,10,3,LocalDungeonExperienceCatalog.Multiplier(story,rates)));
        return Task.CompletedTask;
    }
    internal static IEnumerable<(string,Func<Task>)> ExperienceFullCases()
    {
        yield return("Gran actual PVF story EXP model reaches level11 after the first four mainline dungeons",ActualStoryExperience);
    }
    private static Task ActualStoryExperience()
    {
        using var configuration=EffectiveConfiguration.Load(Program.Root);
        using var resources=new PvfResourceProvider(configuration.PvfPath,configuration.ClientProfilePath);
        var catalog=new LocalDungeonCatalog(resources);var definitions=catalog.PreparedDefinitions();
        var experience=new LocalDungeonExperienceCatalog(resources);experience.Prepare();
        var quests=new LocalQuestCatalog(resources);quests.Prepare(new ushort[]{3054,3145,3146,3147,3148,3149,3157,4873,4875});
        var thresholds=resources.ReadExperienceThresholds(1024*1024);
        ulong total=0;byte level=1;
        foreach(ushort quest in new ushort[]{3145,3146,3147,3148})
        {
            var task=quests.Get(quest)!;Check.True(task.UnsupportedReason is null);Check.True(level>=task.MinimumLevel);
            var definition=definitions.Single(d=>d.QuestConnections.Contains(quest));
            Check.Equal(100U,definition.StoryExperience!.BonusPercents[0]);
            var ordinary=definitions.Single(d=>d.Id==definition.Id&&d.QuestConnections.IsEmpty);
            Check.True(ordinary.StoryExperience is null);
            byte enteredLevel=level;uint[] kills=new uint[4];
            // Resource model only: one pass through generated rooms, no private
            // player data, no saved character or client/UI acceptance claim.
            foreach(var monster in definition.Rooms.SelectMany(r=>r.Monsters).Where(m=>m.BlocksRoom&&!m.Dummy&&m.AiScriptIndex is null))
            {
                uint award=experience.Reward(definition,monster,enteredLevel);
                kills[monster.Type]+=award;Add(award);
            }
            Add(LocalDungeonClearExperienceRules.Award([..kills],experience.ClearExperience,total));
            Add(quests.ExperienceReward(task,level));
            if(quest==3145)Add(quests.ExperienceReward(quests.Get(4873)!,level));
            if(quest==3148)Add(quests.ExperienceReward(quests.Get(4875)!,level));
        }
        Check.True(level>=quests.Get(3149)!.MinimumLevel,$"Story progression stopped at level{level}, EXP={total}");
        Check.True(total>=80875);
        return Task.CompletedTask;
        void Add(uint amount){total+=amount;while(level<100&&total>=(ulong)thresholds[level-1])level++;}
    }
    private static Task ClearExperienceRules()
    {
        var rate=LocalDungeonExperienceCatalog.ParseClearExperience("[clear exp bonusrate]\n1.25\n[monster exp bonusrate]\n1");
        Check.Equal(1.25m,rate.Multiplier);
        Check.Equal(126U,LocalDungeonClearExperienceRules.Award([20,0,0,81],rate,0));
        Check.Equal(3U,LocalDungeonClearExperienceRules.Award([20,0,0,81],rate,ulong.MaxValue-3));
        Check.Equal(uint.MaxValue,LocalDungeonClearExperienceRules.Award([uint.MaxValue,uint.MaxValue,0,0],rate,0));
        Check.Equal(0U,LocalDungeonClearExperienceRules.Award([0,0,0,0],rate,0));
        Check.Equal(0U,LocalDungeonClearExperienceRules.Award([20,0,0,80],rate with {Multiplier=0},0));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Award([20,0,0,80],null!,0));
        foreach(string source in new[]{"","[clear exp bonusrate]\n-1","[clear exp bonusrate]\nNaN",
            "[clear exp bonusrate]\n1 2","[clear exp bonusrate]\n1\n[clear exp bonusrate]\n2"})
            Check.Throws<InvalidDataException>(()=>LocalDungeonExperienceCatalog.ParseClearExperience(source));
        return Task.CompletedTask;
    }
    private static LocalDungeonSettlementExecutor ClearExecutor(Fixture f,ILocalAssetsStore? store=null,decimal rate=1)
        =>new(f.Store,store??f.Store,new FoundationExecutor(),clearExperience:new ClearExpCatalog(rate),
            progression:new LocalGameplayRulesTests.ProgressionCatalog());
    private static async Task<LocalDungeonSettlementOutcome> ClearPlay(Fixture f,LocalDungeonSettlementExecutor? executor=null)
        =>(LocalDungeonSettlementOutcome)f.Apply(await (executor??ClearExecutor(f)).ExecuteAsync(Play(),f.Context,default)).Outcome!;
    private static async Task<Fixture> ClearFixture(string name)
    {
        var f=await Seed(name);
        try
        {
            await Kill(f,402);await Kill(f,403);await Execute(f,Boss());return f;
        }
        catch
        {
            await f.DisposeAsync();
            throw;
        }
    }
    private static async Task ClearExperienceStorage()
    {
        await using var f=await ClearFixture("clear-exp");var before=f.Account.Selected!;
        Check.Equal(100UL,before.Gameplay.Progression.Experience);Check.Equal((byte)2,before.Level);
        await Sql(f,"CREATE TRIGGER clear_exp_fail BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='clear EXP rollback'");
        Check.Equal(LocalDungeonSettlementStatus.PersistenceFailure,(await ClearPlay(f)).Result);
        Check.Equal(before,f.Account.Selected!);
        var cold=await f.ColdStoreAsync();
        var saved=await cold.ReadLocalEntryAsync(f.Account.OwnerGuid,f.Account.Epoch,default);
        Check.Equal(100UL,saved.Selected!.Gameplay.Progression.Experience);
        Check.True(!(await cold.ReadAssetsAsync(saved,default)).Receipts.ContainsKey(LocalDungeonSettlementRules.ResultKey(f.Run)));
        await Sql(f,"DROP TRIGGER clear_exp_fail");
        var result=await ClearPlay(f);Check.Equal(LocalDungeonSettlementStatus.Completed,result.Result);
        Check.Equal(100U,result.Receipt!.ClearExperienceAward);Check.Equal(200UL,f.Account.Selected!.Gameplay.Progression.Experience);
        Check.Equal((byte)3,f.Account.Selected.Level);Check.Equal((ushort)(before.Gameplay.Progression.Sp+6),f.Account.Selected.Gameplay.Progression.Sp);
        Check.Equal(1003,f.Account.Selected.Stats.Values["hp_max"]);
        f.Account=await cold.ReadLocalEntryAsync(f.Account.OwnerGuid,f.Account.Epoch,default);f.Assets=await cold.ReadAssetsAsync(f.Account,default);
        long revision=f.Account.Selected!.Revision;
        Check.Equal(LocalDungeonSettlementStatus.ResultReplay,(await ClearPlay(f,ClearExecutor(f,rate:9))).Result);
        Check.Equal(revision,f.Account.Selected.Revision);Check.Equal(200UL,f.Account.Selected.Gameplay.Progression.Experience);
        var entry=LocalDungeonSettlementRules.ReadEntry(f.Account,f.Assets,f.Run);
        var proof=result.Receipt.ClearExperience!;
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(result.Receipt with {ClearExperience=proof with {After=201}},f.Run));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(result.Receipt with {ClearExperience=null},f.Run));
        Check.Equal(100U,LocalDungeonSettlementRules.ReadResult(f.Assets,f.Run,entry).ClearExperienceAward);
        foreach(int restriction in new[]{0,1,2})
        {
            await using var restricted=await Seed("clear-exp-restricted");
            restricted.Run=restricted.Run with {Definition=restricted.Run.Definition! with
                {DisableExperience=restriction==0,DisableClearReward=restriction==1,UsesOrdinaryRewards=restriction!=2}};
            await Kill(restricted,402);await Kill(restricted,403);await Execute(restricted,Boss());
            ulong experience=restricted.Account.Selected!.Gameplay.Progression.Experience;
            var denied=await ClearPlay(restricted);Check.Equal(LocalDungeonSettlementStatus.Completed,denied.Result);
            Check.Equal(0U,denied.Receipt!.ClearExperienceAward);Check.Equal(experience,restricted.Account.Selected.Gameplay.Progression.Experience);
        }
        await using var legacy=await ClearFixture("clear-exp-legacy");await Execute(legacy,Play());
        Check.Equal(LocalDungeonSettlementStatus.ResultReplay,(await ClearPlay(legacy)).Result);
        Check.Equal(100UL,legacy.Account.Selected!.Gameplay.Progression.Experience);
    }
    private static LocalDungeonDefinition AccelerationDefinition(LocalDungeonDefinition source)
        =>source with {Client110LevelAccelerationExperience=5066,DisableClearReward=true,DisableExperience=true,
            UsesOrdinaryMonsterDrops=false,UsesOrdinaryRewards=false};

    private static Task AccelerationProofRules()
    {
        var definition=AccelerationDefinition(new(9501,1,0,0,0,new(0,0,901,[])){ResourceHash=new('B',64)});
        var run=LocalDungeonState.Empty with {Definition=definition,RewardLevel=1};
        var empty=new LocalDungeonSettlementReceiptResult(100,23,[0,0,0,0]);
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(empty,run));
        var normal=run with {Definition=definition with {Client110LevelAccelerationExperience=0}};
        LocalDungeonClearExperienceRules.Validate(empty,normal);
        var proof=new LocalLevelAccelerationClearProof(definition.ResourceHash,1,5066,7,5073);
        var valid=empty with {ClearExperienceAward=5066,LevelAcceleration=proof};
        LocalDungeonClearExperienceRules.Validate(valid,run);
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid,normal));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid with {MonsterExperienceTotals=[0,0,0,1]},run));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid with {RankExperienceAward=1},run));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid with {BlackDiamondClearExperienceAward=1},run));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid with {LevelAcceleration=proof with {After=5072}},run));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid,run with {Definition=definition with {ResourceHash=new('C',64)}}));
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(valid,run with {Definition=definition with {Client110LevelAccelerationExperience=5067}}));
        Check.Equal(3u,LocalDungeonClearExperienceRules.LevelAccelerationAward(run,ulong.MaxValue-3));
        Check.Equal(1400000000u,LocalDungeonClearExperienceRules.LevelAccelerationAward(run with {RewardLevel=106,
            Definition=definition with {Id=100003426,MinimumLevel=105,Client110LevelAccelerationExperience=1400000000}},0));
        foreach(byte level in new byte[]{0,110})
            Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.LevelAccelerationAward(run with {RewardLevel=level},0));
        return Task.CompletedTask;
    }

    private static async Task AccelerationProjection()
    {
        await using var session=new GameSession(64,new FoundationExecutor());
        var hero=TownRouteCatalogTests.Character(5);
        var account=new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount,session.Id,1,LocalEntryPhase.Selected,[hero],hero);
        var definition=AccelerationDefinition(new(9501,1,0,0,0,new(0,0,901,[])));
        var run=new LocalDungeonState(session.Id,1,hero.Id,LocalDungeonPhase.Ready,2,[9501],definition)
            {RewardLevel=1,RunId=Guid.NewGuid(),DungeonCleared=true};
        var frames=new List<WirePacket>();
        var context=new RouteContext(session,(raw,_)=>
        {
            frames.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        },(_,_)=>ValueTask.CompletedTask){Client110Bridge=true};
        var receipt=new LocalDungeonSettlementReceiptResult(100,23,[0,0,0,0],5066);
        var outcome=new LocalDungeonSettlementOutcome(LocalDungeonSettlementStatus.Completed,account,run,null,Receipt:receipt);
        await Client110DungeonModule.ProjectSettlementAsync(new(TransportKind.Game,PacketDirection.ClientToServer,1,46,1,false,[],[]),
            Play(),outcome,context,null,default);
        Check.True(frames.Select(p=>p.Opcode).SequenceEqual(new ushort[]{34,37,35,36}));
        var body=frames[2].Body;
        Check.Equal(277,body.Length);
        Check.Equal(5066u,BinaryPrimitives.ReadUInt32LittleEndian(body));
        Check.True(body.AsSpan(4,101).IndexOfAnyExcept((byte)0)<0);
        Check.True(body.AsSpan(159,28).IndexOfAnyExcept((byte)0)<0);
        frames.Clear();
        var replay = outcome with { Result = LocalDungeonSettlementStatus.ResultReplay, RepeatedPlayResult = true };
        await Client110DungeonModule.ProjectSettlementAsync(new(TransportKind.Game,PacketDirection.ClientToServer,1,46,2,false,[],[]),
            Play(),replay,context,null,default);
        Check.Equal(0,frames.Count);
        await Client110DungeonModule.ProjectSettlementAsync(new(TransportKind.Game,PacketDirection.ClientToServer,1,46,3,false,[],[]),
            Play(),replay with { RepeatedPlayResult = false },context,null,default);
        Check.True(frames.Select(p=>p.Opcode).SequenceEqual(new ushort[]{34,37,35,36}));
    }

    private static async Task LinkedStageAdmission(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var catalog = new LocalDungeonCatalog(provider, quests);
        var source = catalog.PreparedDefinitions().Single(x => x.Id == 9511);
        await using var f = await Seed("rotus-link", dungeonId: 9511);
        // Keep the PVF link. Use the settlement fixture's two actors and 100 EXP per level.
        var room = f.Run.Room!;
        f.Run = f.Run with { Gate = 4, Definition = source with { Start = room, Rooms = [], BossX = 0, BossY = 0,
            MinimumLevel = 1, Client110LevelAccelerationExperience = 2700 } };
        // The shared fixture uses a historical day. Keep this admission on the same fatigue day.
        var original = f.Account.Selected!;
        var today = original with { Gameplay = original.Gameplay with
            { Progression = original.Gameplay.Progression with { FatigueDay = LocalProgressionRules.DayKey(DateTimeOffset.UtcNow) } } };
        using (var write = await f.Store.PrepareGameplayChangeAsync(f.Account, f.Assets, today, f.Assets, default))
        { write.Commit(); f.Account = write.ProposedAccount; f.Assets = write.ProposedAssets; }
        var character = f.Account.Selected!;
        var gate = character with { Town = 40, Area = 4, X = 593, Y = 372, Revision = character.Revision + 1 };
        using (var write = await f.Store.PrepareSaveAsync(f.Account, f.Account with { Selected = gate, Characters = [gate] }, false, default))
        { write.Commit(); f.Account = write.Proposed; }
        f.Assets = await f.Store.ReadAssetsAsync(f.Account, default);
        await Kill(f, 402);
        await Kill(f, 403);
        Check.Equal(LocalDungeonSettlementStatus.Entered, (await Execute(f, Boss())).Result);
        Check.Equal(LocalDungeonSettlementStatus.Completed, (await ClearPlay(f)).Result);
        Check.True(f.Account.Selected is { Level: 28 });
        var account = f.Account;
        var roster = new Client110AccelerationRoster(account.Account, account.OwnerGuid, account.Epoch, [character.Id]);
        var owner = new LocalDungeonSettlementExecutor(f.Store, f.Store, new LocalRevivalExecutor(f.Store,
            new LocalDungeonExecutor(f.Store, towns, catalog, new FoundationExecutor(), f.Store, quests)));
        CommandContext Context(Client110AccelerationRoster? designation)
        {
            var context = f.Context;
            return designation is null ? context : context with { Snapshot = context.Snapshot with
                { Modules = context.Snapshot.Modules!.Add(typeof(Client110AccelerationRoster), designation) } };
        }
        async Task<LocalDungeonSettlementOutcome> Leave(byte action)
        {
            var command = new LocalDungeonSettlementExitCommand(action, 0, [action, 0, 1]);
            return (LocalDungeonSettlementOutcome)f.Apply(await owner.ExecuteAsync(command, Context(roster), default)).Outcome!;
        }
        Check.Equal(LocalDungeonSettlementStatus.ChoicePreview, (await Leave(2)).Result);
        Check.Equal(LocalDungeonSettlementStatus.Exited, (await Leave(1)).Result);
        Check.Equal(LocalDungeonSettlementStatus.ExitReplay, (await Leave(1)).Result);
        Check.True(f.Run.Phase == LocalDungeonPhase.Idle && f.Settlement is { ExitDungeon: 9511, ExitOption: 0, ExitGate: 4 });
        // C16 observed on the 110CN next-stage path.
        var request = RequestParser.Enter(Convert.FromHexString("282500000200000000FFFF00000000000000000000"));
        var enter = new LocalDungeonEnterCommand(request.Dungeon, Client110DungeonModule.SupportedOptions110(request), request.QuestHint)
            { Difficulty = request.Difficulty, ChallengeStage = request.Field5 };
        var select = new LocalDungeonSelectCommand(LocalDungeonPackets.ReadSelector([0x28, 0x25, 0, 0])) { Client110Native = true };
        async Task Admit(SessionCommand command, Client110AccelerationRoster? designation, LocalDungeonStatus expected)
        {
            var result = (LocalDungeonOutcome)f.Apply(await owner.ExecuteAsync(command, Context(designation), default)).Outcome!;
            Check.True(result.Result == expected, $"Expected {expected}, got {result.Result} ({result.Reason})");
        }
        await Admit(enter, roster, LocalDungeonStatus.Rejected);
        await Admit(select, roster, LocalDungeonStatus.SelectorOpened);
        var valid = f.Settlement!;
        var fatigue = f.Account.Selected!.Gameplay.Progression.Fatigue;
        await Admit(enter, null, LocalDungeonStatus.Rejected);
        await Admit(enter, roster with { Epoch = roster.Epoch + 1 }, LocalDungeonStatus.Rejected);
        await Admit(enter with { Dungeon = 9513 }, roster, LocalDungeonStatus.Rejected);
        await Admit(enter with { Difficulty = 1 }, roster, LocalDungeonStatus.Rejected);
        f.Settlement = valid with { ExitGate = 3 };
        await Admit(enter, roster, LocalDungeonStatus.Rejected);
        f.Settlement = valid;
        Check.Equal(fatigue, f.Account.Selected!.Gameplay.Progression.Fatigue);
        await Admit(enter, roster, LocalDungeonStatus.EntryStarted);
        var secondRun = f.Run.RunId;
        Check.True(secondRun != valid.RunId && f.Run.Definition is { Id: 9512, Start.MapId: 312411 });
        await Admit(enter, roster, LocalDungeonStatus.EntryReplay);
        Check.Equal(secondRun, f.Run.RunId);
        var cold = await f.ColdStoreAsync();
        var saved = (await cold.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default)).Selected!;
        Check.Equal((ushort)(fatigue - 2), saved.Gameplay.Progression.Fatigue);
        Check.Equal(account.Selected!.Gameplay.Progression.Experience, saved.Gameplay.Progression.Experience);
    }

    private static async Task AccelerationSettlementStorage()
    {
        await using var f=await Seed("acceleration-exp",dungeonId:9501);
        f.Run=f.Run with {Definition=AccelerationDefinition(f.Run.Definition!)};
        await Kill(f,402);await Kill(f,403);await Execute(f,Boss());
        var before=f.Account.Selected!;
        Check.Equal(0UL,before.Gameplay.Progression.Experience);
        long gold=f.Assets.Gold;
        await Sql(f,"CREATE TRIGGER accel_exp_fail BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback'");
        Check.Equal(LocalDungeonSettlementStatus.PersistenceFailure,(await ClearPlay(f)).Result);
        Check.Equal(before,f.Account.Selected!);
        await Sql(f,"DROP TRIGGER accel_exp_fail");
        var result=await ClearPlay(f,ClearExecutor(f,rate:9));
        Check.Equal(LocalDungeonSettlementStatus.Completed,result.Result);
        var receipt=result.Receipt!;
        Check.Equal(5066U,receipt.ClearExperienceAward);
        Check.True(receipt is {RankExperienceAward:0,BlackDiamondClearExperienceAward:0,FreeCardReward:null,
            PaidCardReward:null,SpecialReward:null,CompletionReward:null});
        Check.Equal(gold,f.Assets.Gold);
        var cold=await f.ColdStoreAsync();
        f.Account=await cold.ReadLocalEntryAsync(f.Account.OwnerGuid,f.Account.Epoch,default);
        f.Assets=await cold.ReadAssetsAsync(f.Account,default);
        var saved=f.Account.Selected!;
        Check.Equal(5066UL,saved.Gameplay.Progression.Experience);
        Check.Equal((byte)51,saved.Level); // The fixture crosses one threshold every 100 EXP.
        Check.Equal(1051,saved.Stats.Values["hp_max"]);
        Check.Equal((ushort)(before.Gameplay.Progression.Sp+2650),saved.Gameplay.Progression.Sp);
        Check.Equal(LocalDungeonSettlementStatus.ResultReplay,(await ClearPlay(f)).Result);
        Check.Equal(saved.Revision,f.Account.Selected!.Revision);
        Check.Equal(5066UL,f.Account.Selected.Gameplay.Progression.Experience);
        Check.Throws<InvalidDataException>(()=>LocalDungeonClearExperienceRules.Validate(receipt with {ClearExperienceAward=5067},f.Run));
    }

    private static async Task ClearExperienceUnknown()
    {
        await using var f=await ClearFixture("clear-exp-unknown");var cause=new IOException("Synthetic lost clear EXP COMMIT response");
        var effect=await ClearExecutor(f,new UnknownStore(f.Store,cause)).ExecuteAsync(Play(),f.Context,default);
        using(var prepared=effect.Prepared!)
        {try{prepared.Commit();throw new InvalidDataException("Expected unknown COMMIT");}catch(IOException actual){Check.True(ReferenceEquals(cause,actual));}}
        var cold=await f.ColdStoreAsync();f.Account=await cold.ReadLocalEntryAsync(f.Account.OwnerGuid,f.Account.Epoch,default);
        f.Assets=await cold.ReadAssetsAsync(f.Account,default);
        Check.Equal(200UL,f.Account.Selected!.Gameplay.Progression.Experience);
        Check.Equal(100U,LocalDungeonSettlementRules.ReadResult(f.Assets,f.Run,LocalDungeonSettlementRules.ReadEntry(f.Account,f.Assets,f.Run)).ClearExperienceAward);
        Check.Equal(LocalDungeonSettlementStatus.ResultReplay,(await ClearPlay(f)).Result);
        Check.Equal(200UL,f.Account.Selected.Gameplay.Progression.Experience);
    }
}
