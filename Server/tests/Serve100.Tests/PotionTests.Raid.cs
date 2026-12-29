using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private static readonly uint[] RaidSupplies=[10312384,10312387,10312388,10308799,10312390,490021208,10336075,10336076];

    private static Task RaidSupplyResources(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var stackables=provider.ReadIndex("stackable",provider.BudgetPolicy.MaxListBytes).Entries;
        var dungeons=provider.ReadIndex("dungeon",provider.BudgetPolicy.MaxListBytes).Entries;
        var commerce=new LocalCommerceCatalog(provider);commerce.Prepare();
        var time=DateTimeOffset.FromUnixTimeSeconds(1798556000);
        long now=time.ToUnixTimeMilliseconds();
        var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("hp_max",10000).Add("mp_max",8000));
        var actor=new LocalCharacter(1,0,"Raider",0,110,0,1,stats,38,0,200,200,1,0,Hash)
            {Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500}}};
        var account=new LocalAccountSnapshot("local",Guid.NewGuid(),1,LocalEntryPhase.TownReady,[actor],actor);
        var before=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,actor.Id,actor.Revision,[]){Gold=100000};
        var prepared=new LocalPvfPotionCatalog();
        foreach(uint id in RaidSupplies)
        {
            var raw=provider.ReadText(stackables[id],provider.BudgetPolicy.MaxScriptBytes).Replace("\r","");
            var template=items.Get(id)!;
            var def=items.GetPotion(id);
            Check.True(def is not null,$"Missing weekly raid supply {id}");
            Check.True(prepared.Prepare(template,raw,true)&&prepared.Prepare(template,raw,true));
            Check.Equal((byte)6,def!.WeeklyDeletionDay!.Value);
            var script=new GiftResourceScript(raw);
            uint[] allowed=GiftResourceScript.Integers(script.Section("action usable dungeon"));
            Check.Equal(id switch {10312384 or 10312387=>35,490021208=>31,10336075 or 10336076=>17,_=>30},allowed.Length);
            Check.True(allowed.All(map=>dungeons.ContainsKey((int)map))&&def.Dungeons.SetEquals(allowed));
            (uint npc,uint shop)=id switch
            {
                10312384 or 10312387=>(626U,305U),10308799=>(20480U,400000054U),
                10312388 or 10312390=>(100000095U,100000035U),490021208=>(100000768U,400000183U),
                _=>(100001789U,100000684U)
            };
            uint price=id switch {10308799 or 10312387 or 10312390=>1000U,10336075=>8000U,_=>5000U};
            var proof=new LocalNpcPurchaseProof(new(1,id,2,npc,shop),time,0);
            var sale=LocalNpcPurchaseRules.Plan(account,before,proof,commerce);
            LocalNpcPurchaseRules.Validate(account,before,sale.Character,sale.Assets,proof,commerce);
            Check.Equal(before.Gold-price*2,sale.Assets.Gold);
            var slot=sale.Assets.Items.Single() with {InstanceId=Guid.NewGuid()};
            Check.True(slot.Attributes.ExpiresAt>time.ToUnixTimeSeconds()&&slot.Template.WeeklyDeletionDay==6);
            var bag=sale.Assets with {Items=[slot]};
            var use=new LocalPotionUseCommand(10,slot.Slot,0,123,id);
            var run=PotionRoom(account,allowed[0]);
            foreach(var scene in new LocalDungeonState?[]{null,PotionRoom(account,1),PotionRoom(account,5000),
                PotionRoom(account,291100383),run with {InitializedRooms=[]},run with {DungeonCleared=true}})
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def,now,scene));
            foreach(uint map in allowed)
            {
                var result=LocalPotionRules.Plan(account,bag,use,def,now,PotionRoom(account,map));
                Check.Equal(1U,result.Assets.Items.Single().Count);
                Check.Equal(bag.Gold,result.Assets.Gold);
                Check.Equal(slot.Attributes.ExpiresAt!.Value,result.Assets.Items.Single().Attributes.ExpiresAt!.Value);
                bool heal=id is 10312384 or 10312388 or 490021208 or 10336076;
                Check.Equal(heal?4000U:1000U,result.Character.Gameplay.Progression.Hp);
                Check.Equal(heal?2900U:500U,result.Character.Gameplay.Progression.Mp);
                Check.Equal(stats,result.Character.Stats);
                Check.Equal(now+(id==10336075?60000:10000),result.Character.Gameplay.PotionCooldowns["group:"+def.CooldownGroup]);
            }
            foreach(var forged in new[]{def with {Dungeons=def.Dungeons.Add(5000)},def with {Dungeons=[]},
                def with {WeeklyDeletionDay=null},def with {CooldownGroup=99},def with {PreserveStack=true},
                def with {NativeAnyStatusRecoveryLevel=1},def with {Client110DungeonOnly=false}})
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,forged,now,run));
            string section=script.Section("action usable dungeon");
            foreach(string bad in new[]{raw.Replace(section,section+" 5000"),raw.Replace(section,section+" "+allowed[0]),
                raw.Replace(section,section.Replace(allowed[0].ToString(),"5000")),
                raw.Replace("[/action usable dungeon]",""),raw.Replace("`[dungeon]`","`[village]`")})
                Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,bad,true));
        }
        return Task.CompletedTask;
    }

    private static async Task RaidSupplyUsage(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        await using var db=await MySqlTestDatabase.CreateAsync();
        await using var f=await Fixture.CreateMySql(db);
        var c=f.F.Account.Selected!;
        // Start at 08:00 server time so the 10 s boundary cannot straddle the weekly reset.
        f.Now=new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1)).ToUnixTimeMilliseconds();
        var grants=new uint[]{10308799,10312390,10336076}.Select(id=>
            LocalGiftBoxRules.Grant(items.Get(id)!,2,DateTimeOffset.FromUnixTimeMilliseconds(f.Now))).ToArray();
        var bag=LocalAssetsRules.PlanGrant(f.F.Account,f.F.Assets,grants);
        using(var write=await f.F.AssetsStore.PrepareGameplayChangeAsync(f.F.Account,f.F.Assets,c,bag,default))
        {write.Commit();f.F.Account=write.ProposedAccount;f.F.Assets=write.ProposedAssets;}
        f.PotionCatalog=items;
        var request=f.Request(10308799);
        f.Run=PotionRoom(f.F.Account,5000);
        await f.Apply(LocalPotionStatus.Rejected,request);
        f.Run=PotionRoom(f.F.Account,4988);
        await f.Apply(LocalPotionStatus.Used,request);await f.Apply(LocalPotionStatus.Replay,request);
        await f.F.Reconnect(Guid.NewGuid());f.Replay=null;
        Check.Equal(1U,f.Count(10308799));
        f.Run=PotionRoom(f.F.Account,291100397);
        f.Now+=9999;
        await f.Apply(LocalPotionStatus.Rejected,f.Request(10312390,322));
        Check.Equal(2U,f.Count(10312390));
        f.Now++;
        await f.Apply(LocalPotionStatus.Used,f.Request(10312390,323));
        var box=f.Request(10336076,324);
        await f.Apply(LocalPotionStatus.Rejected,box);
        f.Run=PotionRoom(f.F.Account,100003149);
        var old=f.F.Assets;var facts=await f.F.ReadFactsAsync();
        await f.F.ExecuteMySqlAsync("CREATE TRIGGER reject_supplies BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='supply rollback'");
        try
        {
            await f.Apply(LocalPotionStatus.PersistenceFailure,box);
            Check.Equal(facts,await f.F.ReadFactsAsync());
            Check.True(LocalItemRules.SameAssets(old,await f.F.AssetsStore.ReadAssetsAsync(f.F.Account,default)));
        }
        finally{await f.F.ExecuteMySqlAsync("DROP TRIGGER reject_supplies");}
        await f.Apply(LocalPotionStatus.Used,box);await f.Apply(LocalPotionStatus.Replay,box);
        await f.F.Reconnect(Guid.NewGuid());
        Check.Equal(1U,f.Count(10312390));Check.Equal(1U,f.Count(10336076));
        var result=f.F.Account.Selected!.Gameplay;
        Check.Equal(4000U,result.Progression.Hp);Check.Equal(2900U,result.Progression.Mp);
        Check.Equal(f.Now+10000,result.PotionCooldowns["group:2"]);
        Check.Equal(f.Now+10000,result.PotionCooldowns["group:103"]);
    }
}
