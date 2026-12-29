using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private static Task DungeonShopPotions(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var catalog=new LocalCommerceCatalog(provider);catalog.Prepare();
        var land=Client110LostLandQuestTests.ReadLostLand(provider);
        var index=provider.ReadIndex("stackable",provider.BudgetPolicy.MaxListBytes);
        string Read(uint id)=>provider.ReadText(index.Entries[id],provider.BudgetPolicy.MaxScriptBytes).Replace("\r","");
        var time=DateTimeOffset.FromUnixTimeSeconds(1798556000);
        long now=time.ToUnixTimeMilliseconds();
        var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("hp_max",10000).Add("mp_max",8000));
        var actor=new LocalCharacter(1,0,"Land",0,110,0,1,stats,38,0,200,200,1,0,Hash)
            {Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500}}};
        var owner=Guid.NewGuid();
        LocalAccountSnapshot Account(byte level)
        {
            var buyer=actor with {Level=level};
            return new("local",owner,1,LocalEntryPhase.TownReady,[buyer],buyer);
        }
        var empty=new LocalAssetsSnapshot(owner,1,actor.Id,actor.Revision,[]);
        static LocalAssetsSnapshot Stored(LocalAssetsSnapshot next)=>next with
            {Items=next.Items.Select(row=>row.InstanceId==Guid.Empty?row with {InstanceId=Guid.NewGuid()}:row).ToImmutableArray()};
        foreach(uint shop in new uint[]{1005,1006,1007})
        {
            uint npc=LocalDungeonCommerceRules.LostLandShopNpc(shop);
            var room=land.Rooms.Single(r=>r.NpcTemplates.Contains(npc));
            var run=new LocalDungeonState(owner,1,actor.Id,LocalDungeonPhase.Ready,0,[4000],land,1)
                {RunId=Guid.NewGuid(),Room=room,InitializedRooms=[(room.X,room.Y)]};
            ushort first=LocalDungeonNavigation.ActorBase(run);
            run=run with {DeadActors=Enumerable.Range(first,room.Monsters.Length).Select(x=>(ushort)x).ToImmutableHashSet()};
            bool charm=shop==1007;
            foreach(int n in Enumerable.Range(0,charm?4:30))
            {
                uint id=(charm?10092955U:10092913U)+(uint)n;
                byte min=charm?(byte)1:(byte)(25+n%5*10);
                byte max=charm?byte.MaxValue:n%5==4?(byte)85:(byte)(min+9);
                var account=Account(charm?(byte)110:min);
                var proof=new LocalNpcPurchaseProof(new(1,id,2,npc,shop),time,0){Dungeon=run};
                var offer=LocalNpcPurchaseRules.Resolve(account,proof,catalog);
                var payment=offer.Purchase!.Payments.Single();
                uint crystal=charm?new uint[]{10092845,10092844,10092847,10092846}[n]:10092844U+(uint)(n%5);
                uint price=charm?10U:(uint)(10*(n%15/5+1));
                Check.Equal(crystal,payment.Template.TemplateId);
                Check.Equal(price,payment.Count);
                var ready=Stored(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(payment.Template,price*2,time)));
                Check.Throws<InvalidDataException>(()=>LocalNpcPurchaseRules.Plan(account,ready,proof with {Dungeon=null},catalog));
                var sale=LocalNpcPurchaseRules.Plan(account,ready,proof,catalog);
                LocalNpcPurchaseRules.Validate(account,ready,sale.Character,sale.Assets,proof,catalog);
                var bag=Stored(sale.Assets);
                var source=bag.Items.Single();
                Check.Equal(2U,source.Count);Check.Equal(id,source.Template.TemplateId);
                var def=items.GetPotion(id);
                Check.True(def is not null,$"Missing Lost Land potion {id} in shop {shop}");
                Check.True(def!.Client110DungeonOnly&&def.Dungeons.SetEquals([4000U])&&def.Client110ClientEffect==charm);
                Check.Equal(min,def.MinimumLevel);Check.Equal(max,def.MaximumLevel);
                var use=new LocalPotionUseCommand(2,source.Slot,0,123,id);
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def,now));
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def,now,PotionRoom(account,9595)));
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def with {Dungeons=[]},now,run));
                var plan=LocalPotionRules.Plan(account,bag,use,def,now,run);
                Check.Equal(1U,plan.Assets.Items.Single().Count);
                Check.Equal(now+(charm?60000:10000),plan.Character.Gameplay.PotionCooldowns[charm?"group:10":"group:0"]);
                uint amount=charm?0U:new uint[]{30,50,80}[n%15/5];
                Check.Equal(1000U+(n<15?amount*100:0),plan.Character.Gameplay.Progression.Hp);
                Check.Equal(500U+(n>=15?amount*80:0),plan.Character.Gameplay.Progression.Mp);
                if(!charm)
                {
                    Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(Account((byte)(min-1)),bag,use,def,now,run));
                    Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(Account((byte)(max+1)),bag,use,def,now,run));
                    Check.Equal(1U,LocalPotionRules.Plan(Account(max),bag,use,def,now,run).Assets.Items.Single().Count);
                }
                string raw=Read(id);
                foreach(string invalid in new[]{raw.Replace("[/action usable dungeon]",""),raw.Replace("[/need material]",""),
                    raw.Replace("[action usable dungeon]","[action usable dungeon]\n9595"),raw+"[action type]\n`[add fatigue]` 10\n"})
                    Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(source.Template,invalid,true));
            }
        }

        uint[] anton=[9595,9596,9597,9599,9600,9601,9602,9603,9604,9605,9606,9607];
        foreach(var (npc,shop) in new[]{(332U,107U),(326U,108U)})
        foreach(uint id in new uint[]{10146786,10146787,10146788,10146789})
        {
            var account=Account(110);
            var proof=new LocalNpcPurchaseProof(new(1,id,2,npc,shop),time,0);
            var ready=empty with {Gold=6000};
            var sale=LocalNpcPurchaseRules.Plan(account,ready,proof,catalog);
            LocalNpcPurchaseRules.Validate(account,ready,sale.Character,sale.Assets,proof,catalog);
            var bag=Stored(sale.Assets);Check.Equal(0L,bag.Gold);
            var slot=bag.Items.Single();
            var use=new LocalPotionUseCommand(10,slot.Slot,0,123,id);
            var def=items.GetPotion(id)!;
            Check.True(def is {Client110ClientEffect:true,Client110DungeonOnly:true}&&def.Dungeons.SetEquals(anton));
            foreach(uint dungeon in anton)
            {
                var used=LocalPotionRules.Plan(account,bag,use,def,now,PotionRoom(account,dungeon));
                Check.Equal(1U,used.Assets.Items.Single().Count);
                Check.Equal(now+10000,used.Character.Gameplay.PotionCooldowns["group:10"]);
            }
            foreach(uint bad in new uint[]{9598,4000,100003149})
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def,now,PotionRoom(account,bad)));
            Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,use,def with {Dungeons=def.Dungeons.Add(9598)},now,PotionRoom(account,9598)));
            var raw=Read(id);
            foreach(string invalid in new[]{raw.Replace("9595","9598"),raw.Replace("9596","9595"),raw.Replace("60000","60001"),
                raw.Replace("[/action usable dungeon]",""),raw+"[need material]\n301 1\n[/need material]\n"})
                Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(slot.Template,invalid,true));
        }
        Check.True(items.GetPotion(2682777) is {Client110ClientEffect:true,Client110DungeonOnly:true,Dungeons.IsEmpty:true});
        Check.True(items.GetPotion(10093921) is null);
        return Task.CompletedTask;
    }
}
