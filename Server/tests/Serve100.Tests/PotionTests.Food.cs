using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private static Task FoodMetadata()
    {
        var template=Template(910025);
        string Food(string group,string body)=>body.Replace("`potion`","`"+group+"`");
        foreach(string group in new[]{"food","animal stuff","food etc"})
        {
            var text=Food(group,Text());
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,text));
            Check.Equal(LocalPvfPotionCatalog.Parse(template,Text(),true),LocalPvfPotionCatalog.Parse(template,text,true));
            foreach(string extra in new[]{"[appendage group]\n1\n","[effect maintenance]\n1 1 1 0\n",
                "[active status recovery]\n`any` 10 `myself`\n","[quick slot auto use item]\n1 1\n",
                "[my status]\n`sleep` 10\n","[action type]\n`[add fatigue]` 1\n",
                "[stat change]\n`+` 3 `unknown`\n[/stat change]\n[stat change duration]\n20 `myself`\n"})
                Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,text+extra,true));
            foreach(string bad in new[]{Food(group,Text("")),text.Replace("`myself`","`party`"),
                text.Replace("`[waste]` 4","`[waste]` 5"),text.Replace("180 1000","-1 1000")})
                Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,bad,true));
        }
        return Task.CompletedTask;
    }

    private static Task FoodRewards(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var boxes=new LocalPvfGiftBoxCatalog(provider);
        boxes.Prepare([2680493,2680542,10015494]);
        var time=DateTimeOffset.FromUnixTimeSeconds(1_798_556_000);
        long now=time.ToUnixTimeMilliseconds();
        var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("hp_max",100000).Add("mp_max",100000));
        var c=new LocalCharacter(1,0,"Food",0,110,0,1,stats,38,0,200,200,1,0,Hash)
        {
            Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500}}
        };
        var account=new LocalAccountSnapshot("local",Guid.NewGuid(),1,LocalEntryPhase.TownReady,[c],c);
        var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,c.Id,c.Revision,[]);
        static LocalAssetsSnapshot Stored(LocalAssetsSnapshot plan)=>plan with
        {
            Items=plan.Items.Select(row=>row.InstanceId==Guid.Empty?row with {InstanceId=Guid.NewGuid()}:row).ToImmutableArray()
        };
        void Open(uint id,uint target,uint count,uint hp,uint mp,uint duration,int amount,string key)
        {
            var box=boxes.Get(id)!;
            var ready=Stored(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(box.Template,1,time)));
            var opened=LocalGiftBoxRules.Plan(account,ready,ready.Items.Single().Slot,[],box,time,random:_=>0);
            var bag=Stored(opened.Assets);
            Check.True(!bag.Items.Any(x=>x.Template.TemplateId==id));
            var source=bag.Items.Single(x=>x.Template.TemplateId==target);
            Check.Equal(count,source.Count);
            var def=items.GetPotion(target)!;
            Check.Equal(source.Template.ResourceHash,def.ResourceHash);
            if(duration>0)
            {
                var buff=def.NativeSelfStatChanges!;
                Check.Equal(duration,buff.DurationMilliseconds);
                Check.Equal(4,buff.Changes.Length);
                Check.True(buff.Changes.All(x=>x.Amount==amount&&!x.Percent));
            }
            else Check.True(def.NativeSelfStatChanges is null);
            var used=LocalPotionRules.Plan(account,bag,new(10,source.Slot,0,123,target),def,now);
            Check.Equal(hp,used.Character.Gameplay.Progression.Hp);
            Check.Equal(mp,used.Character.Gameplay.Progression.Mp);
            Check.Equal(c.Stats,used.Character.Stats);
            Check.Equal(now+(duration==0?10000:1000),used.Character.Gameplay.PotionCooldowns[key]);
            Check.Equal(count-1,used.Assets.Items.SingleOrDefault(x=>x.InstanceId==source.InstanceId)?.Count??0);
            foreach(var other in bag.Items.Where(x=>x.InstanceId!=source.InstanceId))
                Check.Equal(other,used.Assets.Items.Single(x=>x.InstanceId==other.InstanceId));
        }
        Open(2680493,2680503,10,1000,500,30000,35,"group:10");
        Open(2680542,2680541,3,1000,25500,90000,20,"group:10");
        Open(10015494,1095,1,18000,500,0,0,"item:1095");
        Check.Equal(new LocalPotionRecovery(false,1280,1000),items.GetPotion(10089505)!.Hp);
        Check.Equal(new LocalPotionRecovery(false,950,1000),items.GetPotion(10089506)!.Mp);
        Check.Equal(new LocalPotionNativeStatChange(LocalPotionNativeStat.MagicalDefense,45),
            items.GetPotion(1069)!.NativeSelfStatChanges!.Changes.Single());
        foreach(uint id in new uint[]{1011,1047,1068,1070,1072,1097,10002624})
            Check.True(items.GetPotion(id) is null);
        return Task.CompletedTask;
    }

    private static async Task FoodUse(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        await using var db=await MySqlTestDatabase.CreateAsync();
        await using var f=await Fixture.CreateMySql(db);
        var before=f.F.Account.Selected!;
        var grants=new uint[]{1002,1003,1048,1095}.Select(id=>new LocalAssetGrant(items.Get(id)!,2,new(0,0))).ToArray();
        var granted=LocalAssetsRules.PlanGrant(f.F.Account,f.F.Assets,grants);
        using(var write=await f.F.AssetsStore.PrepareGameplayChangeAsync(f.F.Account,f.F.Assets,before,granted,default))
        {write.Commit();f.F.Account=write.ProposedAccount;f.F.Assets=write.ProposedAssets;}
        await f.F.Reconnect(Guid.NewGuid());
        f.PotionCatalog=new LocalPvfItemTemplates(provider);
        var steak=f.Request(1003);
        await f.Apply(LocalPotionStatus.Used,steak);
        await f.Apply(LocalPotionStatus.Replay,steak);
        Check.Equal(8400U,f.F.Account.Selected!.Gameplay.Progression.Hp);
        await f.Apply(LocalPotionStatus.Used,f.Request(1002,322));
        await f.F.Reconnect(Guid.NewGuid());f.Replay=null;
        var after=f.F.Account.Selected!;
        Check.Equal(8400U,after.Gameplay.Progression.Hp);
        Check.Equal(2700U,after.Gameplay.Progression.Mp);
        Check.Equal(1U,f.Count(1003));Check.Equal(1U,f.Count(1002));
        foreach(string key in new[]{"group:0","group:1"})Check.Equal(f.Now+10000,after.Gameplay.PotionCooldowns[key]);
        f.Now+=9999;
        await f.Apply(LocalPotionStatus.Rejected,f.Request(1048,323));
        Check.Equal(2U,f.Count(1048));
        await f.Apply(LocalPotionStatus.Used,f.Request(1095,324));
        Check.Equal(f.Now+10000,f.F.Account.Selected!.Gameplay.PotionCooldowns["item:1095"]);
        f.Now++;
        await f.Apply(LocalPotionStatus.Used,f.Request(1048,325));
        await f.F.Reconnect(Guid.NewGuid());
        after=f.F.Account.Selected!;
        Check.Equal(1U,f.Count(1095));Check.Equal(1U,f.Count(1048));
        Check.Equal(10000U,after.Gameplay.Progression.Hp);
        Check.Equal(2700U,after.Gameplay.Progression.Mp);
        Check.Equal(f.Now+10000,after.Gameplay.PotionCooldowns["group:0"]);
        Check.Equal(f.Now+9999,after.Gameplay.PotionCooldowns["item:1095"]);
    }
}
