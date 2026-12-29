using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private static Task ExchangeMetadata()
    {
        var template=Template(910024);
        string Cost(string pairs)=>"[need material]\n"+pairs+"\n[/need material]\n";
        string valid=Cost("3037 1");
        var ordinary=LocalPvfPotionCatalog.Parse(template,Text(),true);
        foreach(string cost in new[]{valid,Cost("3037 1\n3038 2")})
            Check.Equal(ordinary,LocalPvfPotionCatalog.Parse(template,Text()+cost,true));
        Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,Text()+valid));
        foreach(string pairs in new[]{"","0 1","3037 0","3037 -1","3037 4294967296","3037 1 2",
            "3037 1 3038 2 3039 1","3037 1 3037 2","910024 1","1 30","2 30","10002606 1"})
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,Text()+Cost(pairs),true));
        foreach(string extra in new[]{"[need material]\n3037 1\n","[/need material]\n",valid+"1\n",valid+valid,
            Cost("3037 1\n[price]\n4"),valid+"[action type]\n`[add fatigue]` 10\n",
            valid+"[action usable place]\n`[dungeon]` `[dont use assult]`\n[/action usable place]\n",
            valid+"[mp recovery]\n`+` -1 1000 `myself`\n",valid+"[my status]\n`sleep` 10\n",
            valid+"[stat change]\n`+` 3 `unsupported`\n[/stat change]\n[stat change duration]\n10 `myself`\n"})
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,Text()+extra,true));
        return Task.CompletedTask;
    }

    private static Task EventRecovery(string pvf,string profile)
    {
        const string marker="[item category]\n`event`\n[/item category]\n";
        const string restricted="[item category]\n`disible limit dungeon`\n[/item category]\n";
        var sample=Template(910026);
        var single=LocalPvfPotionCatalog.Parse(sample,Text()+marker,true);
        Check.Equal(single,LocalPvfPotionCatalog.Parse(sample,Text()+marker+marker,true));
        Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(sample,Text()+marker+marker));
        foreach(var bad in new[]{marker+restricted,restricted+marker,marker+marker+marker,marker+"[/item category]\n",
            marker+"[item category]\n`event`\n",marker+marker+"1\n",marker+marker.Replace("`event`","`gift`"),
            marker.Replace("`event`","`event`\n[price]\n1"),marker+marker+"[limit dungeon]\n4000\n[/limit dungeon]\n"})
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(sample,Text()+bad,true));

        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        const uint id=490017171;
        var template=items.Get(id)!;
        var potion=items.GetPotion(id)!;
        Check.Equal(999U,potion.NativeAnyStatusRecoveryLevel!.Value);
        Check.Equal(new LocalPotionRecovery(true,30,500),potion.Hp);
        Check.Equal(potion.Hp,potion.Mp);
        var (account,assets,expiry)=TimedConsumable(template,template.ResourceExpiration!.Value-86400);
        var use=new LocalPotionUseCommand(1,65,0,1,id);
        Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,assets,use,potion,expiry));
        var result=LocalPotionRules.Plan(account,assets,use,potion,expiry-1);
        Check.Equal(1900U,result.Character.Gameplay.Progression.Hp);
        Check.Equal(1100U,result.Character.Gameplay.Progression.Mp);
        Check.Equal(expiry-1+10000,result.Character.Gameplay.PotionCooldowns["group:2"]);
        Check.Equal(1U,result.Assets.Items.Single().Count);
        Check.Equal(assets.Items.Single().Attributes.ExpiresAt,result.Assets.Items.Single().Attributes.ExpiresAt);
        return Task.CompletedTask;
    }

    private static Task ShopPotions(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog=new LocalCommerceCatalog(provider);
        catalog.Prepare();
        var items=new LocalPvfItemTemplates(provider);
        var time=DateTimeOffset.FromUnixTimeSeconds(1_798_556_000);
        long now=time.ToUnixTimeMilliseconds();
        var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("hp_max",100000).Add("mp_max",100000));
        var buyer=new LocalCharacter(1,0,"Shop",0,110,0,1,stats,38,0,200,200,1,0,Hash)
        {
            Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500}}
        };
        var account=new LocalAccountSnapshot("local",Guid.NewGuid(),1,LocalEntryPhase.TownReady,[buyer],buyer);
        var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,buyer.Id,buyer.Revision,[]);
        static LocalAssetsSnapshot Stored(LocalAssetsSnapshot plan)=>plan with
        {
            Items=plan.Items.Select(row=>row.InstanceId==Guid.Empty?row with {InstanceId=Guid.NewGuid()}:row).ToImmutableArray()
        };
        void BuyAndUse(uint npc,uint shop,uint id,uint material,uint count,uint hp,uint mp,string key,int changes=0,uint duration=30000)
        {
            var offer=catalog.ResolveNpc(buyer,npc,shop,id);
            var rule=offer.Purchase!;
            var proof=new LocalNpcPurchaseProof(new(1,id,2,npc,shop),time,0);
            Check.Throws<InvalidDataException>(()=>LocalNpcPurchaseRules.Plan(account,empty,proof,catalog));
            var ready=empty;
            if(material==0)
            {
                Check.True(rule.Payments.IsEmpty);
                Check.Equal(count,offer.UnitPrice);
                ready=empty with {Gold=count*3};
            }
            else
            {
                var payment=rule.Payments.Single();
                Check.Equal(material,payment.Template.TemplateId);
                Check.Equal(count,payment.Count);
                Check.Equal(0U,offer.UnitPrice);
                ready=Stored(LocalAssetMutations.PlanGrant(account,empty,[LocalGiftBoxRules.Grant(payment.Template,count*3,time)]));
            }
            var purchase=LocalNpcPurchaseRules.Plan(account,ready,proof,catalog);
            LocalNpcPurchaseRules.Validate(account,ready,purchase.Character,purchase.Assets,proof,catalog);
            var bag=Stored(purchase.Assets);
            var slot=bag.Items.Single(item=>item.Template.TemplateId==id);
            var left=bag.Items.SingleOrDefault(item=>item.Template.TemplateId==material);
            if(material!=0)Check.Equal(count,left!.Count);
            Check.Equal(ready.Gold-2L*offer.UnitPrice,bag.Gold);
            Check.Equal(2U,slot.Count);
            var def=items.GetPotion(id);
            Check.True(def is not null,$"Missing 110CN potion {id} sold in shop {shop}");
            Check.Equal(slot.Template.ResourceHash,def!.ResourceHash);
            Check.Equal(changes,def.NativeSelfStatChanges?.Changes.Length??0);
            if(changes!=0)Check.Equal(duration,def.NativeSelfStatChanges!.DurationMilliseconds);
            var request=new LocalPotionUseCommand(10,slot.Slot,0,123,id);
            var used=LocalPotionRules.Plan(account,bag,request,def,now);
            Check.Equal(hp,used.Character.Gameplay.Progression.Hp);
            Check.Equal(mp,used.Character.Gameplay.Progression.Mp);
            Check.Equal(buyer.Stats,used.Character.Stats);
            Check.Equal(now+10000,used.Character.Gameplay.PotionCooldowns[key]);
            Check.Equal(1U,used.Assets.Items.Single(item=>item.InstanceId==slot.InstanceId).Count);
            if(left is not null)Check.Equal(left,used.Assets.Items.Single(item=>item.InstanceId==left.InstanceId));
            Check.Equal(bag.Gold,used.Assets.Gold);
            var updated=account with {Characters=[used.Character],Selected=used.Character};
            Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(updated,used.Assets,request,def,now+9999));
            var last=LocalPotionRules.Plan(updated,used.Assets,request,def,now+10000);
            Check.True(!last.Assets.Items.Any(item=>item.InstanceId==slot.InstanceId));
            if(left is not null)Check.Equal(left,last.Assets.Items.Single(item=>item.InstanceId==left.InstanceId));
            Check.Equal(bag.Gold,last.Assets.Gold);
        }
        BuyAndUse(56,29,1234,3269,12,1000,30000,"item:1234");
        BuyAndUse(56,29,1235,3269,12,30500,500,"item:1235");
        BuyAndUse(12,16,4847,10089091,1,16200,500,"group:0");
        BuyAndUse(12,16,4848,10089091,1,1000,12300,"group:1");
        BuyAndUse(564,249,10000047,10163959,2,31000,30500,"group:10");
        foreach(var (npc,shop) in new[]{(564U,249U),(592U,251U)})
        {
            BuyAndUse(npc,shop,10000048,10163959,2,31000,500,"group:10",4);
            BuyAndUse(npc,shop,10000049,10163959,2,1000,30500,"group:10",3);
            BuyAndUse(npc,shop,10088632,10163959,2,1000,500,"group:10",3);
            BuyAndUse(npc,shop,10088636,10163959,2,1000,500,"group:10",2);
        }
        BuyAndUse(301,82,10088632,10163959,2,1000,500,"group:10",3);
        foreach(uint id in new uint[]{1026,1029})
        {
            BuyAndUse(144,94,id,0,2000,1000,500,"group:10",1,600000);
            BuyAndUse(100001878,100000803,id,0,2000,1000,500,"group:10",1,600000);
        }
        foreach(uint id in new uint[]{1020,1021,1022,1023})
            BuyAndUse(3,84,id,0,2000,1000,500,"group:10",1,60000);
        foreach(uint id in new uint[]{1024,10333273})
            Check.Equal(new LocalPotionNativeStatChange(LocalPotionNativeStat.AllElementalResistance,id==1024?15:30),
                items.GetPotion(id)!.NativeSelfStatChanges!.Changes.Single());
        foreach(uint id in new uint[]{1027,1028,1030,10088630,10088635,10088699})
            Check.True(items.GetPotion(id) is null);
        return Task.CompletedTask;
    }

    private static async Task ExchangeBoosterUse(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        await using var db=await MySqlTestDatabase.CreateAsync();
        await using var f=await Fixture.CreateMySql(db);
        var before=f.F.Account.Selected!;
        var grants=new uint[]{10000048,10000049}.Select(id=>new LocalAssetGrant(items.Get(id)!,2,new(0,0))).ToArray();
        var granted=LocalAssetsRules.PlanGrant(f.F.Account,f.F.Assets,grants);
        using(var write=await f.F.AssetsStore.PrepareGameplayChangeAsync(f.F.Account,f.F.Assets,before,granted,default))
        {write.Commit();f.F.Account=write.ProposedAccount;f.F.Assets=write.ProposedAssets;}
        await f.F.Reconnect(Guid.NewGuid());
        f.PotionCatalog=new LocalPvfItemTemplates(provider);
        Check.Equal(0U,f.Count(10163959));
        var command=f.Request(10000048);
        string facts=await f.F.ReadFactsAsync();
        var old=f.F.Assets;
        await f.F.ExecuteMySqlAsync("CREATE TRIGGER reject_booster BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='booster rollback'");
        try
        {
            await f.Apply(LocalPotionStatus.PersistenceFailure,command);
            Check.Equal(facts,await f.F.ReadFactsAsync());
            Check.True(LocalItemRules.SameAssets(old,await f.F.AssetsStore.ReadAssetsAsync(f.F.Account,default)));
        }
        finally{await f.F.ExecuteMySqlAsync("DROP TRIGGER reject_booster");}
        await f.Apply(LocalPotionStatus.Used,command);
        await f.Apply(LocalPotionStatus.Replay,command);
        Check.Equal(1U,f.Count(10000048));
        await f.F.Reconnect(Guid.NewGuid());f.Replay=null;
        f.Now+=9999;
        await f.Apply(LocalPotionStatus.Rejected,f.Request(10000049,322));
        Check.Equal(2U,f.Count(10000049));
        f.Now++;
        await f.Apply(LocalPotionStatus.Used,f.Request(10000049,323));
        await f.F.Reconnect(Guid.NewGuid());
        var after=f.F.Account.Selected!;
        Check.Equal(1U,f.Count(10000048));Check.Equal(1U,f.Count(10000049));
        Check.Equal(4000U,after.Gameplay.Progression.Hp);
        Check.Equal(2900U,after.Gameplay.Progression.Mp);
        Check.Equal(f.Now+10000,after.Gameplay.PotionCooldowns["group:10"]);
        Check.True(before.Stats.Values.OrderBy(x=>x.Key).SequenceEqual(after.Stats.Values.OrderBy(x=>x.Key)));
    }
}
