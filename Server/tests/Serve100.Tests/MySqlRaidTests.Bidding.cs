using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class MySqlRaidTests
{
    private sealed class BiddingClock:TimeProvider
    {public DateTimeOffset Now;public override DateTimeOffset GetUtcNow()=>Now;}
    private sealed class BiddingCatalog(StageProgram program):ILocalRaidBiddingSourceCatalog
    {
        public LocalRaidBiddingSource? Get(byte type,byte stage)
        {
            var prize=new LocalRaidBiddingPrize(901,1,100,Fixture.Ticket with {TemplateId=901,PvfGiftItem=true},new('C',64));
            return new(type,stage,new('B',64),program.Source.RuleEntrySha256,new(5,30,15,15,15,100,1.05m,10000),
                ImmutableDictionary<int,ImmutableArray<LocalRaidBiddingCountWeight>>.Empty.Add(0,[new(1,1)]),
                ImmutableDictionary<int,ImmutableArray<LocalRaidBiddingRoot>>.Empty.Add(0,[new(900,1,[new(1,prize)])]));
        }
    }
    private static async Task<(LocalRaidBiddingCreation Creation,MySqlStateStore Store,BiddingClock Clock)> BiddingSetup(Fixture f)
    {
        var runtime=await CommittedRewardRuntime(f);LocalRaidRewardCompletion completion;
        using(var completed=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default))
        {completion=completed.Completion;completed.Commit();}
        var clock=new BiddingClock{Now=completion.CompletedAt};var store=new MySqlStateStore(f.Lease,clock);
        store.BindRaidRewardCatalog(f.Rewards);store.BindRaidBiddingCatalog(new BiddingCatalog(f.Request.Program),LocalRaidBiddingDividendPolicy.ExcludeBuyer);
        return(new(runtime,completion,LocalRaidBiddingDividendPolicy.ExcludeBuyer),store,clock);
    }
    private static async Task<(LocalAccountSnapshot Account,LocalAssetsSnapshot Assets)> BiddingMember(Fixture f,MySqlStateStore store,int index)
    {
        var member=f.Request.Members[index];var account=await store.ReadLocalEntryAsync(member.Identity.OwnerGuid,member.Identity.Epoch,default);
        var assets=await store.ReadAssetsAsync(account,default);
        using var write=await store.PrepareGameplayChangeAsync(account,assets,account.Selected!,
            LocalAssetMutations.PlanChange(account,assets,[],[],new(Gold:50000)),default);
        write.Commit();return(write.ProposedAccount,write.ProposedAssets);
    }
    private static LocalRaidBiddingIntent BiddingIntent(LocalRaidBiddingAuction auction,LocalAccountSnapshot account,byte kind,uint price,ushort sequence)
        =>new(auction.RaidId,auction.CurrentLot,auction.Revision,account.Account,account.Selected!.Id,kind,price,
            account.OwnerGuid,account.Epoch,1,sequence,sequence);
    private sealed record BridgeSeed(ImmutableArray<IModuleState> StateChanges):SessionCommand,IModuleOutcome
    {public string Status=>"Seed";}
    private sealed class BridgeActor:ICommandExecutor
    {
        public ICommandExecutor Executor=null!;
        public int ClaimCalls;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
        {
            if(command is BridgeSeed seed)return ValueTask.FromResult(new CommandEffect("Seed",seed));
            if(command is LocalRaidBiddingClaimNextCommand)ClaimCalls++;
            return Executor.ExecuteAsync(command,context,token);
        }
    }
    private sealed class BiddingScene(LocalRaidSharedAdmissionRequest request,TimeProvider time):
        ILocalRaidLobbyCatalog,ILocalRaidSharedRuntimeServices,IConnectionLifecycle,IFrameHandler
    {
        public ImmutableArray<LocalRaidLobbyDefinition> Lobbies=>[request.Lobby];
        public LocalRaidLobbyDefinition? Get(byte type)=>type==request.Lobby.RaidType?request.Lobby:null;
        public TimeProvider Time=>time;
        public StageProgram GetProgram(byte type)=>request.Program;
        public LocalRaidDungeonDefinition GetDungeon(byte type,byte stage,uint dungeon)=>throw new NotSupportedException();
        public bool Supports(LocalRaidSharedRuntimeEventKind kind,StageProgram program,LocalRaidDungeonDefinition? dungeon)=>false;
        public LocalRaidMechanicsPlanner CreatePlanner(LocalRaidSharedPlanningContext context)=>throw new NotSupportedException();
        public ImmutableArray<StageOwnerFact> Facts(LocalRaidSharedPlanningContext context)=>throw new NotSupportedException();
        public bool Consumes(StageRuntimeRequest request)=>false;
        public LocalRaidSharedSourceMaterialization MaterializeExternal(LocalRaidSharedPlanningContext context,StageExecutionPlan plan,
            LocalRaidMechanicsSnapshot mechanics)=>throw new NotSupportedException();
        public long? NextDue(LocalRaidSharedRuntime runtime)=>null;
        public ValueTask OpenedAsync(TransportKind transport,RouteContext context,CancellationToken token)=>ValueTask.CompletedTask;
        public ValueTask ClosedAsync(TransportKind transport,GameSession session)=>ValueTask.CompletedTask;
        public ValueTask<RouteResult> HandleAsync(WirePacket packet,RouteContext context,CancellationToken token)
            =>ValueTask.FromResult(new RouteResult("Town"));
    }
    private enum BridgeCase { Rebid,Town,Rollback,Capacity }
    private static async Task BiddingBridge110(BridgeCase scenario)
    {
        bool rebid=scenario==BridgeCase.Rebid;
        var actor=new BridgeActor();
        await using var f=await Fixture.Create(2,client110Raid:7,executor:actor);
        var s=await BiddingSetup(f);
        LocalRaidBiddingAuction auction;
        using(var created=await s.Store.PrepareRaidBiddingCreationAsync(s.Creation,default))
        {created.Commit();auction=created.Auction;}
        s.Clock.Now=auction.DueAt;
        using(var started=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default))
        {started.Commit();auction=started.Auction;}
        var alice=await BiddingMember(f,s.Store,0);var bob=await BiddingMember(f,s.Store,1);
        using(var bid=await s.Store.PrepareRaidBiddingBidAsync(alice.Account,alice.Assets,auction,BiddingIntent(auction,alice.Account,1,25000,10),default))
        {bid.Commit();alice=(bid.ProposedAccount,bid.ProposedAssets);auction=bid.Transition.After;}
        var member=f.Request.Members[0];var session=member.Identity.Session;
        var scene=new BiddingScene(f.Request,s.Clock);
        await using var players=new LocalPlayerConnections(4);
        await using var raids=new LocalRaidRecruiting(scene,players,4,8,scene);
        await using var delivery=new LocalRaidRecruitDelivery(players,raids,scene);
        await using var coordinator=new LocalRaidBiddingCoordinator(raids,s.Store,4,s.Clock);
        actor.Executor=new LocalRaidBiddingExecutor(s.Store,s.Store,s.Store,raids,coordinator,new Idle());
        await session.SubmitAsync(new BridgeSeed([alice.Account,alice.Assets,member.Channel,LocalDungeonState.Empty]));
        players.Register(session);
        players.Admit(players.BindAuthenticated(session,TransportKind.Game,alice.Account.Account,76,
            (_,_,_)=>ValueTask.CompletedTask,()=>{}));
        var sent=new List<WirePacket>();
        var context=new RouteContext(session,(raw,_)=>{
            sent.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;},(_,_)=>ValueTask.CompletedTask){Players=players,Client110Bridge=true,ChannelId=76};
        var module=new LocalRaidBiddingModule(raids,delivery,coordinator,s.Clock);
        var routes=module.Routes(delivery.Routes([new(new(TransportKind.Game,PacketDirection.ClientToServer,1,120),scene)]))
            .ToDictionary(pair=>pair.Key.Opcode,pair=>pair.Value);
        ValueTask<RouteResult> Send(ushort opcode,ushort sequence,byte[] body)=>routes[opcode].HandleAsync(
            new(TransportKind.Game,PacketDirection.ClientToServer,1,opcode,sequence,false,body,[]),context,default);
        if(rebid)
        {
            await Send(120,11,[]);await Send(120,12,[]);
            Check.Equal(1,actor.ClaimCalls);
        }
        using(var bid=await s.Store.PrepareRaidBiddingBidAsync(bob.Account,bob.Assets,auction,BiddingIntent(auction,bob.Account,1,35000,13),default))
        {bid.Commit();auction=bid.Transition.After;}
        if(rebid)
        {
            await coordinator.ObserveCommittedCompletionAsync(auction.RaidId);delivery.Publish();
            Check.True(players.TryGetIdentity(session,out var identity));
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while(!delivery.HasSentBiddingLot(identity,auction))await Task.Delay(1,deadline.Token);
            byte[] offer=new PacketWriter(5).U8(1).U32(45000).Bytes();
            Check.Equal("RaidBiddingAccepted",(await Send(1901,14,offer)).Outcome);
            Check.Equal("RaidBiddingAccepted",(await Send(1901,14,offer)).Outcome);
            Check.Equal(45000u,(await s.Store.ReadRaidBiddingAsync(auction.RaidId,default))!.Current.HighestPrice);
        }
        else
        {
            s.Clock.Now=auction.DueAt;
            using(var settle=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default))settle.Commit();
            Check.Equal(2,(await s.Store.ReadRaidBiddingCreditsPageAsync(alice.Account,null,default)).Length);
            if(scenario==BridgeCase.Capacity)
            {
                async Task Balance(long gold)
                {
                    var account=session.Snapshot.Get<LocalAccountSnapshot>()!;
                    var stock=session.Snapshot.Get<LocalAssetsSnapshot>()!;
                    using var change=await s.Store.PrepareGameplayChangeAsync(account,stock,account.Selected!,
                        LocalAssetMutations.PlanChange(account,stock,[],[],new(Gold:gold-stock.Gold)),default);
                    change.Commit();
                    await session.SubmitAsync(new BridgeSeed([change.ProposedAccount,change.ProposedAssets]));
                }
                await Balance(uint.MaxValue-25000L);
                await Send(120,13,[]);
                Check.Equal((long)uint.MaxValue,session.Snapshot.Get<LocalAssetsSnapshot>()!.Gold);
                var pending=await s.Store.ReadRaidBiddingCreditsPageAsync(session.Snapshot.Get<LocalAccountSnapshot>()!,null,default);
                Check.Equal(LocalRaidBiddingCreditKind.Dividend,pending.Single().Kind);
                Check.Equal(1,sent.Count(packet=>packet.Opcode==LocalServerNoticePackets.Opcode));
                Check.Equal(1,sent.Count(packet=>packet.Class==0&&packet.Opcode==13));
                sent.Clear();
                await Balance(50000);
                s.Clock.Now=s.Clock.Now.AddSeconds(1);
            }
            if(scenario==BridgeCase.Rollback)
            {
                f.Sql("CREATE TRIGGER fail_ozma_credit BEFORE UPDATE ON local_raid_bidding_credits FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback pending credit'");
                try{await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{await Send(120,13,[]);});}
                finally{f.Sql("DROP TRIGGER fail_ozma_credit");}
                Check.Equal(25000L,(await s.Store.ReadAssetsAsync(alice.Account,default)).Gold);
                Check.Equal(2,(await s.Store.ReadRaidBiddingCreditsPageAsync(alice.Account,null,default)).Length);
                Check.Equal(0,sent.Count);
            }
            await Send(120,14,[]);
            Check.Equal(85000L,session.Snapshot.Get<LocalAssetsSnapshot>()!.Gold);
            int probes=actor.ClaimCalls;
            await Send(120,15,[]);
            Check.Equal(probes,actor.ClaimCalls);
            await session.SubmitAsync(new BridgeSeed([member.Channel with {SelectionGeneration=2}]));
            await Send(120,16,[]);
            Check.Equal(probes+1,actor.ClaimCalls);
            Check.Equal(1,sent.Count(packet=>packet.Class==0&&packet.Opcode==13));
        }
        var current=session.Snapshot.Get<LocalAccountSnapshot>()!;
        Check.Equal(rebid?5000L:85000L,session.Snapshot.Get<LocalAssetsSnapshot>()!.Gold);
        Check.Equal(rebid?5000L:85000L,(await s.Store.ReadAssetsAsync(current,default)).Gold);
        Check.True(!await s.Store.HasPendingRaidBiddingCreditAsync(current,default));
        Check.True(sent.Any(packet=>packet.Class==0&&packet.Opcode==13));
    }
    private static async Task BiddingEscrow()
    {
        await using var f=await Fixture.Create(2);var s=await BiddingSetup(f);
        // Modes share the same archive rule entry. A matching raw file digest
        // alone must never lend ordinary auction qualification to another mode.
        foreach(var mode in new[]{LocalRaidMode.Guide,LocalRaidMode.Hard,LocalRaidMode.Squad})
        {
            var original=s.Creation.Runtime;
            var changed=original with {Reservation=original.Reservation with
                {Program=original.Reservation.Program with {Mode=mode},Raid=original.Reservation.Raid with {Mode=mode}}};
            Check.Equal(original.Reservation.Program.Source.RuleEntrySha256,changed.Reservation.Program.Source.RuleEntrySha256);
            Check.True(LocalRaidBiddingRules.Create(s.Creation with {Runtime=changed},new BiddingCatalog(f.Request.Program)) is null,
                "An unbound raid mode borrowed the ordinary auction source");
        }
        using(await s.Store.PrepareRaidBiddingCreationAsync(s.Creation,default)){}
        Check.True(await s.Store.ReadRaidBiddingAsync(s.Creation.Runtime.RaidId,default) is null);
        LocalRaidBiddingAuction auction;
        using(var create=await s.Store.PrepareRaidBiddingCreationAsync(s.Creation,default)){auction=create.Auction;create.Commit();}
        using(var repeat=await s.Store.PrepareRaidBiddingCreationAsync(s.Creation,default)){Check.True(repeat.Replay);repeat.Commit();}
        Check.Equal(1L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_auctions"));
        Check.Equal(1,(await s.Store.ReadActiveRaidBiddingsPageAsync(null,default)).Length);
        s.Clock.Now=auction.DueAt;
        using(var start=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default)){auction=start.Auction;start.Commit();}
        var alice=await BiddingMember(f,s.Store,0);var bob=await BiddingMember(f,s.Store,1);
        var first=BiddingIntent(auction,alice.Account,0,100,10);
        using(await s.Store.PrepareRaidBiddingBidAsync(alice.Account,alice.Assets,auction,first,default)){}
        Check.Equal(50000L,(await s.Store.ReadAssetsAsync(alice.Account,default)).Gold);
        Check.Equal(auction.Revision,(await s.Store.ReadRaidBiddingAsync(auction.RaidId,default))!.Revision);
        using(var bid=await s.Store.PrepareRaidBiddingBidAsync(alice.Account,alice.Assets,auction,first,default))
        {bid.Commit();alice=(bid.ProposedAccount,bid.ProposedAssets);auction=bid.Transition.After;}
        Check.Equal(49900L,alice.Assets.Gold);
        f.Sql("CREATE TRIGGER fail_bidding_replay BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='replay must not save assets'");
        try
        {
            using var repeat=await s.Store.PrepareRaidBiddingBidAsync(alice.Account,alice.Assets,auction,first,default);
            Check.True(repeat.Transition.Replay);Check.Equal(0L,repeat.Transition.Debit);repeat.Commit();
            Check.True(LocalItemRules.SameAssets(alice.Assets,repeat.ProposedAssets));
        }
        finally{f.Sql("DROP TRIGGER fail_bidding_replay");}
        var second=BiddingIntent(auction,bob.Account,1,10100,11);
        f.Sql("CREATE TRIGGER fail_bidding_refund BEFORE INSERT ON local_raid_bidding_credits FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='late refund insert failure'");
        try{await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var rejected=await s.Store.PrepareRaidBiddingBidAsync(bob.Account,bob.Assets,auction,second,default);});}
        finally{f.Sql("DROP TRIGGER fail_bidding_refund");}
        Check.Equal(50000L,(await s.Store.ReadAssetsAsync(bob.Account,default)).Gold);Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_credits"));
        Check.Equal(100u,(await s.Store.ReadRaidBiddingAsync(auction.RaidId,default))!.Current.HighestPrice);
        using(var bid=await s.Store.PrepareRaidBiddingBidAsync(bob.Account,bob.Assets,auction,second,default))
        {bid.Commit();bob=(bid.ProposedAccount,bid.ProposedAssets);auction=bid.Transition.After;}
        Check.Equal(39900L,bob.Assets.Gold);Check.Equal(1L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_credits"));
        s.Clock.Now=auction.DueAt;
        f.Sql($"CREATE TRIGGER fail_bidding_settle BEFORE INSERT ON local_raid_bidding_credits FOR EACH ROW BEGIN IF NEW.kind=2 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='last dividend failure'; END IF; END");
        try{await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var rejected=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default);});}
        finally{f.Sql("DROP TRIGGER fail_bidding_settle");}
        Check.Equal(LocalRaidBiddingPhase.Active,(await s.Store.ReadRaidBiddingAsync(auction.RaidId,default))!.Phase);
        Check.Equal(1L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_credits"));
        using(var settle=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default)){auction=settle.Auction;settle.Commit();}
        Check.Equal(3L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_credits"));
        Check.Equal(10200L,f.Scalar("SELECT SUM(gold) FROM local_raid_bidding_credits"));
        Check.True(await s.Store.HasPendingRaidBiddingCreditAsync(alice.Account,default));
        await Check.ThrowsAsync<LocalEntryLeaseException>(()=>s.Store.HasPendingRaidBiddingCreditAsync(alice.Account with {Epoch=alice.Account.Epoch+1},default));
        await Check.ThrowsAsync<LocalEntryLeaseException>(()=>s.Store.HasPendingRaidBiddingCreditAsync(alice.Account with {Selected=bob.Account.Selected},default));
        var aliceCredits=await s.Store.ReadRaidBiddingCreditsPageAsync(alice.Account,null,default);Check.Equal(2,aliceCredits.Length);
        foreach(var credit in aliceCredits)
        {
            using var claim=await s.Store.PrepareRaidBiddingCreditClaimAsync(alice.Account,alice.Assets,credit,default);
            claim.Commit();alice=(claim.ProposedAccount,claim.ProposedAssets);
        }
        Check.Equal(60100L,alice.Assets.Gold);
        var prize=(await s.Store.ReadRaidBiddingCreditsPageAsync(bob.Account,null,default)).Single();
        using(await s.Store.PrepareRaidBiddingCreditClaimAsync(bob.Account,bob.Assets,prize,default)){}
        Check.True(!(await s.Store.ReadAssetsAsync(bob.Account,default)).Items.Any(item=>item.Template.TemplateId==901));
        using(var claim=await s.Store.PrepareRaidBiddingCreditClaimAsync(bob.Account,bob.Assets,prize,default))
        {claim.Commit();bob=(claim.ProposedAccount,claim.ProposedAssets);}
        Check.Equal(1u,bob.Assets.Items.Single(item=>item.Template.TemplateId==901).Count);
        Check.True(bob.Assets.Receipts[prize.Key].Grants.Single().InstanceId!=Guid.Empty);
        using(var repeat=await s.Store.PrepareRaidBiddingCreditClaimAsync(bob.Account,bob.Assets,prize,default))
        {Check.True(LocalItemRules.SameAssets(bob.Assets,repeat.ProposedAssets));repeat.Commit();}
        Check.True(!await s.Store.HasPendingRaidBiddingCreditAsync(bob.Account,default));
        // The empty poll must work without readers for the roster or inventory.
        var owner=bob.Account.OwnerGuid;
        var channel=new LocalChannelState(LocalChannelKind.Town,true){SelectionGeneration=1};
        var prior=new LocalRaidBiddingClaimCursor(owner,bob.Account.Epoch,bob.Account.Selected!.Id,1,prize.Key);
        var states=new IModuleState[]{bob.Account,channel,prior}.ToImmutableDictionary(state=>state.GetType());
        var poll=new LocalRaidBiddingExecutor(null!,null!,s.Store,null!,null!,null!);
        var empty=await poll.ExecuteAsync(new LocalRaidBiddingClaimNextCommand(),new(owner,new(true,0,null,states)),default);
        Check.True(empty.Prepared is null && empty.Outcome is LocalRaidBiddingPlayerOutcome
            {Result:LocalRaidBiddingPlayerStatus.None,Assets:null,Cursor:{After:null} cursor} && cursor==prior with {After=null});

        Check.Equal(0,(await s.Store.ReadRaidBiddingCreditsPageAsync(bob.Account,null,default)).Length);
        s.Clock.Now=auction.DueAt;using(var end=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default)){auction=end.Auction;end.Commit();}
        Check.Equal(LocalRaidBiddingPhase.Complete,auction.Phase);Check.Equal(0,(await s.Store.ReadActiveRaidBiddingsPageAsync(null,default)).Length);
    }
    private static async Task BiddingUnknown()
    {
        await using var f=await Fixture.Create(2);var s=await BiddingSetup(f);LocalRaidBiddingAuction auction;
        using(var create=await s.Store.PrepareRaidBiddingCreationAsync(s.Creation,default)){auction=create.Auction;create.Commit();}
        s.Clock.Now=auction.DueAt;using(var open=await s.Store.PrepareRaidBiddingAdvanceAsync(auction,default)){auction=open.Auction;open.Commit();}
        var player=await BiddingMember(f,s.Store,0);var original=BiddingIntent(auction,player.Account,0,100,5);
        using(var bid=await s.Store.PrepareRaidBiddingBidAsync(player.Account,player.Assets,auction,original,default))
        {
            var tx=Transaction(bid);tx.Transaction.Commit();Exception? unknown=null;
            try{bid.Commit();}catch(Exception error){unknown=error;}
            Check.True(unknown is not null&&unknown is not LocalEntryPersistenceException);
            Check.True(ReferenceEquals(unknown,typeof(MySqlWriteTransaction).GetField("_commitFailure",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(tx)));
        }
        var saved=(await s.Store.ReadRaidBiddingAsync(auction.RaidId,default))!;
        Check.Equal(100u,saved.Current.HighestPrice);Check.Equal(original,saved.Intents.Single().Intent);
        using(var takeover=await s.Store.PrepareLoginAsync(Guid.NewGuid(),player.Account.Account,default))takeover.Commit();
        await Check.ThrowsAsync<LocalEntryLeaseException>(async()=>{using var stale=await s.Store.PrepareRaidBiddingBidAsync(player.Account,player.Assets,saved,original,default);});
        await f.Lease.DisposeAsync();await using var next=await MySqlWriteLease.AcquireAsync(f.Database.Factory,await DatabaseId(f),default);
        var cold=new MySqlStateStore(next,s.Clock);cold.BindRaidRewardCatalog(f.Rewards);cold.BindRaidBiddingCatalog(new BiddingCatalog(f.Request.Program),LocalRaidBiddingDividendPolicy.ExcludeBuyer);
        await cold.RecoverSharedRaidAttemptsAsync();var recovered=(await cold.ReadActiveRaidBiddingsPageAsync(null,default)).Single();
        Check.Equal(LocalRaidRewardRules.Freeze(saved),LocalRaidRewardRules.Freeze(recovered));
        LocalAccountSnapshot replacement;
        using(var login=await cold.PrepareLoginAsync(Guid.NewGuid(),player.Account.Account,default)){login.Commit();replacement=login.Proposed;}
        using(var selected=await cold.PrepareSaveAsync(replacement,replacement with {Phase=LocalEntryPhase.TownReady,
            Selected=replacement.Characters.Single(character=>character.Id==original.Uid)},false,default)){selected.Commit();replacement=selected.Proposed;}
        var stock=await cold.ReadAssetsAsync(replacement,default);
        var retried=original with {Owner=replacement.OwnerGuid,Epoch=replacement.Epoch,Revision=recovered.Revision,Sequence=6,DispatchOrdinal=6};
        using(var replay=await cold.PrepareRaidBiddingBidAsync(replacement,stock,recovered,retried,default))
        {Check.True(replay.Transition.Replay);Check.Equal(original,replay.Transition.Receipt!.Intent);Check.Equal(49900L,replay.ProposedAssets.Gold);replay.Commit();}
        Check.Equal(LocalRaidRewardRules.Freeze(recovered),LocalRaidRewardRules.Freeze(await cold.ReadRaidBiddingAsync(recovered.RaidId,default)));
        s.Clock.Now=recovered.DueAt;
        using(var settle=await cold.PrepareRaidBiddingAdvanceAsync(recovered,default))settle.Commit();
        Check.Equal(2L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_credits"));
        Check.Equal(100L,f.Scalar("SELECT SUM(gold) FROM local_raid_bidding_credits"));
    }
    private static async Task BiddingAtomicCreation()
    {
        await using var f=await Fixture.Create(2);var runtime=await CommittedRewardRuntime(f);
        f.Store.BindRaidBiddingCatalog(new BiddingCatalog(f.Request.Program),LocalRaidBiddingDividendPolicy.ExcludeBuyer);
        f.Sql("CREATE TRIGGER fail_bidding_create BEFORE INSERT ON local_raid_bidding_auctions FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='final auction freeze failure'");
        try{await Check.ThrowsAsync<LocalEntryPersistenceException>(async()=>{using var failed=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default);});}
        finally{f.Sql("DROP TRIGGER fail_bidding_create");}
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_completions"));
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_reward_entitlements"));
        Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_auctions"));
        using(var completed=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default))completed.Commit();
        var auction=(await f.Store.ReadRaidBiddingAsync(runtime.RaidId,default))!;
        Check.Equal((await f.Store.ReadSharedRaidCompletionAsync(runtime.RaidId,0,default))!.Manifest,auction.CompletionManifest);
        string original=LocalRaidRewardRules.Freeze(auction);
        using(var replay=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default)){Check.True(replay.Replay);replay.Commit();}
        Check.Equal(original,LocalRaidRewardRules.Freeze(await f.Store.ReadRaidBiddingAsync(runtime.RaidId,default)));
    }
    private static async Task BiddingMinimumMembers()
    {
        foreach(var policy in new[]{LocalRaidBiddingDividendPolicy.ExcludeBuyer,LocalRaidBiddingDividendPolicy.IncludeBuyer})
        {
            await using var f=await Fixture.Create(1);var runtime=await CommittedRewardRuntime(f);
            f.Store.BindRaidBiddingCatalog(new BiddingCatalog(f.Request.Program),policy);
            using(var completion=await f.Store.PrepareSharedRaidCompletionAsync(new(runtime,0),default))completion.Commit();
            Check.True(await f.Store.ReadRaidBiddingAsync(runtime.RaidId,default) is null,"Single qualified member must not create a free auction under either dividend policy");
            Check.Equal(0L,f.Scalar("SELECT COUNT(*) FROM local_raid_bidding_auctions"));
        }
    }
}
