using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110ItemsAndGrowthTests
{
    private static readonly DateTimeOffset TicketTime=new(2023,11,1,12,0,0,TimeSpan.FromHours(8));
    private const uint FeedTarget=100090737, ResonanceCoat=100051162;

    private static Task GrowthTicketMetadata()
    {
        Client110GrowthItemMeta Parse(params uint[] args)=>Client110GrowthCatalog.ParseGrowthSystemMeta(10349243,args);
        var limited=Parse(3,0,50,105);
        Check.Equal(Client110GrowthItemKind.GrowthTicket,limited.Kind);
        Check.Equal(50,limited.MaxOptionLevel);
        Check.Equal(105,limited.TargetEquipmentLevel);
        foreach(var mode in new uint[]{0,3})
            Check.Equal(0,Parse(mode).TargetEquipmentLevel);
        Check.Equal(0,Parse(3,240,280).TargetEquipmentLevel);
        Check.Equal(Client110GrowthItemKind.TransferTicket,Parse(2).Kind);
        Check.Equal(Client110GrowthItemKind.TransmitTicket,Parse(1).Kind);
        foreach(var invalid in new uint[][]{[3,0,0,105],[3,0,81,105],[3,1,50,105],[3,0,50,110],[3,0,50,105,1]})
            Check.Equal(Client110GrowthItemKind.None,Parse(invalid).Kind);
        return Task.CompletedTask;
    }

    private static LocalAssetGrant TicketEquipment(Client110GrowthCatalog catalog,uint id,ulong? exp)
    {
        var grant=LocalGiftBoxRules.Grant(catalog.PrepareEquipmentTemplate(id)!,1,TicketTime,123456);
        return exp is null?grant:grant with {Attributes=grant.Attributes with {Epic110Options=new(exp.Value)}};
    }

    private static Task GrowthTicketResources(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var catalog=new Client110GrowthCatalog(provider,items);
        var (account,empty)=BuildTownSessionState(Guid.NewGuid(),[],gold:0);
        const uint custom=100051112,legendary=100051115,seon=101031118;
        Check.Equal(6,catalog.InspectEquipmentRarity(legendary)!.Value);
        Check.Equal(catalog.MaxExp(),catalog.ExpForLevel(1,true));
        var caps=new (uint Id,int Limit)[]{
            (10343578,65),(10343579,75),(10348510,50),(10348511,65),(10348512,75),(10349139,40),
            (10349140,55),(10349141,60),(10349142,70),(10349193,80),(10349243,50),(10349244,65),
            (10349245,75),(10350491,30),(10350492,50),(10350493,60),(10350494,70),(10350495,75),
            (10350522,70),(10350523,70),(10350524,75),(10350760,80),(10351622,70),(10351787,65),
            (10351803,60),(10351807,70),(10351808,75)};
        void CheckFeed(uint ticketId,uint materialId,ulong? exp,bool allowed)
        {
            ulong start=catalog.ExpForLevel(79);
            var pending=LocalAssetMutations.PlanChange(account,empty,[],[
                TicketEquipment(catalog,FeedTarget,start),TicketEquipment(catalog,materialId,exp),
                LocalGiftBoxRules.Grant(items.Get(ticketId)!,1,TicketTime)],new());
            var bag=LocalItemRules.WithItems(pending,LocalItemRules.All(pending).Select(i=>i with {InstanceId=Guid.NewGuid()}));
            LocalAssetsRules.Validate(bag,account);
            var rows=LocalItemRules.All(bag);
            LocalItemAsset Find(uint id)=>rows.Single(x=>x.Template.TemplateId==id);
            var request=new LocalClient110OptionGrowthCommand(1,0,Find(FeedTarget).Slot,FeedTarget,
                Find(materialId).Slot,materialId,0,Find(ticketId).Slot,0);
            LocalClient110GrowthPlan Plan(long? at=null)=>LocalClient110GrowthRules.Plan(account,bag,request,catalog,at??TicketTime.ToUnixTimeSeconds(),1);
            if(!allowed)
            {
                Check.Throws<InvalidDataException>(()=>Plan());
                Check.Equal(3,LocalItemRules.All(bag).Length);
                return;
            }
            var plan=Plan();
            LocalClient110GrowthRules.ValidatePlan(account,bag,plan);
            if(Find(ticketId).Attributes.ExpiresAt is {} expiry)
            {
                var lastSecond=Plan(expiry-1);
                LocalClient110GrowthRules.ValidatePlan(account,bag,lastSecond);
                Check.Throws<InvalidDataException>(()=>Plan(expiry));
                Check.Throws<InvalidDataException>(()=>Plan(expiry+1));
            }
            var result=LocalItemRules.All(plan.Assets).Single();
            Check.Equal(Find(FeedTarget).InstanceId,result.InstanceId);
            Check.Equal(start+(exp??catalog.ExpForLevel(30)),result.Attributes.Epic110Options!.OptionExp);
            Check.Equal(0L,plan.Assets.Gold);
        }

        foreach(var (id,cap) in caps)
        {
            var meta=catalog.InspectStackable(id)!;
            Check.Equal(Client110GrowthItemKind.GrowthTicket,meta.Kind);
            Check.Equal(3,meta.SubMode);Check.Equal(cap,meta.MaxOptionLevel);
            Check.Equal(105,meta.TargetEquipmentLevel);
            CheckFeed(id,ResonanceCoat,catalog.ExpForLevel(cap),true);
            ulong next=cap<80?catalog.ExpForLevel(cap+1):catalog.MaxExp()+1;
            CheckFeed(id,custom,next-1,true);
            CheckFeed(id,ResonanceCoat,next,false);
            CheckFeed(id,seon,catalog.ExpForLevel(1,true),false);
        }
        CheckFeed(10350491,ResonanceCoat,null,true);
        CheckFeed(10349243,legendary,catalog.ExpForLevel(1),false);
        CheckFeed(10336746,ResonanceCoat,catalog.ExpForLevel(80),true);
        return Task.CompletedTask;
    }

    internal static async Task GrowthTicketMySql(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var catalog=new Client110GrowthCatalog(provider,items);
        await using var f=await QuestCinematicTests.Fixture.CreateMySql();
        const uint ticket=10349243;
        ulong original=catalog.ExpForLevel(75),feed=catalog.ExpForLevel(50),excess=catalog.ExpForLevel(51);
        var seed=LocalAssetMutations.PlanChange(f.Account,f.Assets,[],[
            TicketEquipment(catalog,FeedTarget,original),TicketEquipment(catalog,ResonanceCoat,feed),
            TicketEquipment(catalog,ResonanceCoat,excess),LocalGiftBoxRules.Grant(items.Get(ticket)!,1,TicketTime)],new());
        using(var write=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,seed,default))
        {
            write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;
        }
        var executor=new LocalClient110GrowthExecutor(f.AssetsStore,catalog,new SeedOnlyExecutor(),
            clock:()=>TicketTime.ToUnixTimeSeconds(),seedGenerator:()=>123);
        await using var session=new GameSession(64,executor);
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new SeedCommand(f.Account,f.Assets));
        var rows=LocalItemRules.All(f.Assets);
        var target=rows.Single(i=>i.Template.TemplateId==FeedTarget);
        var voucher=rows.Single(i=>i.Template.TemplateId==ticket);
        LocalItemAsset Donor(ulong exp)=>rows.Single(i=>i.Template.TemplateId==ResonanceCoat&&i.Attributes.Epic110Options?.OptionExp==exp);
        var valid=Donor(feed);var high=Donor(excess);
        var handler=Client110GrowthModule.BuildCommandHandlers()[2012];
        var replies=new List<WirePacket>();
        var context=new RouteContext(session,(raw,_)=>{
            replies.Add(PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        },(_,_)=>ValueTask.CompletedTask){Client110Bridge=true};
        async Task Send(LocalItemAsset donor,ushort sequence,bool success)
        {
            replies.Clear();
            var body=new PacketWriter(37).Raw(new byte[13]).U8(0).U16(target.Slot).U32(FeedTarget)
                .U16(donor.Slot).U32(ResonanceCoat).U8(0).U16(voucher.Slot).U32(0).U32(0).Bytes();
            var reply=await handler.HandleAsync(new(TransportKind.Game,PacketDirection.ClientToServer,1,2012,sequence,false,body,body),
                context,default);
            Check.Equal(success?"Client110OptionGrowthSucceeded":"Client110OptionGrowthRejected",reply.Outcome);
            var ack=replies.Single(x=>x.Class==1&&x.Opcode==2012);
            Check.Equal(success?2:3,ack.Body.Length);
            Check.Equal(success?(byte)1:(byte)0,ack.Body[0]);
            if(success)Check.True(replies.Any(x=>x.Opcode==14)&&replies.Last()==ack);
            else Check.Equal(1,replies.Count);
        }

        long gold=f.Assets.Gold;
        string before=await f.ReadFactsAsync();
        await Send(high,1,false);
        Check.Equal(before,await f.ReadFactsAsync());
        var ready=await executor.ExecuteAsync(new LocalClient110OptionGrowthCommand(2,0,target.Slot,FeedTarget,
            valid.Slot,ResonanceCoat,0,voucher.Slot,0),f.Context(),default);
        Check.True(ready.Prepared is not null);
        ready.Prepared!.Dispose();
        Check.Equal(before,await f.ReadFactsAsync());

        await Send(valid,3,true);
        f.Sync(session);
        string committed=await f.ReadFactsAsync();
        await Send(valid,4,false);
        Check.Equal(committed,await f.ReadFactsAsync());
        await f.Reconnect(Guid.NewGuid());
        var restored=LocalItemRules.All(f.Assets);
        Check.True(!restored.Any(i=>i.InstanceId==valid.InstanceId||i.InstanceId==voucher.InstanceId));
        Check.Equal(original+feed,restored.Single(i=>i.InstanceId==target.InstanceId).Attributes.Epic110Options!.OptionExp);
        Check.Equal(excess,restored.Single(i=>i.InstanceId==high.InstanceId).Attributes.Epic110Options!.OptionExp);
        Check.Equal(gold,f.Assets.Gold);
    }
}
