using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalExpertJobStallTests
{
    private sealed class Inner(string outcome):IFrameHandler
    {
        public ValueTask<RouteResult> HandleAsync(WirePacket packet,RouteContext context,CancellationToken token)
            =>ValueTask.FromResult(new RouteResult(outcome));
    }

    private sealed class TownStall : IAsyncDisposable
    {
        private readonly InMemoryExpertShopStore110 _store=new();
        private readonly byte _kind;
        internal readonly RouteContext Buyer,Keeper;
        internal readonly LocalExpertJobShopModule Module;
        internal readonly List<WirePacket> Frames=[];
        internal RouteContext[] Peers;
        internal LocalExpertJobShopState? Shop=>Keeper.Session.Snapshot.Get<LocalExpertJobShopState>();

        private TownStall(byte job,TimeProvider? clock)
        {
            _kind=job==3?(byte)0:(byte)3;
            var resources=new Craft110Resources();
            Module=new(_store,resources,resources,resources,resources,clock);
            Peers=[];
            Keeper=Connect(Player110(32,new(job,1,0,300,ImmutableHashSet<uint>.Empty),10));
            Buyer=Connect(Player110(31,null,200,Item(Armor,9)));
            Peers=[Keeper,Buyer];
        }

        private RouteContext Connect(LocalSocialParticipant player)
        {
            var session=new GameSession(16,new BootAndExec110(_store,player,new FoundationExecutor()));
            return new RouteContext(session,(raw,_)=>
            {
                Frames.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            },(_,_)=>ValueTask.CompletedTask)
            {
                Client110Bridge=true, NativeRequestIsNew=true, NativeRequestPosition=12, OnlinePeers=()=>Peers
            };
        }

        internal static async Task<TownStall> Start(bool open=true,byte job=3,TimeProvider? clock=null)
        {
            var f=new TownStall(job,clock);
            foreach(var peer in f.Peers)await peer.Session.SubmitAsync(new ObserveFrameCommand("Boot110"));
            if(open)Check.Equal("LocalExpertJobShopOpened",(await f.Open()).Outcome);
            f.Frames.Clear();
            return f;
        }

        internal Task<RouteResult> Open(RouteContext? target=null)=>Send(target??Keeper,590,
            new PacketWriter(16).U8(_kind).U32(1).U8(1).U32(Fee).U16(410).U16(300).U16(0).Bytes());
        internal Task<RouteResult> Enter(RouteContext? target=null)=>Send(target??Buyer,591,[32,0]);
        internal Task<RouteResult> Serve(RouteContext? target=null)=>Send(target??Buyer,235,[32,0,0,1,9,0]);
        internal Task<RouteResult> End(RouteContext? target=null)=>Send(target??Keeper,592,[0]);

        internal Task<RouteResult> Send(RouteContext peer,ushort opcode,byte[] body,string outcome="Delegated")
        {
            var p=new WirePacket(TransportKind.Game,PacketDirection.ClientToServer,1,opcode,12,false,body,[]);
            return Module.Routes([new(p.Key,new Inner(outcome))]).Single(x=>x.Key==p.Key).Value.HandleAsync(p,peer,default).AsTask();
        }

        public async ValueTask DisposeAsync()
        {
            await Buyer.Session.DisposeAsync();
            await Keeper.Session.DisposeAsync();
        }
    }

    private static async Task Interrupt(ushort op,byte[] body,string outcome,bool keep)
    {
        await using var f=await TownStall.Start();
        var id=f.Shop!.ShopId;
        Check.Equal(outcome,(await f.Send(f.Keeper,op,body,outcome)).Outcome);
        Check.Equal(keep,f.Shop!.Active);
        Check.Equal(id,f.Shop.ShopId);
        Check.Equal(keep?0:1,f.Frames.Count(p=>p.Opcode==526));
    }

    private sealed record ChangeStall(Func<SessionSnapshot,IModuleState[]> Update):SessionCommand;

    private static async Task Change(RouteContext peer,Func<SessionSnapshot,IModuleState[]> update)
        =>await peer.Session.SubmitAsync(new ChangeStall(update));

    private static async Task Room(bool room,bool bridge=true)
    {
        await using var f=await TownStall.Start(open:false);
        if(room)await Change(f.Keeper,s=>
        {
            var acc=s.Get<LocalAccountSnapshot>()!;
            var owner=acc.Selected! with {Area=1};
            return [acc with {Selected=owner,Characters=[owner]}];
        });
        Check.Equal(room&&bridge?"LocalExpertJobShopRejected":"LocalExpertJobShopOpened",(await f.Open(f.Keeper with {Client110Bridge=bridge})).Outcome);
        Check.Equal(!room||!bridge,f.Shop is {Active:true});
    }

    private static async Task PendingTown(bool pending)
    {
        await using var f=await TownStall.Start();
        await Change(f.Buyer,s=>[s.Get<LocalChannelState>()! with {PendingPlacement=pending}]);
        Check.Equal(pending?"LocalExpertJobShopRejected":"LocalExpertJobShopEntered",(await f.Enter()).Outcome);
        Check.Equal(!pending,f.Buyer.Session.Snapshot.Get<LocalExpertJobShopVisit>() is not null);
    }

    private static async Task DirectoryViews(bool repeated)
    {
        await using var f=await TownStall.Start();
        if(repeated)f.Peers=[..f.Peers,f.Keeper with {NativeRequestPosition=13}];
        Check.Equal("LocalExpertJobShopEntered",(await f.Enter()).Outcome);
        Check.Equal(1,f.Frames.Count(p=>p.Opcode==591));
    }

    private static Task Reselect(RouteContext peer)=>Change(peer,s=>
    {
        var channel=s.Get<LocalChannelState>()!;
        return [channel with {SelectionGeneration=channel.SelectionGeneration+1}];
    });

    private static async Task KeeperSelection(bool stale)
    {
        await using var f=await TownStall.Start();
        if(stale)await Reselect(f.Keeper);
        Check.Equal(!stale,LocalExpertJobShopModule.Live(f.Keeper,f.Shop!));
        Check.Equal(stale?"LocalExpertJobShopRejected":"LocalExpertJobShopEntered",(await f.Enter()).Outcome);
        if(stale)Check.Equal("LocalExpertJobShopOpened",(await f.Open()).Outcome);
    }

    private static void Settlement(TownStall f,bool served,RouteResult result)
    {
        Check.Equal(served?"LocalExpertJobShopServed":"LocalExpertJobShopRejected",result.Outcome);
        Check.Equal(served?150L:200L,f.Buyer.Session.Snapshot.Get<LocalAssetsSnapshot>()!.Gold);
        Check.Equal(served?60L:10L,f.Keeper.Session.Snapshot.Get<LocalAssetsSnapshot>()!.Gold);
        Check.Equal(!served,f.Buyer.Session.Snapshot.Get<LocalAssetsSnapshot>()!.Items.Any(x=>x.Slot==9));
    }

    private static async Task BuyerSelection(bool stale)
    {
        await using var f=await TownStall.Start();
        Check.Equal("LocalExpertJobShopEntered",(await f.Enter()).Outcome);
        if(stale)await Reselect(f.Buyer);
        Settlement(f,!stale,await f.Serve());
    }

    private static async Task WaitInGate(RouteContext target,Func<Task<RouteResult>> action,Func<Task> change,Action<RouteResult> verify)
    {
        var gate=LocalSessionProjectionGate.For(target.Session);
        await gate.WaitAsync();
        Task<RouteResult> task;
        try
        {
            task=action();
            Check.True(!task.IsCompleted);
            await change();
        }
        finally {gate.Release();}
        verify(await task);
    }

    private static async Task OpenWhileWaiting(bool changed)
    {
        await using var f=await TownStall.Start(open:false);
        await WaitInGate(f.Keeper,()=>f.Open(),()=>changed?Reselect(f.Keeper):Task.CompletedTask,
            result=>Check.Equal(changed?"LocalExpertJobShopRejected":"LocalExpertJobShopOpened",result.Outcome));
        Check.Equal(!changed,f.Shop is {Active:true});
    }

    private static Task ReplaceShop(RouteContext owner)=>Change(owner,s=>
        [s.Get<LocalExpertJobShopState>()! with {ShopId=Guid.NewGuid()}]);

    private static async Task DelayedClose(bool changed)
    {
        await using var f=await TownStall.Start();
        await WaitInGate(f.Keeper,()=>f.End(),()=>changed?ReplaceShop(f.Keeper):Task.CompletedTask,
            _=>Check.Equal(changed,f.Shop!.Active));
        Check.Equal(changed?0:1,f.Frames.Count(x=>x.Opcode==526));
    }

    private static async Task SelfVisit(bool changed)
    {
        await using var f=await TownStall.Start(job:1);
        await WaitInGate(f.Keeper,()=>f.Enter(f.Keeper),()=>changed?ReplaceShop(f.Keeper):Task.CompletedTask,
            result=>Check.Equal(changed?"LocalExpertJobShopRejected":"LocalExpertJobShopViewed",result.Outcome));
        Check.True(f.Keeper.Session.Snapshot.Get<LocalExpertJobShopVisit>() is null);
    }

    private static async Task EnterWhileWaiting(bool changed,bool visitor)
    {
        await using var f=await TownStall.Start();
        await WaitInGate(f.Keeper,()=>f.Enter(),()=>!changed?Task.CompletedTask:visitor?Reselect(f.Buyer):ReplaceShop(f.Keeper),
            result=>Check.Equal(changed?"LocalExpertJobShopRejected":"LocalExpertJobShopEntered",result.Outcome));
        Check.Equal(!changed,f.Buyer.Session.Snapshot.Get<LocalExpertJobShopVisit>() is not null);
    }

    private static async Task SourceWhileWaiting(bool changed)
    {
        await using var f=await TownStall.Start();
        await f.Enter();
        await WaitInGate(f.Keeper,()=>f.Serve(),()=>changed
            ?Change(f.Buyer,s=>[s.Get<LocalAssetsSnapshot>()! with {Items=[Item(Armor,9)]}]):Task.CompletedTask,
            result=>Settlement(f,!changed,result));
    }

    private static async Task LostPeer(bool lost,bool paying)
    {
        await using var f=await TownStall.Start();
        if(paying)await f.Enter();
        await WaitInGate(f.Keeper,()=>paying?f.Serve():f.Enter(),()=>
        {
            if(lost)f.Keeper.Session.Cancel();
            return Task.CompletedTask;
        },result=>
        {
            if(paying)Settlement(f,!lost,result);
            else Check.Equal(lost?"LocalExpertJobShopRejected":"LocalExpertJobShopEntered",result.Outcome);
        });
        Check.True(f.Buyer.Session.Snapshot.Active);
    }

    private sealed class AttemptClock(bool expire):TimeProvider
    {
        private int _reads;
        public override DateTimeOffset GetUtcNow()=>DateTimeOffset.FromUnixTimeSeconds(At+(++_reads>1&&expire?1:0));
    }

    private static async Task ExpiryDuringPrepare(bool expire)
    {
        await using var f=await TownStall.Start(clock:new AttemptClock(expire));
        var armor=Item(Armor,9) with {Attributes=new(1,40,ExpiresAt:At+1)};
        await Change(f.Buyer,s=>[s.Get<LocalAssetsSnapshot>()! with {Items=[armor]}]);
        await f.Enter();
        Settlement(f,!expire,await f.Serve());
    }

    private sealed class Pending
    {
        private readonly List<Func<bool>> _check=[];
        internal RouteContext Queue(RouteContext peer)=>peer with
        {
            TrySendProjection=(frames,current,sent)=>{_check.Add(()=>current());return true;}
        };
        internal bool Current=>_check.Single()();
    }

    private static async Task OpenQueued(bool stale)
    {
        await using var f=await TownStall.Start(open:false);
        var wait=new Pending();
        Check.Equal("LocalExpertJobShopOpened",(await f.Open(wait.Queue(f.Keeper))).Outcome);
        if(stale)await f.End();
        Check.Equal(!stale,wait.Current);
    }

    private static async Task CloseQueued(bool stale)
    {
        await using var f=await TownStall.Start();
        var wait=new Pending();
        Check.Equal("LocalExpertJobShopClosed",(await f.End(wait.Queue(f.Keeper))).Outcome);
        if(stale)await f.Open();
        Check.Equal(!stale,wait.Current);
    }

    private static async Task ConditionQueued(bool stale)
    {
        await using var f=await TownStall.Start();
        var wait=new Pending();
        Check.Equal("LocalExpertJobShopEntered",(await f.Enter(wait.Queue(f.Buyer))).Outcome);
        if(stale)await f.Serve();
        Check.Equal(!stale,wait.Current);
    }

    private static async Task VisitorQueued(bool stale)
    {
        await using var f=await TownStall.Start();
        var wait=new Pending();
        await f.Enter(wait.Queue(f.Buyer));
        if(stale)await Reselect(f.Buyer);
        Check.Equal(!stale,wait.Current);
    }

    private static async Task IncomeQueued(bool stale)
    {
        await using var f=await TownStall.Start();
        await f.Enter();
        var income=new Pending();var receipt=new Pending();
        f.Peers=[income.Queue(f.Keeper),f.Buyer];
        Settlement(f,true,await f.Serve(receipt.Queue(f.Buyer)));
        if(stale)await Reselect(f.Keeper);
        Check.Equal(!stale,income.Current);
        Check.True(receipt.Current);
        if(stale)await Reselect(f.Buyer);
        Check.Equal(!stale,receipt.Current);
    }

    private static async Task QuoteWhileWaiting(bool changed)
    {
        await using var f=await TownStall.Start();
        await f.Enter();
        var valid=f.Buyer.Session.Snapshot.Get<LocalExpertJobShopVisit>()!;
        if(changed)await Change(f.Buyer,_=>[valid with {ShopId=Guid.NewGuid()}]);
        await WaitInGate(f.Keeper,()=>f.Serve(),()=>changed?Change(f.Buyer,_=>[valid]):Task.CompletedTask,
            result=>Settlement(f,!changed,result));
    }
}
