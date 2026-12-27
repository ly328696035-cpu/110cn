using System.Collections.Immutable;
using System.Reflection;
using MySqlConnector;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
namespace Serve100.Tests;
internal static partial class MySqlRaidTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} pvf)
        {
            yield return("110CN A02 Prey and Fiendwar settlement evidence and protections",()=>PreyAndFiendwar(pvf));
            yield return("110CN A02 special conditions distinguish leaders, clear, kill, entry, death, coin and chaos",SpecialRaidConditions);
            yield return("110CN A02 MySQL special conditions Siroco Q8729-Q8733 committed roles and skips",()=>SpecialRaidClaims(pvf,6));
            yield return("110CN A02 MySQL special conditions Ozma Q7028 Q7029 Q7031 Q7033 Q12435 both phases",()=>SpecialRaidClaims(pvf,7));
            foreach(byte type in new byte[]{0,1,2,3})
                yield return($"110CN A02 MySQL source raid {type} admission, phases and title claims",()=>Client110ExpiryTestScope.Run(true,()=>SourceRaidClaims(pvf,type)));
            yield return("110CN A02 MySQL quest9165 needs the matching item use including after upgrade",()=>Client110Action(pvf,9165));
            yield return("110CN A02 MySQL quest9165 validates use before in-dungeon hand-in",()=>Client110Action(pvf,9165,dungeon:true));
            yield return("110CN A02 MySQL quest8728 requires thirty Siroco normal or hard final settlements",()=>Client110Action(pvf,8728));
            yield return("110CN A02 MySQL quest7030 requires thirty normal Ozma final settlements",()=>Client110Action(pvf,7030));
            yield return("110CN A02 MySQL quest16001 needs five eligible Siroco settlements per phase",()=>Client110Action(pvf,16001));
        }
        yield return("Siroco quest8746 MySQL Loading accept and durable two-stage settlements daily claim",SirocoQuest);
        yield return("110CN B05 MySQL Ozma auction C1901 spends a pending refund before rebidding",()=>BiddingBridge110(BridgeCase.Rebid));
        yield return("110CN B05 MySQL Ozma auction one town frame claims refund and dividend",()=>BiddingBridge110(BridgeCase.Town));
        yield return("110CN B05 MySQL Ozma auction selection change and SQL rollback preserve credits",()=>BiddingBridge110(BridgeCase.Rollback));
        yield return("110CN B05 MySQL Ozma auction wallet capacity retains only the unpaid dividend",()=>BiddingBridge110(BridgeCase.Capacity));
        yield return("MySQL raid bidding escrow refunds settlement and permanent claim are one atomic transaction",BiddingEscrow);
        yield return("MySQL raid bidding uncertain bid resolves original intention and survives writer restart",BiddingUnknown);
        yield return("MySQL raid bidding frozen lots and final all-member completion commit together",BiddingAtomicCreation);
        yield return("MySQL raid bidding requires two qualified real members under either explicit dividend policy",BiddingMinimumMembers);
        yield return("MySQL raid commits four and sixteen members once with durable replay",Admission);
        yield return("MySQL raid cancellation abandonment and late SQL failure roll back all member costs and ledgers",Rollback);
        yield return("MySQL raid uncertain COMMIT retains original and historical facts survive owner takeover",UnknownCommit);
        yield return("110CN B05 MySQL Siroco personal phase rewards survive subparty owner change",()=>SubpartyRewards(false));
        yield return("110CN B05 MySQL Ozma personal cumulative rewards survive subparty owner change",()=>SubpartyRewards(true));
        yield return("MySQL 110CN hard Siroco weekly mission commits with final entitlement and survives replay",HardSirocoWeekly);
        yield return("MySQL raid all-member completion rollback and exact offline claim preserve allocated UID receipts",CompletionAndClaim);
        yield return("MySQL Ozma film legacy frozen raid manifest replays and claims through its bound source without redrawing",OzmaFilmLegacyClaims);
        yield return("MySQL raid startup recovery binds actual writer generation and opens gate only after complete proofs",()=>Recovery(false));
        yield return("MySQL raid startup recovery preserves the weekly retry ticket",()=>Recovery(true));
        yield return("MySQL raid incomplete permanent admission receipts keep startup gate closed",BrokenRecovery);
        yield return("MySQL raid account entry quotas include alternate characters and exact reset boundary",AccountQuota);
        yield return("MySQL raid concurrent offline completions serialize shared account and character weekly currency caps",CurrencyConcurrency);
        yield return("MySQL raid completion uncertain COMMIT resolves exact frozen entitlements without reroll",UnknownCompletion);
        yield return("MySQL raid pending entitlement SQL pages stay bounded and retain current owner fence",PendingPages);
        yield return("MySQL unlimited raid repeats paid completions with full rewards beyond daily weekly and currency quotas",UnlimitedCompletions);
        yield return("MySQL unlimited raid keeps unresolved attempts costs rollback and unique retry receipts",UnlimitedBoundaries);
        yield return("MySQL unlimited raid preserves legacy canonical policies admission proofs and reward entitlements",UnlimitedLegacy);
        yield return("MySQL unlimited raid currency grants remain whole after original account and character caps",UnlimitedCurrency);
        yield return("MySQL unlimited raid catalog change rejects active legacy policy before settlement writes",UnlimitedLegacyActive);
    }
    internal sealed class RewardCatalog(StageProgram program):ILocalRaidSourceRewardCatalog
    {
        internal static LocalItemTemplate RewardTemplate(uint id)=>Fixture.Ticket with {TemplateId=id};
        public LocalRaidRewardSource Get(byte type)=>new(type,program.Source,new('E',64),
            new("synthetic explicit policy","synthetic source evidence",1,2,6,DayOfWeek.Saturday,true,false),
            [new(0,1,LocalRaidRewardCountScope.Cumulative,[],[],
                [new("synthetic normal",LocalRaidRewardAudience.EveryEligibleMember,[new(0,"squad_item",-1,1,999,[],"synthetic")])],"synthetic evidence")],null)
            {Retry=new(501,1)};
        public LocalRaidRewardSource Get(byte type,LocalRaidMode mode)
        {
            if (mode == LocalRaidMode.Normal) return Get(type);
            if (mode != LocalRaidMode.Hard || mode != program.Mode || program.Stages.Length != 2)
                throw new InvalidDataException("Synthetic raid mode mismatch");
            var source = Get(type);
            // Hard Siroco checks two clears per phase, independently of previous phases.
            var phase = source.Phases[0] with { MinimumClears=2, CountScope=LocalRaidRewardCountScope.CurrentPhase };
            return source with { Mode=mode, Phases=[phase, phase with { StageIndex=1 }] };
        }
        public LocalGiftBoxDefinition GetBooster(uint id)=>new(RewardTemplate(id),-1,[])
        {RandomUse=true,RandomPools=[new(1,[new(1,new(502,2,RewardTemplate(502))),new(1,new(503,3,RewardTemplate(503)))])]};
    }
    private static async Task<LocalRaidSharedRuntime> CommittedRewardRuntime(Fixture f,bool clear=true)
    {
        LocalRaidSharedAdmissionReceipt receipt;using(var admitted=await f.Store.PrepareSharedRaidAdmissionAsync(f.Request,default))
        {receipt=admitted.Receipt;admitted.Commit();}
        var r=f.Request;var image=r.InitializationImage;
        var stage=new StageExecutionState(image.Scope,2,10,clear,ImmutableDictionary<int,int>.Empty,
            ImmutableDictionary<StageDungeonId,StageDungeonState>.Empty,ImmutableDictionary<StageTimerKey,StagePendingTimer>.Empty,[],0);
        var reservation=new LocalRaidSharedRuntimeReservation(Guid.NewGuid(),Guid.NewGuid(),r.Raid,r.Parties,r.Lobby,r.Program,image,
            stage with {Cleared=false},image.Mechanics);
        var counts=LocalRaidSharedParticipation.Empty with {PhaseClears=ImmutableDictionary<byte,ImmutableDictionary<ushort,uint>>.Empty
            .Add(0,r.Members.ToImmutableDictionary(m=>m.Identity.Uid,_=>1u))};
        var runtime=new LocalRaidSharedRuntime(r.Raid.RaidId,1,2,LocalRaidSharedRuntimePhase.Ended,reservation,stage,image.Mechanics,
            new(image.TimestampFrequency,image.ClockTick,image.ActivatedAtUtc,image.OwnerSeed),receipt,
            ImmutableDictionary<Guid,LocalRaidSharedRun>.Empty,[],[new(1,LocalRaidSharedRuntimeEventKind.Activation,null,null,null,[])],2)
            {Participation=counts};
        return clear?runtime with {CompletedPhases=ImmutableDictionary<byte,LocalRaidSharedPhaseCompletion>.Empty
            .Add(0,new(stage,counts,2,new('A',64),image.ActivatedAtUtc.AddMinutes(1)))}:runtime;
    }
    private sealed class Idle:ICommandExecutor
    {public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)=>ValueTask.FromResult(new CommandEffect("Idle"));}
    private sealed class Fixture:IAsyncDisposable
    {
        public required MySqlStateStore Store;public required MySqlTestDatabase Database;public required LocalRaidSharedAdmissionRequest Request;
        public required MySqlWriteLease Lease;public required ILocalRaidSourceRewardCatalog Rewards;
        private readonly List<GameSession> _sessions=[];
        public static LocalItemTemplate Ticket=>new(501,LocalItemKind.Stackable,57,104,ushort.MaxValue,100,0,1,1,new('C',64));
        public static async Task<Fixture> Create(int count,Func<StageProgram,ILocalRaidSourceRewardCatalog>? rewardFactory=null,bool weeklyTicket=false,bool twoStages=false,
            Client110ChnWeeklyMissionCatalogData? weekly=null,byte? client110Raid=null,SourceRoster? roster=null,ICommandExecutor? executor=null)
        {
            var started=weeklyTicket||roster is not null?DateTimeOffset.UtcNow:new DateTimeOffset(2026,11,13,0,0,0,TimeSpan.Zero);
            var database=await MySqlTestDatabase.CreateAsync();
            var lease=await MySqlLocalEntryTests.Activate(database);var store=new MySqlStateStore(lease);
            if(weekly is not null)store.BindClient110PartyEvents(null,null,weekly);
            var members=ImmutableArray.CreateBuilder<LocalRaidSharedAdmissionMember>();var sessions=new List<GameSession>();
            bool ozma=client110Raid==7;
            byte level=client110Raid.HasValue?(byte)110:(byte)100;
            var lobby=ozma
                ?new LocalRaidLobbyDefinition(7,76,100,12829,new(98,1,800,200,5),new(98,2,900,260,5),767,768,1,12,true,false,new('D',64)){MaximumParties=3,NormalEntryCosts=[new(501,1)]}
                :new LocalRaidLobbyDefinition(6,67,95,8935,new(83,1,820,200,5),new(83,2,900,260,5),767,768,1,16,false,false,new('D',64)){MaximumParties=8,NormalEntryCosts=[new(501,1)]};
            if(roster is not null)lobby=roster.Lobby;
            for(int index=1;index<=count;index++)
            {
                var session=new GameSession(8,executor??new Idle());sessions.Add(session);LocalAccountSnapshot account;
                using(var login=await store.PrepareLoginAsync(session.Id,"cloud:"+index,default)){login.Commit();account=login.Proposed;}
                using(var list=await store.PrepareSaveAsync(account,account with {Phase=LocalEntryPhase.CharacterList},false,default)){list.Commit();account=list.Proposed;}
                var profile=new LocalGameplayProfile([],new(0,0,0,1,156,156,0,100,100),LocalQuestState.Empty with {Cleared=LocalQuestState.Empty.Cleared.Add(lobby.RequiredQuest,1)},true);
                var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("inventory_limit",100000).Add("hp_max",100).Add("mp_max",100));
                using(var create=await store.PrepareCreateAsync(account,"JOINT"+(char)('A'+index),new(2,stats,new('A',64)){Gameplay=profile},1,default)){create.Commit();account=create.Proposed;}
                await MySqlCounterTests.ExecuteAsync(database.Factory,$"UPDATE local_entry_characters SET level={level} WHERE id={account.Characters[0].Id}",default);
                account=await store.ReadLocalEntryAsync(session.Id,account.Epoch,default);
                using(var select=await store.PrepareSaveAsync(account,account with {Phase=LocalEntryPhase.TownReady,Selected=account.Characters[0]},false,default)){select.Commit();account=select.Proposed;}
                var assets=await store.ReadAssetsAsync(account,default);
                var ticket=weeklyTicket?LocalGiftBoxRules.Grant(Ticket with {PvfGiftItem=true,WeeklyDeletionDay=6},3,started):new LocalAssetGrant(Ticket,3,new(0,0));
                var grant=roster is null?LocalAssetsRules.PlanGrant(account,assets,ticket)
                    :LocalAssetsRules.PlanGrant(account,assets,Enumerable.Repeat(LocalGiftBoxRules.Grant(roster.Ticket,1,started),roster.Attempts).ToArray());
                using(var write=await store.PrepareGameplayChangeAsync(account,assets,account.Selected!,grant,default)){write.Commit();account=write.ProposedAccount;assets=write.ProposedAssets;}
                if(weekly is not null)
                {
                    var selection=Client110ChnWeeklyMissionRules.Plan(new(1,Client110ChnWeeklyMissionOperation.SelectMissions,
                        Category:5,MissionIds:[26,36,34,35]),account,assets,Client110ChnWeeklyMissionState.Empty,weekly,null,started).Plan!;
                    using var write=await store.PrepareClient110ChnWeeklyMissionAsync(account,assets,selection,default);
                    write.Commit();account=write.ProposedAccount;assets=write.ProposedAssets;
                }
                var identity=new LocalPlayerIdentity(session,account.Account,session.Id,account.Epoch,account.Selected!.Id,1,lobby.ChannelType,lobby.ChannelType,1);
                var kind=roster?.Kind??(ozma?LocalChannelKind.Ozma:LocalChannelKind.Siroco);
                members.Add(new(identity,account,assets,new(kind,true,lobby.WaitingPoint){SelectionGeneration=1,RelaxedClient110Admission=client110Raid.HasValue}));
            }
            var inputs=members.ToImmutable();Guid raidId=Guid.NewGuid();
            var raid=new LocalSharedRaid(raidId,1,lobby.ChannelType,lobby.ChannelType,lobby.RaidType,LocalRaidPhase.Recruiting,[65],7,lobby.SourceHash,10,inputs[0].Identity,
                inputs.Select((member,index)=>new LocalSharedRaidMember(member.Identity,member.ExpectedAccount.Selected!.Name,2,1,level,(byte)(index/4+1),0,Guid.Empty,member.BeforeAssets.Revision)).ToImmutableArray());
            var parties=inputs.Chunk(4).Select((group,ordinal)=>new LocalSharedRaidParty(Guid.NewGuid(),(ushort)(ordinal+1),raidId,lobby.ChannelType,(byte)(ordinal+1),group[0].Identity,group.Select((member,index)=>new LocalSharedRaidPartyMember(member.Identity,(byte)index)).ToImmutableArray(),[80,97,114,116,121,32,58,32,49],uint.MaxValue,5,lobby.SourceHash,10)).ToImmutableArray();
            if(lobby.RaidType==3)
            {
                parties=[];
                raid=raid with {Members=raid.Members.Select((row,i)=>row with {PreySlotCode=checked((byte)(row.GroupNumber*10+i%4+1))}).ToImmutableArray()};
            }
            var at=new StageSourceSpan("synthetic.etc",1,2,new('E',64));var hp=new StageSymbol(2,"fixture HP");
            var dungeon=new StageDungeonDefinition(new(101),null,new(hp,9999),StageDungeonState.Open,1,null,null,null,null,at);
            var stage=new StageDefinition(0,"synthetic",new("fixture.img",0),null,[dungeon],[],[],[],[],[],[],at);
            var source=new StageResourceIdentity("synthetic.etc",new('1',64),new('2',64),"synthetic.etc.symbol",new('3',64),new('4',64)){Archive=new(new('5',64),12345)};
            var program=roster?.Program??new StageProgram(lobby.RaidType,source,ImmutableDictionary<string,StageSymbol>.Empty.Add(hp.Name,hp),new(twoStages?2:1,[1800,1200],null,300,3,[0,0,0,0],null,lobby.MaximumMembers,lobby.MaximumParties,1,[lobby.WaitingPoint.Town,lobby.WaitingPoint.Area],300,[]),new(null,[],[],[],[],[]),twoStages?[stage,stage with {WireIndex=1,Name="second"}]:[stage],[]);
            if(weekly is { HardSirocoEnabled:true })
            {
                raid=raid with {Mode=LocalRaidMode.Hard};
                lobby=lobby with {HardEntryCosts=lobby.NormalEntryCosts};
                program=program with {Mode=LocalRaidMode.Hard,ModeEntryCosts=lobby.HardEntryCosts};
            }
            var rewards=rewardFactory?.Invoke(program)??new RewardCatalog(program);store.BindRaidRewardCatalog(rewards);
            await store.RecoverSharedRaidAttemptsAsync(default);
            var scope=new StageExecutionScope(Guid.NewGuid(),1,raidId,lobby.RaidType,0,1,StageRuntimeKernel.SourceIdentity(program));
            var image=LocalRaidInitialization.Prepare(program,scope,inputs.Select(member=>member.Identity.Uid).ToImmutableArray(),Guid.NewGuid(),0,started,1,123).Image;
            var fixture=new Fixture{Store=store,Database=database,Lease=lease,Rewards=rewards,Request=new(raid,parties,lobby,program,image,inputs)};fixture._sessions.AddRange(sessions);return fixture;
        }
        public void Sql(string sql){using var db=Database.Factory.OpenAsync(default).GetAwaiter().GetResult();using var c=db.CreateCommand();c.CommandText=sql;c.ExecuteNonQuery();}
        public long Scalar(string sql){using var db=Database.Factory.OpenAsync(default).GetAwaiter().GetResult();using var c=db.CreateCommand();c.CommandText=sql;return Convert.ToInt64(c.ExecuteScalar());}
        public async Task AssertUnchanged()
        {
            foreach(var member in Request.Members)
            {var account=await Store.ReadLocalEntryAsync(member.Identity.OwnerGuid,member.Identity.Epoch,default);Check.Equal(member.ExpectedAccount.Selected!.Revision,account.Selected!.Revision);Check.True(LocalItemRules.SameAssets(member.BeforeAssets,await Store.ReadAssetsAsync(account,default)));}
        }
        public async ValueTask DisposeAsync(){try{foreach(var session in _sessions)await session.DisposeAsync();}finally{await Lease.DisposeAsync();await Database.DisposeAsync();}}
    }
}
