using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110FixedAwakeningTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return("110CN fixed first awakening marker and free ranks enforce profession branch stage and character level",MarkerAndEligibility);
        yield return("110CN missed first awakening requires a selected eligible event character and a current town roster",MissedFirstEligibility);
        yield return("110CN fixed first awakening recovery preserves both page balances shortcuts ordinary skills and duel state",PagesAndBalances);
        yield return("110CN fixed first awakening prepared rollback and entry recovery commit before N19 then survive reconnect",StorageAndEntry);
        yield return("110CN creator passive awakening restores zero SP ranks without granting paid skills or bypassing quests",CreatorPassive);
        if(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DNF110_PVF_PATH"))
            &&!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")))
        {
            yield return("110CN actual PVF fixed first awakening job0 level95 grow23 skill85 recovers rank10 without third awakening quests",ActualResources);
            yield return("110CN actual PVF creator passive awakening recovers ticket pages and preserves duel and contract limits",CreatorTicketPages);
            yield return("110CN actual PVF priest ticket sweep completes the scroll before third awakening for all seven tickets",PriestTicketSweep);
            yield return("110CN actual PVF priest ticket recovery restores contract and duel pages without a second refund",PriestTicketPages);
            yield return("110CN actual PVF priest ticket recovery rejects unrelated and incomplete histories",PriestTicketGuards);
            yield return("110CN actual PVF priest ticket 490033795 restores second awakening 238 and refunds 240 once on entry",()=>PriestTicketEntry(false));
            if(!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("S9A1_MYSQL_TEST_CONFIG")))
                yield return("110CN actual PVF priest ticket MySQL entry commits 238 and its exact SP refund only once",()=>PriestTicketEntry(true));
        }
    }

    private static readonly DateTimeOffset Now=new(2026,12,8,10,0,0,TimeSpan.Zero);
    private const string FixedSkill="""
        [type]
        `[active]`
        [fixed level skill]
        [required level]
        50
        [required level range]
        5
        [maximum level]
        30
        [growtype maximum level]
        0 0 0 30 0 0
        [skill fitness growtype]
        3
        [skill fitness second growtype]
        1
        [purchase cost]
        0
        """;

    private sealed class Skills:ILocalSkillCatalog
    {
        public LocalSkillDefinition First {get;}=LocalSkillCatalog.Parse(85,FixedSkill);
        private readonly LocalSkillDefinition _ordinary=new(19,true,1,0,[20],[],[],[],[],[10],[],0,"SYNTHETIC");
        public LocalSkillDefinition? Get(byte job,ushort id)=>job==0?id switch{85=>First,19=>_ordinary,_=>null}:null;
        public ImmutableArray<LocalLearnedSkill> Initial(byte job)=>[];
        public ImmutableArray<LocalSkillDefinition> AutomaticAwakeningSkills(byte job)=>job==0?[First]:[];
    }
    private static LocalGameplayProfile Profile()=>LocalGameplayProfile.Empty with
    {
        Initialized=true,Skills=[new(19,2,2),new(85,1,7)],
        Progression=LocalProgressionState.Empty with {GrowType=0x23,Sp=99,Tp=7,Hp=100,Mp=80},
        SkillStyles=new(0,new([new(19,3,3),new(85,2,8)],17,8)),
        DuelSkills=new([new(19,1,4),new(85,1,9)],31,9)
    };
    private static LocalCharacter Character(LocalGameplayProfile profile)=>TownRouteCatalogTests.Character(95) with
        {Id=22,Job=0,Gameplay=profile};
    private static LocalAccountSnapshot Account(LocalGameplayProfile profile,bool contract=false)
    {
        var character=Character(profile);
        return LocalAccountSnapshot.Empty(Guid.NewGuid()) with {Epoch=1,Selected=character,Characters=[character],
            Phase=LocalEntryPhase.TownReady,Premium=LocalAccountPremium.Empty with
            {SkillMasterExpiresAt=contract?Now.AddHours(1).ToUnixTimeSeconds():0}};
    }
    private static byte Rank(LocalGameplayProfile profile)=>profile.Skills.Single(row=>row.Id==85).Level;

    private static Task MissedFirstEligibility()
    {
        var profile=LocalGameplayProfile.Empty with
        {
            Initialized=true,Progression=LocalProgressionState.Empty with {GrowType=4}
        };
        var account=Account(profile) with {Phase=LocalEntryPhase.Selected};
        var asura=account.Selected! with {Level=56};
        var roster=new Client110AccelerationRoster(account.Account,account.OwnerGuid,account.Epoch,[asura.Id]);
        bool Eligible(LocalCharacter? selected,Client110AccelerationRoster? members,
            LocalChannelKind? channel=LocalChannelKind.Town,LocalEntryPhase phase=LocalEntryPhase.Selected)
        {
            var state=account with {Selected=selected,Characters=[selected??asura],Phase=phase};
            var modules=ImmutableDictionary<Type,IModuleState>.Empty.Add(typeof(LocalAccountSnapshot),state);
            if(members is not null)modules=modules.Add(typeof(Client110AccelerationRoster),members);
            if(channel is {} kind)modules=modules.Add(typeof(LocalChannelState),new LocalChannelState(kind));
            return Client110AccelerationAwakening.MissedFirst(new SessionSnapshot(true,0,null,modules),state);
        }

        foreach(byte level in new byte[]{51,56,109})
            Check.True(Eligible(asura with {Level=level},roster),$"Missed first at level {level}");
        Check.True(Eligible(asura,roster,null));
        foreach(byte level in new byte[]{50,110})
            Check.True(!Eligible(asura with {Level=level},roster),$"Ineligible level {level}");
        foreach(byte grow in new byte[]{0,0x14,0x24,0x34})
            Check.True(!Eligible(asura with {Gameplay=profile with
                {Progression=profile.Progression with {GrowType=grow}}},roster),$"Ineligible growth {grow}");
        Check.True(!Eligible(asura with {Gameplay=profile with {Initialized=false}},roster));
        var tutorial=new LocalTutorialProgress(1,"SYNTHETIC",new(1,0,100,100,0));
        Check.True(!Eligible(asura with {Gameplay=profile with {Tutorial=tutorial}},roster));
        Check.True(Eligible(asura with {Gameplay=profile with {Tutorial=tutorial with {Completed=true}}},roster));

        Check.True(!Eligible(null,roster));
        Check.True(!Eligible(asura,null));
        Check.True(!Eligible(asura,roster with {CharacterIds=[]}));
        Check.True(!Eligible(asura,roster with {CharacterIds=[23]}));
        Check.True(!Eligible(asura,roster with {Account="other"}));
        Check.True(!Eligible(asura,roster with {Owner=Guid.NewGuid()}));
        Check.True(!Eligible(asura,roster with {Epoch=account.Epoch+1}));
        foreach(var kind in Enum.GetValues<LocalChannelKind>().Where(k=>k!=LocalChannelKind.Town))
            Check.True(!Eligible(asura,roster,kind),$"Ineligible channel {kind}");
        foreach(var phase in Enum.GetValues<LocalEntryPhase>().Where(p=>p!=LocalEntryPhase.Selected))
            Check.True(!Eligible(asura,roster,phase:phase),$"Ineligible phase {phase}");
        return Task.CompletedTask;
    }

    private static Task MarkerAndEligibility()
    {
        var catalog=new Skills();var fixedSkill=catalog.First;var profile=Profile();
        Check.True(fixedSkill.FixedLevel);Check.True(!fixedSkill.Purchasable&&!fixedSkill.OrdinarySp&&!fixedSkill.UsesTp);
        Check.Equal((byte)10,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,95,profile));
        Check.Equal((byte)10,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,95,profile,true));
        Check.Equal((byte)1,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,50,profile));
        Check.Equal((byte)0,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,49,profile));
        foreach(byte grow in new byte[]{0x03,0x21,0x22,0x24,0x25})
            Check.Equal((byte)0,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,95,profile with
                {Progression=profile.Progression with {GrowType=grow}}));
        Check.Equal((byte)10,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,95,profile with
            {Progression=profile.Progression with {GrowType=0x13}}));
        Check.Equal((byte)0,LocalAutomaticAwakeningRules.FreeLevel(fixedSkill,95,profile with {Initialized=false}));
        var nonfixed=LocalSkillCatalog.Parse(85,FixedSkill.Replace("[fixed level skill]\n","",StringComparison.Ordinal));
        Check.True(!nonfixed.FixedLevel&&nonfixed.OrdinarySp);
        foreach(var unavailable in new[]{nonfixed,fixedSkill with {Active=false},fixedSkill with {FixedLevel=false},
            fixedSkill with {OrdinarySp=true},fixedSkill with {GuildSkill=true},fixedSkill with {ExpertSkill=true},
            fixedSkill with {SecondFitness=[1,2]},fixedSkill with {Costs=[1]},
            fixedSkill with {ThirdAwakeningRequirements=ImmutableDictionary<int,bool>.Empty.Add(1,true).Add(2,false)}})
            Check.Equal((byte)0,LocalAutomaticAwakeningRules.FreeLevel(unavailable,95,profile));
        Check.True(ReferenceEquals(profile,LocalAutomaticAwakeningRules.RestorePage(1,95,profile,catalog)));
        Check.True(profile.Quests.Cleared.IsEmpty); // No third-awakening quest grants this first awakening.
        return Task.CompletedTask;
    }

    private static Task PagesAndBalances()
    {
        var catalog=new Skills();var original=Profile();var account=Account(original,true);
        var restored=LocalAutomaticAwakeningRules.Recover(account,catalog,Now);
        AssertPages(original,restored);
        var character=account.Selected! with {Gameplay=restored};
        LocalAutomaticAwakeningRules.ValidatePlan(account,character,new(Now),catalog);
        Check.Throws<InvalidDataException>(()=>LocalAutomaticAwakeningRules.ValidatePlan(account,character with
            {Gameplay=restored with {Progression=restored.Progression with {Sp=100}}},new(Now),catalog));
        Check.True(ReferenceEquals(restored,LocalAutomaticAwakeningRules.Recover(account with {Selected=character},catalog,Now)));
        var withoutContract=LocalAutomaticAwakeningRules.Recover(Account(original),catalog,Now);
        AssertPages(original,withoutContract);
        Check.Equal((byte)10,Rank(withoutContract));
        return Task.CompletedTask;
    }

    private static void AssertPages(LocalGameplayProfile original,LocalGameplayProfile actual)
    {
        Check.Equal(original.Progression,actual.Progression);Check.Equal(JsonSerializer.Serialize(original.Quests),JsonSerializer.Serialize(actual.Quests));
        Check.Equal(original.CommandLocks,actual.CommandLocks);Check.Equal(original.SkillStyles!.Active,actual.SkillStyles!.Active);
        Check.Equal((byte)10,Rank(actual));Check.Equal((ushort)7,actual.Skills.Single(row=>row.Id==85).Slot);
        Check.Equal((byte)10,actual.SkillStyles.Other.Skills.Single(row=>row.Id==85).Level);
        Check.Equal((ushort)8,actual.SkillStyles.Other.Skills.Single(row=>row.Id==85).Slot);
        Check.Equal((byte)10,actual.DuelSkills!.Skills.Single(row=>row.Id==85).Level);
        Check.Equal((ushort)9,actual.DuelSkills.Skills.Single(row=>row.Id==85).Slot);
        Check.Equal(original.SkillStyles.Other.Sp,actual.SkillStyles.Other.Sp);Check.Equal(original.SkillStyles.Other.Tp,actual.SkillStyles.Other.Tp);
        Check.Equal(original.DuelSkills!.Sp,actual.DuelSkills.Sp);Check.Equal(original.DuelSkills.Tp,actual.DuelSkills.Tp);
        Check.Equal(original.Skills.Single(row=>row.Id==19),actual.Skills.Single(row=>row.Id==19));
        Check.Equal(original.SkillStyles.Other.Skills.Single(row=>row.Id==19),actual.SkillStyles.Other.Skills.Single(row=>row.Id==19));
        Check.Equal(original.DuelSkills.Skills.Single(row=>row.Id==19),actual.DuelSkills.Skills.Single(row=>row.Id==19));
    }

    private sealed record Bootstrap(LocalAccountSnapshot Account,LocalAssetsSnapshot Assets):SessionCommand;
    private sealed record InitialState(LocalAccountSnapshot Account,LocalAssetsSnapshot Assets):IModuleOutcome
    {
        public string Status=>"SyntheticOnly";
        public ImmutableArray<IModuleState> StateChanges=>[Account,Assets];
    }
    private sealed class ProjectionTail:ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
        {
            if(command is Bootstrap boot)return ValueTask.FromResult(new CommandEffect("SyntheticBootstrap",new InitialState(boot.Account,boot.Assets)));
            var account=context.Snapshot.Get<LocalAccountSnapshot>()!;var assets=context.Snapshot.Get<LocalAssetsSnapshot>()!;
            if(command is LocalAssetsReadCommand)return ValueTask.FromResult(new CommandEffect("SyntheticAssetsRead",
                new LocalAssetsOutcome(LocalAssetsStatus.Projected,account,assets)));
            if(command is LocalMailAlarmCommand)return ValueTask.FromResult(new CommandEffect("SyntheticEmptyMailbox"));
            throw new InvalidOperationException("Unexpected fixed-awakening projection command: "+command.GetType().Name);
        }
    }
    private static async Task StorageAndEntry()
    {
        await using var fixture=await QuestCinematicTests.Fixture.Create("fixed-first-awakening");
        var original=Profile();var catalog=new Skills();
        using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=fixture.File,Pooling=false}.ToString()))
        {
            db.Open();using var seed=db.CreateCommand();seed.CommandText="UPDATE local_entry_characters SET level=95,gameplay_json=@profile WHERE id=@id";
            seed.Parameters.AddWithValue("@profile",JsonSerializer.Serialize(original));seed.Parameters.AddWithValue("@id",fixture.Account.Selected!.Id);
            Check.Equal(1,seed.ExecuteNonQuery());
        }
        await fixture.Reconnect(Guid.NewGuid());
        var executor=new LocalSkillsExecutor(fixture.AssetsStore,catalog,new LocalGameplayRulesTests.ProgressionCatalog(),new ProjectionTail(),()=>Now);
        string before=await fixture.ReadFactsAsync();
        var discarded=await executor.ExecuteAsync(new LocalAutomaticAwakeningRecoverCommand(),fixture.Context(),default);
        Check.True(discarded.Prepared is not null);using(discarded.Prepared!){}
        Check.Equal(before,await fixture.ReadFactsAsync());Check.Equal((byte)1,Rank(fixture.Account.Selected!.Gameplay));
        fixture.Sql("CREATE TRIGGER fail_fixed_awake BEFORE UPDATE OF gameplay_json ON local_entry_characters BEGIN SELECT RAISE(ABORT,'synthetic fixed awakening rollback'); END;");
        try
        {
            var failed=await executor.ExecuteAsync(new LocalAutomaticAwakeningRecoverCommand(),fixture.Context(),default);
            Check.True(failed.Prepared is null);var outcome=(LocalGameplayOutcome)failed.Outcome!;
            Check.Equal(LocalGameplayStatus.PersistenceFailure,outcome.Result);Check.True(outcome.StateChanges.IsEmpty);
            Check.Equal(before,await fixture.ReadFactsAsync());
        }
        finally{fixture.Sql("DROP TRIGGER fail_fixed_awake");}

        await using var session=new GameSession(16,executor);
        await fixture.Reconnect(session.Id);await session.SubmitAsync(new Bootstrap(fixture.Account,fixture.Assets));
        var frames=new List<WirePacket>();
        var context=new RouteContext(session,(bytes,_)=>
        {frames.Add(PacketCodec.Decode(bytes,TransportKind.Game,PacketDirection.ServerToClient));return ValueTask.CompletedTask;},
            (_,_)=>ValueTask.CompletedTask){Client110Bridge=true,SkillCatalog=catalog};
        var packet=new WirePacket(TransportKind.Game,PacketDirection.ClientToServer,1,120,55,false,[],[]);
        var prior=fixture.Account with {Phase=LocalEntryPhase.Selected};
        await Client110AssetsSkillsModule.ProjectEntryAsync(prior,packet,context,new("LocalEntryTownLoading"),default);
        fixture.Account=session.Snapshot.Get<LocalAccountSnapshot>()!;fixture.Assets=session.Snapshot.Get<LocalAssetsSnapshot>()!;
        AssertPages(original,fixture.Account.Selected!.Gameplay);
        var notice=frames.Single(frame=>frame.Class==0&&frame.Opcode==19);Check.Equal((ushort)55,notice.Sequence);
        // Independent native protobuf vector: SP/TP, then ordinary19 and fixed85 on each page.
        Check.Bytes(Convert.FromHexString("2E00000008131214086310071A060802101318021A0608071055180A1214081110081A060803101318031A0608081055180A"),notice.Body);
        string saved=await fixture.ReadFactsAsync();
        await Client110AssetsSkillsModule.ProjectEntryAsync(prior,packet,context,new("LocalEntryTownLoading"),default);
        Check.Equal(1,frames.Count(frame=>frame.Class==0&&frame.Opcode==19));Check.Equal(saved,await fixture.ReadFactsAsync());
        await fixture.Reconnect(Guid.NewGuid());AssertPages(original,fixture.Account.Selected!.Gameplay);
    }

    private static LocalGameplayProfile TicketHistory(uint ticket)=>LocalGameplayProfile.Empty with
    {
        Initialized=true,Progression=LocalProgressionState.Empty with {GrowType=0x31,Sp=570,Tp=4,Hp=100,Mp=80},
        Quests=LocalQuestState.Empty with {Cleared=new ushort[]{12301,6420,6421,6422,6423}.ToImmutableDictionary(id=>id,_=>(byte)1)},
        QuestTicketCooldowns=ImmutableDictionary<uint,long>.Empty.Add(ticket,Now.AddDays(-1).ToUnixTimeMilliseconds())
    };
    private static LocalAccountSnapshot PriestAccount(LocalGameplayProfile profile,bool contract=false)
    {
        var c=Character(profile) with {Level=110,Job=4};
        return Account(profile,contract) with {Selected=c,Characters=[c]};
    }
    private static PvfResourceProvider Resources110()=>new(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
        Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!,budgetPolicy:ResourceBudgetPolicy.Client110);

    private sealed class CreatorSkills : ILocalSkillCatalog
    {
        private readonly LocalSkillDefinition _space=new(262,false,85,5,[50],[0,0,0,0,0,0],[],[2],
            [40,40,40,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],[150,100],[],0,"SYNTHETIC")
            {QuestDiscount=new(6413,[150,100])};
        private readonly LocalSkillDefinition _paid=new(274,false,75,3,[50],[0,0,0,0,0,0],[],[2],
            [40,40,40,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],[80],[],0,"SYNTHETIC")
            {QuestDiscount=new(6413,[35])};
        public LocalSkillDefinition? Get(byte job,ushort id)=>job==10?id switch{262=>_space,274=>_paid,_=>null}:null;
        public ImmutableArray<LocalLearnedSkill> Initial(byte job)=>[];
        public ImmutableArray<LocalSkillDefinition> AutomaticAwakeningSkills(byte job)=>job==10?[_space,_paid]:[];
    }

    private static Task CreatorPassive()
    {
        var skills=new CreatorSkills();
        var before=LocalGameplayProfile.Empty with
        {
            Initialized=true,Progression=LocalProgressionState.Empty with {GrowType=0x20,Sp=99,Tp=7,Hp=100,Mp=80}
        };
        // Event advancement does not itself complete the scroll quest.
        var advanced=LocalSkillsRules.Advance(10,100,before,0x30,skills);
        Check.True(advanced.Skills.IsEmpty);
        var eligible=advanced with {Quests=advanced.Quests with {Cleared=advanced.Quests.Cleared.Add(6413,1)}};
        var fresh=LocalAutomaticAwakeningRules.RestorePage(10,110,eligible,skills);
        Check.Equal(new LocalLearnedSkill(262,6,102),fresh.Skills.Single());
        Check.Equal(eligible.Progression,fresh.Progression);
        Check.True(ReferenceEquals(fresh,LocalAutomaticAwakeningRules.RestorePage(10,110,fresh,skills)));
        var old=advanced with {Skills=[new(262,2,105),new(274,1,102)]};
        var recovered=LocalSkillsRules.ApplyQuestEffects(10,110,old,old with {Quests=eligible.Quests},
            [new(10,262,true,false),new(10,274,true,false)],skills,true);
        Check.Equal(new LocalLearnedSkill(262,7,105),recovered.Skills.Single(s=>s.Id==262));
        Check.Equal(new LocalLearnedSkill(274,1,102),recovered.Skills.Single(s=>s.Id==274));
        Check.Equal((ushort)(99+150+100+35),recovered.Progression.Sp);
        return Task.CompletedTask;
    }

    private static Task CreatorTicketPages()
    {
        using var resources=Resources110();
        var skills=new LocalSkillCatalog(resources);skills.Prepare([10]);
        Check.True(skills.AutomaticAwakeningSkills(10).Any(s=>s is {Id:262,Active:false}));
        var history=TicketHistory(490033795);
        var profile=history with
        {
            Progression=history.Progression with {GrowType=0x30},
            SkillStyles=new(0,new([new(262,2,105)],80,10)),DuelSkills=new([],11,3)
        };
        var creator=Character(profile) with {Level=110,Job=10};
        var account=Account(profile,true) with {Selected=creator,Characters=[creator]};
        var saved=LocalAutomaticAwakeningRules.Recover(account,skills,Now);
        Check.True(saved.Quests.Cleared[6413]==1&&saved.Quests.Cleared[12313]==1);
        Check.True(saved.Skills.Single(s=>s.Id==262) is {Level:7,Slot: >=102});
        Check.Equal(new LocalLearnedSkill(262,7,105),saved.SkillStyles!.Other.Skills.Single(s=>s.Id==262));
        Check.True(saved.DuelSkills!.Skills.Single(s=>s.Id==262) is {Level:6,Slot: >=102});
        Check.Equal(profile.Progression,saved.Progression);
        var next=creator with {Gameplay=saved};
        LocalAutomaticAwakeningRules.ValidatePlan(account,next,new(Now),skills);
        Check.True(ReferenceEquals(saved,LocalAutomaticAwakeningRules.Recover(account with {Selected=next,Characters=[next]},skills,Now)));
        return Task.CompletedTask;
    }

    private static Task PriestTicketSweep()
    {
        using var resources=Resources110();
        var skills=new LocalSkillCatalog(resources);skills.Prepare([4]);
        // Skill 240 starts at one free rank. Only paid ranks receive the 35 SP discount.
        Check.Equal((byte)1,skills.AdvancementGrants(4,110,0x21).Single(row=>row.Id==240).Level);
        Check.Equal((byte)1,skills.AdvancementGrants(4,110,0x31).Single(row=>row.Id==240).Level);
        var quests=new LocalQuestCatalog(resources);quests.Prepare([12301,12313,6413,6420,6421,6422,6423]);
        var stackables=resources.ReadIndex("stackable",resources.BudgetPolicy.MaxListBytes);
        var start=TicketHistory(490033795);
        var profile=start with
        {
            QuestTicketCooldowns=ImmutableDictionary<uint,long>.Empty,
            Quests=LocalQuestState.Empty with {Cleared=ImmutableDictionary<ushort,byte>.Empty.Add(12301,1)},
            Progression=start.Progression with {GrowType=0x21},Skills=[new(240,3,7)]
        };
        foreach(uint id in QuestTicketResourceTests.PerfectTicketIds)
        {
            string path=stackables.Entries[id];
            var ticket=LocalQuestTicketResources.Parse(id,resources.ReadText(path,resources.BudgetPolicy.MaxScriptBytes),
                resources.Probe(path).Sha256,true);
            Check.True(ticket is {VerifiedPerfectAll110:true,NativeAction:101,ActionPacket:false,UnsupportedReason:null});
            var plan=LocalQuestTicketRules.Complete(PriestAccount(profile).Selected!,ticket,quests.TicketQuests,skills);
            var saved=plan.Character.Gameplay;
            Check.True(saved.Quests.Cleared.ContainsKey(12313)&&saved.Quests.Cleared.ContainsKey(6413));
            Check.Equal((byte)0x31,saved.Progression.GrowType);
            Check.Equal((byte)6,saved.Skills.Single(s=>s.Id==238).Level);
            Check.Equal((ushort)(570+2*35),saved.Progression.Sp);Check.True(plan.FunctionalItems.IsEmpty);
        }
        return Task.CompletedTask;
    }

    private static Task PriestTicketPages()
    {
        using var resources=Resources110();
        var skills=new LocalSkillCatalog(resources);skills.Prepare([4]);
        foreach(uint id in QuestTicketResourceTests.PerfectTicketIds)
        {
            var profile=TicketHistory(id) with
            {
                Skills=[new(240,21,7)],SkillStyles=new(0,new([new(238,2,5)],80,10)),DuelSkills=new([new(240,2,7)],11,3)
            };
            var saved=LocalAutomaticAwakeningRules.Recover(PriestAccount(profile,true),skills,Now);
            Check.Equal((byte)7,saved.Skills.Single(row=>row.Id==238).Level);
            Check.Equal(profile.Skills.Single(),saved.Skills.Single(row=>row.Id==240));
            Check.Equal((ushort)(570+20*35),saved.Progression.Sp);
            Check.Equal(new LocalLearnedSkill(238,7,5),saved.SkillStyles!.Other.Skills.Single(row=>row.Id==238));
            Check.Equal((ushort)380,saved.SkillStyles.Other.Sp);
            Check.Equal((byte)6,saved.DuelSkills!.Skills.Single(row=>row.Id==238).Level);
            Check.Equal((ushort)(11+35),saved.DuelSkills.Sp);
            Check.True(saved.Skills.All(s=>s.Id is not (245 or 249 or 254 or 300)));
            Check.True(ReferenceEquals(saved,LocalAutomaticAwakeningRules.Recover(PriestAccount(saved,true),skills,Now)));
        }
        return Task.CompletedTask;
    }
    private static Task PriestTicketGuards()
    {
        using var resources=Resources110();
        var skills=new LocalSkillCatalog(resources);skills.Prepare([4]);
        var profile=TicketHistory(490033795);var q=profile.Quests;
        void Unchanged(LocalGameplayProfile input,byte level=110)
        {
            var account=PriestAccount(input);var character=account.Selected! with {Level=level};
            var kept=LocalAutomaticAwakeningRules.Recover(account with {Selected=character,Characters=[character]},skills,Now);
            Check.True(ReferenceEquals(input.Quests,kept.Quests)&&input.Progression==kept.Progression);
            Check.True(kept.Skills.All(row=>row.Id!=238));
        }
        Unchanged(TicketHistory(490710142));
        Unchanged(TicketHistory(490017395));
        Unchanged(profile with {QuestTicketCooldowns=ImmutableDictionary<uint,long>.Empty});
        Unchanged(profile,109);
        Unchanged(profile with {Progression=profile.Progression with {GrowType=0x21}});
        foreach(ushort id in q.Cleared.Keys)Unchanged(profile with {Quests=q with {Cleared=q.Cleared.Remove(id)}});
        foreach(ushort id in new ushort[]{12313,6413})
            Unchanged(profile with {Quests=q with {Active=q.Active.Add(id,new("SYNTHETIC",[1],ImmutableHashSet<string>.Empty))}});
        return Task.CompletedTask;
    }

    private static async Task PriestTicketEntry(bool mysql)
    {
        using var provider=Resources110();
        var catalog=new LocalSkillCatalog(provider);catalog.Prepare([4]);
        await using var fixture=mysql?await QuestCinematicTests.Fixture.CreateMySql(job:4)
            :await QuestCinematicTests.Fixture.Create("priest-ticket",job:4);
        var priest=fixture.Account.Selected!;
        var history=TicketHistory(490033795);
        var original=priest.Gameplay with
        {
            Skills=[new(240,3,102)],Progression=priest.Gameplay.Progression with {GrowType=0x31,Sp=99},
            Quests=history.Quests,QuestTicketCooldowns=history.QuestTicketCooldowns
        };
        await fixture.Save(priest with {Level=110,Gameplay=original});
        var executor=new LocalSkillsExecutor(fixture.AssetsStore,catalog,fixture.Progression,new ProjectionTail(),()=>Now);
        string before=await fixture.ReadFactsAsync();
        var pending=await executor.ExecuteAsync(new LocalAutomaticAwakeningRecoverCommand(),fixture.Context(),default);
        Check.True(pending.Prepared is not null);pending.Prepared!.Dispose();
        Check.Equal(before,await fixture.ReadFactsAsync());

        await using var session=new GameSession(16,executor);
        await fixture.Reconnect(session.Id);
        var assets=fixture.Assets;
        await session.SubmitAsync(new Bootstrap(fixture.Account,assets));
        var frames=new List<WirePacket>();
        var context=new RouteContext(session,(bytes,_)=>
        {frames.Add(PacketCodec.Decode(bytes,TransportKind.Game,PacketDirection.ServerToClient));return ValueTask.CompletedTask;},
            (_,_)=>ValueTask.CompletedTask){Client110Bridge=true,SkillCatalog=catalog};
        var packet=new WirePacket(TransportKind.Game,PacketDirection.ClientToServer,1,120,55,false,[],[]);
        await Client110AssetsSkillsModule.ProjectEntryAsync(fixture.Account with {Phase=LocalEntryPhase.Selected},
            packet,context,new("LocalEntryTownLoading"),default);
        var saved=session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay;
        Check.Equal((ushort)(99+2*35),saved.Progression.Sp);
        Check.Equal(original.Skills.Single(),saved.Skills.Single(row=>row.Id==240));
        var learned=saved.Skills.Single(row=>row.Id==238);
        Check.Equal((byte)6,learned.Level);
        var notice=frames.Single(frame=>frame.Class==0&&frame.Opcode==19);
        Check.True(notice.Body.AsSpan().IndexOf(new byte[]{8,checked((byte)learned.Slot),16,0xee,1,24,6})>=0);

        await fixture.Reconnect(Guid.NewGuid());
        var cold=fixture.Account.Selected!.Gameplay;
        Check.True(LocalItemRules.SameProfile(saved,cold)&&LocalItemRules.SameAssets(assets,fixture.Assets));
        Check.True(cold.Quests.Cleared[12313]==1&&cold.Quests.Cleared[6413]==1&&cold.Mailbox.Mails.IsEmpty);
        string committed=await fixture.ReadFactsAsync();
        var retry=await executor.ExecuteAsync(new LocalAutomaticAwakeningRecoverCommand(),fixture.Context(),default);
        Check.True(retry.Prepared is null&&retry.Outcome is LocalGameplayOutcome {Result:LocalGameplayStatus.Unchanged});
        Check.Equal(committed,await fixture.ReadFactsAsync());
    }

    private static Task ActualResources()
    {
        using var provider=new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog=new LocalSkillCatalog(provider);catalog.Prepare([0]);
        var skill=catalog.Get(0,85)!;Check.True(skill.FixedLevel&&!skill.OrdinarySp);
        Check.True(catalog.AutomaticAwakeningSkills(0).Any(row=>row.Id==85));
        var profile=Profile() with {Skills=[new(19,2,2)],SkillStyles=null,DuelSkills=null};
        var account=Account(profile);Check.Equal((ushort)22,account.Selected!.Id);Check.Equal((byte)0,account.Selected.Job);
        Check.Equal((byte)95,account.Selected.Level);Check.Equal((byte)0x23,profile.Progression.GrowType);
        Check.True(!profile.Quests.Cleared.ContainsKey(6413)&&!profile.Quests.Cleared.ContainsKey(6423));
        var restored=LocalAutomaticAwakeningRules.Recover(account,catalog,Now);
        Check.Equal((byte)10,Rank(restored));Check.Equal(profile.Progression,restored.Progression);Check.Equal(profile.Quests,restored.Quests);
        Check.Equal(profile.Skills.Single(),restored.Skills.Single(row=>row.Id==19));
        return Task.CompletedTask;
    }
}
