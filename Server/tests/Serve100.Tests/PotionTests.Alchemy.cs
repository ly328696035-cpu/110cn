using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private static Task AlchemyGifts(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var boxes=new LocalPvfGiftBoxCatalog(provider);
        boxes.Prepare([10092437,10092442,10319945,490001382]);
        var index=provider.ReadIndex("stackable",provider.BudgetPolicy.MaxListBytes).Entries;
        var time=DateTimeOffset.FromUnixTimeSeconds(1798556000);
        long now=time.ToUnixTimeMilliseconds();
        var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("hp_max",10000).Add("mp_max",8000));
        var actor=new LocalCharacter(1,0,"Gift",0,110,0,1,stats,38,0,200,200,1,0,Hash)
        {
            Gameplay=LocalGameplayProfile.Empty with {Initialized=true,
                Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500}}
        };
        var account=new LocalAccountSnapshot("local",Guid.NewGuid(),1,LocalEntryPhase.TownReady,[actor],actor);
        var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,actor.Id,actor.Revision,[]);
        void Use(uint id,LocalAssetsSnapshot bag,uint hp,uint mp,uint group,byte level)
        {
            var source=bag.Items.Single(x=>x.Template.TemplateId==id);
            var potion=items.GetPotion(id)??throw new InvalidDataException($"Missing alchemist gift {id}");
            Check.Equal(level,potion.MinimumLevel);
            Check.Equal(source.Template.ResourceHash,potion.ResourceHash);
            Check.Equal<uint?>(id==10092380?70U:null,potion.NativeAnyStatusRecoveryLevel);
            var hero=actor with {Level=level};
            var atLevel=account with {Characters=[hero],Selected=hero};
            var request=new LocalPotionUseCommand(10,source.Slot,0,123,id);
            if(level>1)
            {
                var low=actor with {Level=(byte)(level-1)};
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account with {Characters=[low],Selected=low},bag,request,potion,now));
            }
            var used=LocalPotionRules.Plan(atLevel,bag,request,potion,now);
            Check.Equal(hp,used.Character.Gameplay.Progression.Hp);
            Check.Equal(mp,used.Character.Gameplay.Progression.Mp);
            Check.Equal(actor.Stats,used.Character.Stats);
            Check.Equal(now+10000,used.Character.Gameplay.PotionCooldowns["group:"+group]);
            Check.True(!used.Assets.Items.Any(x=>x.InstanceId==source.InstanceId));
            foreach(var other in bag.Items.Where(x=>x.InstanceId!=source.InstanceId))
                Check.Equal(other,used.Assets.Items.Single(x=>x.InstanceId==other.InstanceId));
        }
        foreach(uint boxId in new uint[]{10092437,10092442,10319945,490001382})
        {
            var box=boxes.Get(boxId)!;
            var ready=Stored(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(box.Template,1,time)));
            uint[] targets=boxId==490001382?[490001378,490001379]:[10092376,10092377,10092380];
            foreach(uint id in targets)
            {
                var entries=box.RandomPools[0].Entries;
                var row=entries.Single(r=>r.Reward.TemplateId==id);
                Check.True(row.Weight>0);
                ulong offset=entries.TakeWhile(x=>x!=row).Aggregate(0UL,(sum,x)=>sum+x.Weight);
                int draw=0;
                var opened=LocalGiftBoxRules.Plan(account,ready,ready.Items.Single().Slot,[],box,time,
                    random:_=>draw++==0?offset:0);
                var bag=Stored(opened.Assets);
                Check.True(!bag.Items.Any(x=>x.Template.TemplateId==boxId));
                Use(id,bag,id is 10092376 or 490001378?4000U:1000U,
                    id switch {10092377=>2900U,490001379=>8000U,_=>500U},
                    id switch {10092376 or 490001378=>0U,10092380=>10U,_=>1U},boxId==490001382?(byte)55:(byte)1);
            }
        }
        var combined=items.Get(2682621)!;
        Use(2682621,Stored(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(combined,1,time))),4000,2900,0,1);
        var text=provider.ReadText(index[2682621],provider.BudgetPolicy.MaxScriptBytes);
        Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(combined,text));
        foreach(string bad in new[]{text.Replace("`[alchemist]`","`[doll_controller]`"),text.Replace("`myself`","`party`"),
            text.Replace("[mp recovery]","[explain]"),text.Replace("`[waste]` 0","`[waste]` 4"),
            text+"\n[active status recovery]\n`any` 70 `myself`\n",text+"\n[effect maintenance]\n1 1 1 0\n",
            text+"\n[stat change]\n`+` 1 `move speed`\n[/stat change]\n[stat change duration]\n10 `myself`\n"})
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(combined,bad,true));
        foreach(uint id in new uint[]{10154551,10154552,10161071,10161072})
            Check.True(items.GetPotion(id) is null);
        return Task.CompletedTask;
    }

    private static async Task AlchemyGiftUse(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        await using var db=await MySqlTestDatabase.CreateAsync();
        await using var f=await Fixture.CreateMySql(db);
        await f.GrantPairs(items,2682621,10092376,10092377,10092380);
        await f.F.Reconnect(Guid.NewGuid());
        f.PotionCatalog=new LocalPvfItemTemplates(provider);
        var use=f.Request(2682621);
        await f.Apply(LocalPotionStatus.Used,use);
        await f.Apply(LocalPotionStatus.Replay,use);
        await f.Apply(LocalPotionStatus.Used,f.Request(10092380,322));
        await f.F.Reconnect(Guid.NewGuid());f.Replay=null;
        var saved=f.F.Account.Selected!.Gameplay;
        Check.Equal(4000U,saved.Progression.Hp);Check.Equal(2900U,saved.Progression.Mp);
        Check.Equal(f.Now+10000,saved.PotionCooldowns["group:10"]);
        Check.Equal(1U,f.Count(2682621));Check.Equal(1U,f.Count(10092380));
        f.Now+=9999;
        await f.Apply(LocalPotionStatus.Rejected,f.Request(10092376,323));
        await f.Apply(LocalPotionStatus.Used,f.Request(10092377,324));
        f.Now++;
        await f.Apply(LocalPotionStatus.Used,f.Request(10092376,325));
        await f.F.Reconnect(Guid.NewGuid());
        Check.Equal(1U,f.Count(10092376));Check.Equal(1U,f.Count(10092377));
        Check.Equal(7000U,f.F.Account.Selected!.Gameplay.Progression.Hp);
        Check.Equal(5300U,f.F.Account.Selected!.Gameplay.Progression.Mp);
    }
}
