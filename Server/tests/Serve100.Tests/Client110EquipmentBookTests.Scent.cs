using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentBookTests
{
    private const uint ScentId=LocalAmalgamationCore.ScentTemplateId,PetalId=10316031,WeaponId=109000565;
    private static readonly DateTimeOffset ScentTime=DateTimeOffset.FromUnixTimeSeconds(1798556000);

    private static FakeGrowthCatalog ScentCatalog()
    {
        var catalog=new FakeGrowthCatalog();
        catalog.Rarities[101001101]=4;
        catalog.Templates[ScentId]=StackTemplate(ScentId);
        catalog.Templates[PetalId]=StackTemplate(PetalId);
        catalog.FusionRecipes[ScentId]=new(1,ScentId,100,100,[4],false,true,false,0,[],0,[]);
        catalog.ScentQuote=new(1,ImmutableDictionary<uint,uint>.Empty,[new(8,1)],[new(1,1)],HashA)
            {RerollMaterialId=PetalId,RerollMaterialCount=8};
        return catalog;
    }

    private static Task ScentGuard()
    {
        var weapon=MakeEquip(101001101,0,9,LocalItemKind.Weapon,12,100,reinforce:11,
            fusion:new LocalAmalgamationState(ScentId),bakalOpt0:2,bakalOpt1:3);
        var account=ReadyAccount();var catalog=ScentCatalog();
        var first=MakeStack(PetalId,121,9);var chosen=MakeStack(PetalId,122,2);
        var request=new LocalClient110FusionRerollCommand(1,9,0,0,122);
        LocalClient110GrowthPlan Plan(LocalItemAsset target,LocalItemAsset payment,LocalItemAsset extra)
        {
            var before=MakeAssets(account,100,target,payment,extra);
            var result=BookPlan(account,before,request,catalog);
            LocalClient110GrowthRules.ValidatePlan(account,before,result);
            return result;
        }
        var next=Plan(weapon,chosen,first);
        Check.Equal(100L,next.Assets.Gold);
        Check.Equal(3u,next.Assets.Items.Single(r=>r.InstanceId==first.InstanceId).Count);
        Check.True(!next.Assets.Items.Any(r=>r.InstanceId==chosen.InstanceId));
        var rerolled=LocalItemRules.All(next.Assets).Single(r=>r.InstanceId==weapon.InstanceId);
        Check.Equal(weapon.Attributes,rerolled.Attributes);
        Check.Bytes([8,1],rerolled.Raw119.AsSpan(114,2).ToArray());
        foreach(var invalid in new[]{chosen with {Template=chosen.Template with {StackLimit=999}},
            chosen with {Attributes=chosen.Attributes with {Locked=true}},chosen with {Raw119=chosen.Raw119.SetItem(87,1)},
            MakeStack(10312876,122,20),MakeStack(15,65,1,65,120)})
            Check.Throws<InvalidDataException>(()=>Plan(weapon,invalid,first));
        foreach(int offset in new[]{116,117,118})
        {
            var unknown=weapon with {Raw119=weapon.Raw119.SetItem(offset,1)};
            Check.Throws<InvalidDataException>(()=>Plan(unknown,chosen,first));
            var old=MakeAssets(account,0,unknown);
            LocalAssetsRules.Validate(old,account);
            Check.Throws<InvalidDataException>(()=>BookPlan(account,old,
                new LocalClient110SeparationCommand(4,unknown.Slot,unknown.Template.TemplateId,0,0),catalog));
            Check.Equal((byte)1,LocalItemRules.All(old).Single().Raw119[offset]);
        }
        Check.Throws<InvalidDataException>(()=>Plan(weapon,chosen,MakeStack(PetalId,121,5)));
        catalog.ScentQuote=null;
        Check.Throws<InvalidDataException>(()=>Plan(weapon,chosen,first));
        return Task.CompletedTask;
    }

    private static ImmutableArray<LocalAssetGrant> ScentInputs(Client110GrowthCatalog catalog,uint weaponId=WeaponId)
    {
        LocalAssetGrant Stack(uint id,uint count)=>LocalGiftBoxRules.Grant(catalog.PrepareStackableTemplate(id)!,count,ScentTime);
        return [LocalGiftBoxRules.Grant(catalog.PrepareEquipmentTemplate(weaponId)!,1,ScentTime,123456),
            Stack(ScentId,1),Stack(10312876,50),Stack(10309021,10),Stack(PetalId,12),Stack(15,2),Stack(897,2)];
    }

    private static LocalClient110FusionCommand FuseRequest(LocalAssetsSnapshot assets,uint weaponId=WeaponId)
        =>new(1,LocalItemRules.All(assets).Single(r=>r.Template.TemplateId==weaponId).Slot,weaponId,0,
            assets.Items.Single(r=>r.Template.TemplateId==ScentId).Slot,ScentId,0,-1,0);

    private static Task ScentResources(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);var catalog=new Client110GrowthCatalog(provider,items);
        var quote=catalog.FindScentQuote(catalog.PrepareEquipmentTemplate(WeaponId)!)!;
        Check.Equal(PetalId,quote.RerollMaterialId);Check.Equal(8u,quote.RerollMaterialCount);
        Check.True(quote.RerollResourceHash is {Length:64});
        foreach(var pool in new[]{quote.First,quote.Second})
        {
            Check.Equal(18,pool.Length);Check.Equal(6000,pool.Sum(a=>a.Weight));
            var draws=Enumerable.Range(0,6000).GroupBy(draw=>LocalEquipmentCraftRules.AmalgamationOption(pool,draw))
                .ToDictionary(g=>g.Key,g=>g.Count());
            foreach(var row in pool)
            {
                Check.Equal(row.Id%3==0?200:400,row.Weight);
                Check.Equal(row.Weight,draws[row.Id]);
            }
        }
        var account=ReadyAccount();var empty=MakeAssets(account,0);
        LocalAssetsSnapshot Seed(uint id)
        {
            var plan=LocalAssetMutations.PlanChange(account,empty,[],ScentInputs(catalog,id),new());
            return LocalItemRules.WithItems(plan,LocalItemRules.All(plan).Select(r=>r with {InstanceId=Guid.NewGuid()}));
        }
        foreach(uint id in new uint[]{WeaponId,414020072,109000556})
        {
            var before=Seed(id);var fuse=FuseRequest(before,id);
            if(id==109000556)
            {
                Check.True(catalog.FindScentQuote(catalog.PrepareEquipmentTemplate(id)!) is null);
                Check.Throws<InvalidDataException>(()=>BookPlan(account,before,fuse,catalog));
                continue;
            }
            var inventory=LocalItemRules.All(before);
            var original=inventory.Single(r=>r.Template.TemplateId==id);
            var stale=LocalItemRules.WithItems(before,inventory.Select(r=>r==original
                ?r with {Template=r.Template with {ResourceHash=new string('F',64)}}:r));
            Check.Throws<InvalidDataException>(()=>BookPlan(account,stale,fuse,catalog));
            var wrongMaterial=LocalItemRules.WithItems(before,inventory.Select(r=>r.Template.TemplateId==ScentId
                ?r with {Template=r.Template with {StackLimit=1001}}:r));
            Check.Throws<InvalidDataException>(()=>BookPlan(account,wrongMaterial,fuse,catalog));
            var applied=BookPlan(account,before,fuse,catalog);
            LocalClient110GrowthRules.ValidatePlan(account,before,applied);
            var fused=applied.Assets;
            var weapon=LocalItemRules.All(fused).Single(r=>r.InstanceId==original.InstanceId);
            Check.True(weapon.Attributes.Amalgamation is {SourceTemplateId:ScentId,Group:0});
            Check.True(!fused.Items.Any(r=>r.Template.TemplateId is ScentId or 10312876 or 10309021));
            var pairs=new HashSet<(byte,byte)>();
            for(int seed=1;seed<=20;seed++)
            {
                var result=LocalClient110GrowthRules.Plan(account,before,fuse,catalog,ScentTime.ToUnixTimeSeconds(),seed);
                LocalClient110GrowthRules.ValidatePlan(account,before,result);
                var row=LocalItemRules.All(result.Assets).Single(r=>r.InstanceId==weapon.InstanceId);
                var first=row.Raw119[114];var second=row.Raw119[115];
                Check.True(quote.First.Any(a=>a.Id==first)&&quote.Second.Any(a=>a.Id==second));
                pairs.Add((first,second));
            }
            Check.True(pairs.Count>1);
            foreach(var (material,mode,charge) in new (uint,byte,uint)[]{(PetalId,0,8),(15,1,1),(897,1,1),
                (PetalId,1,0),(15,0,0),(897,0,0),(PetalId,2,0)})
            {
                var source=fused.Items.Single(r=>r.Template.TemplateId==material);
                var command=new LocalClient110FusionRerollCommand(2,weapon.Slot,0,mode,source.Slot);
                if(charge==0)
                {
                    Check.Throws<InvalidDataException>(()=>BookPlan(account,fused,command,catalog));
                    continue;
                }
                var next=BookPlan(account,fused,command,catalog);
                LocalClient110GrowthRules.ValidatePlan(account,fused,next);
                Check.Equal(source.Count-charge,next.Assets.Items.Single(r=>r.InstanceId==source.InstanceId).Count);
                var result=LocalItemRules.All(next.Assets).Single(r=>r.InstanceId==weapon.InstanceId);
                Check.Equal(weapon.Attributes,result.Attributes);
                Check.Bytes(weapon.Raw119.AsSpan(0,114).ToArray(),result.Raw119.AsSpan(0,114).ToArray());
            }
        }
        return Task.CompletedTask;
    }

    internal static async Task ScentStorage(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);var catalog=new Client110GrowthCatalog(provider,items);
        await using var f=await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with {Level=110});
        var seed=LocalAssetMutations.PlanChange(f.Account,f.Assets,[],ScentInputs(catalog),new());
        using(var write=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,seed,default))
        {write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;}
        int draw=20;
        var executor=new LocalClient110GrowthExecutor(f.AssetsStore,catalog,new SeedOnlyExecutor(),
            clock:()=>ScentTime.ToUnixTimeSeconds(),seedGenerator:()=>++draw);
        await using var session=new GameSession(64,executor);
        async Task Reopen()
        {
            await f.Reconnect(session.Id);
            await session.SubmitAsync(new MistSeedCommand([f.Account,f.Assets]));
        }
        await Reopen();
        var sent=new List<WirePacket>();
        var handlers=Client110GrowthModule.BuildCommandHandlers();
        ushort seq=0;
        async Task Send(ushort op,byte[] body,bool accept,int length,bool fresh=true)
        {
            sent.Clear();
            if(fresh)++seq;
            var result=await handlers[op].HandleAsync(
                new(TransportKind.Game,PacketDirection.ClientToServer,1,op,seq,false,body,body),
                GrowthContext(session,sent) with {NativeRequestIsNew=fresh},default);
            var ack=sent.Single(p=>p.Class==1&&p.Opcode==op);
            Check.Equal(seq,ack.Sequence);
            Check.True(ack.Body.Length==length&&ack.Body[0]==(accept?1:0),$"{op} {result.Outcome} {result.Detail}");
            if(accept)Check.True(sent.Any(p=>p.Opcode==14)&&sent.Last()==ack);
            else Check.Equal(1,sent.Count);
            f.Sync(session);
        }
        LocalItemAsset Row(uint id)=>LocalItemRules.All(f.Assets).Single(r=>r.Template.TemplateId==id);
        var weapon=Row(WeaponId);long gold=f.Assets.Gold;
        var fuse=new PacketWriter(19).U16(weapon.Slot).U32(WeaponId).U8(0).U16(Row(ScentId).Slot).U32(ScentId)
            .U8(0).I32(-1).U8(0).Bytes();
        await Send(1738,fuse,true,9);
        Check.True(!f.Assets.Items.Any(r=>r.Template.TemplateId is ScentId or 10312876 or 10309021));
        var attached=Row(WeaponId);
        await Reopen();
        Check.True(LocalItemRules.Same(attached,Row(WeaponId)));
        var petal=Row(PetalId);
        byte[] Roll(ushort slot,byte mode)=>new PacketWriter(6).U16(weapon.Slot).U8(0).U8(mode).U16(slot).Bytes();
        string before=await f.ReadFactsAsync();
        await Send(1740,Roll(petal.Slot,1),false,3);
        await Send(1740,Roll(Row(15).Slot,0),false,3);
        await Send(1740,Roll(petal.Slot,2),false,3);
        Check.Equal(before,await f.ReadFactsAsync());
        var cancel=await executor.ExecuteAsync(new LocalClient110FusionRerollCommand(5,weapon.Slot,0,0,petal.Slot),f.Context(),default);
        Check.True(cancel.Prepared is not null);
        cancel.Prepared!.Dispose();
        Check.Equal(before,await f.ReadFactsAsync());
        await f.ExecuteMySqlAsync("CREATE TRIGGER reject_scent BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='scent rollback'");
        try
        {
            await Send(1740,Roll(petal.Slot,0),false,3);
            Check.Equal(before,await f.ReadFactsAsync());
        }
        finally{await f.ExecuteMySqlAsync("DROP TRIGGER reject_scent");}
        await Send(1740,Roll(petal.Slot,0),true,1);
        Check.Equal(4u,Row(PetalId).Count);
        string spent=await f.ReadFactsAsync();
        await Send(1740,Roll(petal.Slot,0),false,3);
        Check.Equal(spent,await f.ReadFactsAsync());
        foreach(uint id in new uint[]{15,897})
        {
            await Send(1740,Roll(Row(id).Slot,1),true,1);
            Check.Equal(1u,Row(id).Count);
            Check.Equal(4u,Row(PetalId).Count);
            string paid=await f.ReadFactsAsync();
            int draws=draw;
            await Send(1740,Roll(Row(id).Slot,1),false,3,fresh:false);
            Check.Equal(draws,draw);
            Check.Equal(paid,await f.ReadFactsAsync());
        }
        var rerolled=Row(WeaponId);
        Check.Equal(attached.Attributes,rerolled.Attributes);
        Check.True(!attached.Raw119.AsSpan(114,2).SequenceEqual(rerolled.Raw119.AsSpan(114,2)));
        await Reopen();
        Check.True(LocalItemRules.Same(rerolled,Row(WeaponId)));
        var separate=new PacketWriter(8).U16(weapon.Slot).U32(WeaponId).U8(0).U8(0).Bytes();
        await Send(1739,separate,true,15);
        string separated=await f.ReadFactsAsync();
        await Send(1739,separate,false,4);
        Check.Equal(separated,await f.ReadFactsAsync());
        await Reopen();
        Check.Equal(weapon.InstanceId,Row(WeaponId).InstanceId);
        Check.True(Row(WeaponId).Attributes.Amalgamation is null);
        Check.Bytes(weapon.Raw119.ToArray(),Row(WeaponId).Raw119.ToArray());
        Check.Equal(1u,Row(ScentId).Count);
        Check.Equal(4u,Row(PetalId).Count);
        Check.Equal(gold,f.Assets.Gold);
    }
}
