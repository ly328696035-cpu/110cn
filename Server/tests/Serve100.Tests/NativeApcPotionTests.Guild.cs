using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static partial class NativeApcPotionTests
{
    private static readonly DateTimeOffset GuildTime=DateTimeOffset.FromUnixTimeSeconds(1798556000);
    private static readonly (uint Item,uint Actor,byte ApcLevel,byte Minimum,uint Coins)[] GuildDolls=
        [(490016162,5409,70,60,10),(490016163,1303,85,80,20)];

    private static async Task GuildResources(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var actors=provider.ReadIndex("aicharacter",provider.BudgetPolicy.MaxListBytes).Entries;
        var scripts=provider.ReadIndex("stackable",provider.BudgetPolicy.MaxListBytes).Entries;
        foreach(var (id,actor,level,minimum,coins) in GuildDolls)
        {
            Check.True(provider.ReadText(actors[actor],provider.BudgetPolicy.MaxScriptBytes).Length>0);
            string text=provider.ReadText(scripts[id],provider.BudgetPolicy.MaxScriptBytes);
            var definition=items.GetPotion(id)!;var template=items.Get(id)!;
            Check.True(definition is {Client110DungeonOnly:true,WeeklyDeletionDay:4,PreserveStack:false});
            Check.Equal(new LocalPotionNativeApcSummon(actor,level,900000,1),definition.NativeApcSummon!);
            Check.Equal(minimum,definition.MinimumLevel);
            Check.True(!LocalPotionNativeApcSummon.IsCraftedDoll(id));
            var catalog=new LocalPvfPotionCatalog(code=>code==actor);
            Check.True(!catalog.Prepare(template,text));
            Check.True(!new LocalPvfPotionCatalog(_=>false).Prepare(template,text,true));
            Check.True(catalog.Prepare(template,text,true));
            foreach(string bad in new[]{
                text.Replace("`[guildmember]`","`[all]`"),text.Replace("action usable condition","flavor text"),
                text.Replace("`weekly` 50","`daily` 50"),text.Replace("[/purchase limit]",""),
                text.Replace($"490011648 {coins}","490011648 1"),text.Replace("[/need material]",""),
                text.Replace($"{actor} {level} {level}",$"{actor} 60 60"),text.Replace($"{actor} {level}",$"8888 {level}"),
                text.Replace("weekly delete item","daily delete item"),text.Replace("900000 1","300000 1"),
                text+"\n[action usable condition]\n`[guildmember]`\n",
                text+"\n[hp recovery]\n`+` 180 1000 `myself`\n",
                text+"\n[action usable place]\n`[dungeon]`\n[/action usable place]\n"})
            {
                Check.True(text!=bad);
                Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,bad,true));
            }
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template with {WeeklyDeletionDay=null},text,true));
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template with {TemplateId=2600029},text,true));
            await SharedDollRefusal(template,items,GuildTime.ToUnixTimeMilliseconds());
        }
    }

    private static void CheckGuildUse(LocalAccountSnapshot account,LocalAssetsSnapshot assets,LocalPotionUseCommand request,
        LocalPotionDefinition definition,long now,LocalDungeonState run)
    {
        var hero=account.Selected!;var guild=hero.Gameplay.Guild!;
        LocalAccountSnapshot As(LocalGuildMembership? member,byte level)
        {
            var current=hero with {Level=level,Gameplay=hero.Gameplay with {Guild=member}};
            return account with {Selected=current,Characters=[current]};
        }
        var source=LocalItemRules.All(assets).Single(row=>row.Template.TemplateId==request.TemplateId);
        foreach(var bad in new LocalGuildMembership?[]{null,guild with {Id=0},guild with {Id=uint.MaxValue},
            guild with {Grade=0},guild with {Grade=6}})
            Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(As(bad,110),assets,request,definition,now,run));
        Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(As(guild,(byte)(definition.MinimumLevel-1)),assets,request,definition,now,run));
        var recruit=As(guild with {Grade=5},definition.MinimumLevel);
        var plan=LocalPotionRules.Plan(recruit,assets,request,definition,now,run);
        Check.Equal(1u,LocalItemRules.All(plan.Assets).Single(r=>r.InstanceId==source.InstanceId).Count);
        foreach(var bad in new[]{definition with {Client110DungeonOnly=false},definition with {PreserveStack=true},
            definition with {AcquisitionTemplate=source.Template with {StackLimit=1}},definition with {WeeklyDeletionDay=null}})
            Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,assets,request,bad,now,run));
        long deadline=source.Attributes.ExpiresAt!.Value*1000;
        _=LocalPotionRules.Plan(account,assets,request,definition,deadline-1,run);
        Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,assets,request,definition,deadline,run));
    }

    private static async Task GuildStorage(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog=new LocalCommerceCatalog(provider);catalog.Prepare();
        var items=new LocalPvfItemTemplates(provider);
        const uint npc=400001061,shop=241,coin=490011648;
        Check.Equal(npc,catalog.ResolveShopOwnerNpc(shop));
        foreach(var (id,_,_,_,coins) in GuildDolls)
        {
            await using var f=await QuestCinematicTests.Fixture.CreateMySql();
            await f.Position(38,0,200,200);
            await f.Save(f.Account.Selected! with {Level=110});
            var store=(MySqlStateStore)f.EntryStore;
            var cost=new LocalGuildDefinition(300000,new string('A',64));store.BindGuildDefinition(cost);
            var seed=LocalAssetMutations.PlanChange(f.Account,f.Assets,[],[],new(Gold:cost.CreationGold));
            using(var write=await store.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,seed,default))
            {write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;}
            using(var create=await store.PrepareGuildCreateAsync(f.Account,f.Assets,"Dolls",cost,default))
            {create.Commit();f.Account=create.ProposedAccount;f.Assets=create.ProposedAssets;}
            var offer=catalog.ResolveNpc(f.Account.Selected!,npc,shop,id);
            var payment=offer.Purchase!.Payments.Single();
            Check.Equal(coin,payment.Template.TemplateId);Check.Equal(coins,payment.Count);
            Check.True(offer.Purchase.Limit is {Account:false,Period:LocalCashPurchasePeriod.Weekly,Count:50});
            var funded=LocalAssetMutations.PlanGrant(f.Account,f.Assets,LocalGiftBoxRules.Grant(payment.Template,coins*3,GuildTime));
            using(var write=await store.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,funded,default))
            {write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;}
            var commerce=new LocalCommerceExecutor(f.AssetsStore,catalog,items,new FoundationExecutor(),clock:()=>GuildTime);
            await NpcPurchaseTests.Buy(f,commerce,new(20,id,2,npc,shop));
            uint CoinsLeft()=>LocalItemRules.All(f.Assets).Single(i=>i.Template.TemplateId==coin).Count;
            Check.Equal(coins,CoinsLeft());
            var count=f.Account.Selected!.Gameplay.NpcPurchases[id];
            Check.Equal(2u,count.Count);
            await f.Reconnect(Guid.NewGuid());
            await UseStoredDoll(f,id,items,GuildTime.ToUnixTimeMilliseconds());
            await f.Reconnect(Guid.NewGuid());
            Check.Equal(coins,CoinsLeft());
            Check.Equal(count,f.Account.Selected!.Gameplay.NpcPurchases[id]);
            Check.True(!LocalItemRules.All(f.Assets).Any(i=>i.Template.TemplateId==id));
        }
    }
}
