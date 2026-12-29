using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private const string OnlyInDungeon="[action usable place]\n`[dungeon]`\n[/action usable place]\n";

    private static Task DungeonLocationMetadata()
    {
        var template=Template(11);
        var plain=LocalPvfPotionCatalog.Parse(template,Text(),true);
        Check.True(!plain.Client110DungeonOnly);
        foreach(var extra in new[]{"","[need material]\n3037 1\n[/need material]\n"})
        {
            var scoped=LocalPvfPotionCatalog.Parse(template,Text()+OnlyInDungeon+extra,true);
            Check.Equal(plain with {Client110DungeonOnly=true},scoped);
        }
        Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,Text()+OnlyInDungeon));
        foreach(string invalid in new[]{"[action usable place]\n`[dungeon]`\n","[/action usable place]\n",
            OnlyInDungeon+OnlyInDungeon,OnlyInDungeon+"1\n",OnlyInDungeon.Replace("`[dungeon]`",""),
            OnlyInDungeon.Replace("`[dungeon]`","`[dungeon]` `[dont use assult]`"),
            OnlyInDungeon.Replace("`[dungeon]`","`[unknown]`"),OnlyInDungeon.Replace("`[dungeon]`","[price]\n1"),
            OnlyInDungeon+"[action usable dungeon]\n1\n[/action usable dungeon]\n"})
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,Text()+invalid,true));
        return Task.CompletedTask;
    }

    private static LocalDungeonState PotionRoom(LocalAccountSnapshot account,uint dungeon=4000)
    {
        var room=new LocalDungeonRoom(0,0,1,[]);
        return new(account.OwnerGuid,account.Epoch,account.Selected!.Id,LocalDungeonPhase.Ready,1,[],new(dungeon,1,0,0,0,room){ResourceHash=Hash})
            {RunId=Guid.NewGuid(),Room=room,InitializedRooms=ImmutableHashSet.Create(((byte)0,(byte)0))};
    }

    private static Task DungeonLocationResources(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        // Exercise the scene rule before the earliest historical resource expiry.
        var time=DateTimeOffset.FromUnixTimeSeconds(1577836800);
        long now=time.ToUnixTimeMilliseconds();
        foreach(uint id in new uint[]{490019968,490025600,490025805,490028967})
        {
            var template=items.Get(id)!;
            var def=items.GetPotion(id)!;
            Check.True(def is {Client110DungeonOnly:true,Client110TownOnly:false,PreserveStack:false,Client110ClientEffect:false});
            bool support=id is 490019968 or 490025600;
            Check.Equal(support?300000U:60000U,def.CooldownMilliseconds);
            Check.Equal(support?300000U:30000U,def.NativeSelfStatChanges!.DurationMilliseconds);
            Check.Equal(support?5:3,def.NativeSelfStatChanges.Changes.Length);
            var character=new LocalCharacter(1,0,"Potion",0,110,0,1,new(ImmutableDictionary<string,long>.Empty),38,0,200,200,1,0,Hash)
                {Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500}}};
            var account=new LocalAccountSnapshot("local",Guid.NewGuid(),1,LocalEntryPhase.TownReady,[character],character);
            var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,character.Id,character.Revision,[]);
            var grant=LocalAssetsRules.PlanGrant(account,empty,LocalGiftBoxRules.Grant(template,1,time));
            var source=grant.Items.Single() with {InstanceId=Guid.NewGuid()};
            var bag=grant with {Items=[source]};
            var use=new LocalPotionUseCommand(1,source.Slot,0,123,id);
            var ready=PotionRoom(account);
            foreach(var scene in new LocalDungeonState?[]{null,LocalDungeonState.Empty,ready with {Phase=LocalDungeonPhase.Loading},
                ready with {Epoch=account.Epoch+1},ready with {Room=null},ready with {InitializedRooms=[]},
                ready with {Death=new(0,0,0,0,"")},ready with {DungeonCleared=true}})
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def,now,scene));
            var used=LocalPotionRules.Plan(account,bag,use,def,now,ready);
            Check.True(used.Assets.Items.IsEmpty);
            Check.Equal(now+def.CooldownMilliseconds,used.Character.Gameplay.PotionCooldowns["item:"+id]);
            Check.Equal(character.Stats,used.Character.Stats);
        }
        return Task.CompletedTask;
    }

    private static async Task DungeonLocationUse()
    {
        await using var db=await MySqlTestDatabase.CreateAsync();
        await using var f=await Fixture.CreateMySql(db);
        var catalog=new LocalPvfPotionCatalog();
        Check.True(catalog.Prepare(Template(11),Text()+OnlyInDungeon,true));f.PotionCatalog=catalog;
        var request=f.Request(11);
        var assets=f.F.Assets;
        var facts=await f.F.ReadFactsAsync();
        await f.Apply(LocalPotionStatus.Rejected,request);
        var run=PotionRoom(f.F.Account);
        f.Run=run with {InitializedRooms=[]};
        await f.Apply(LocalPotionStatus.Rejected,request);
        Check.Equal(facts,await f.F.ReadFactsAsync());
        Check.True(LocalItemRules.SameAssets(assets,await f.F.AssetsStore.ReadAssetsAsync(f.F.Account,default)));
        f.Run=run;
        await f.Apply(LocalPotionStatus.Used,request);
        await f.Apply(LocalPotionStatus.Replay,request);
        await f.F.Reconnect(Guid.NewGuid());f.Replay=null;f.Run=null;
        Check.Equal(2U,f.Count(11));
        Check.Equal(2800U,f.F.Account.Selected!.Gameplay.Progression.Hp);
        Check.Equal(f.Now+10000,f.F.Account.Selected.Gameplay.PotionCooldowns["group:0"]);
        f.Now+=10000;
        await f.Apply(LocalPotionStatus.Rejected,f.Request(11,322));
        f.Run=PotionRoom(f.F.Account);
        await f.Apply(LocalPotionStatus.Used,f.Request(11,323));
        Check.Equal(1U,f.Count(11));
    }
}
