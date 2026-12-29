using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PotionTests
{
    private static Task IlrustreaSupplies(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        var index=provider.ReadIndex("stackable",provider.BudgetPolicy.MaxListBytes).Entries;
        var shops=new LocalCommerceCatalog(provider);shops.Prepare();
        var time=DateTimeOffset.FromUnixTimeSeconds(1798556000);
        long now=time.ToUnixTimeMilliseconds();
        var stats=new LocalCharacterStats(ImmutableDictionary<string,long>.Empty.Add("hp_max",10000).Add("mp_max",8000));
        var actor=new LocalCharacter(1,0,"Island",0,110,0,1,stats,38,0,200,200,1,0,Hash)
        {
            Gameplay=LocalGameplayProfile.Empty with {Initialized=true,Progression=LocalProgressionState.Empty with {Hp=1000,Mp=500},
                Quests=LocalQuestState.Empty with {Cleared=ImmutableDictionary<ushort,byte>.Empty.Add(8751,2)}}
        };
        var account=new LocalAccountSnapshot("local",Guid.NewGuid(),1,LocalEntryPhase.Selected,[actor],actor);
        var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,actor.Id,actor.Revision,[]);
        var scene=new LocalChannelTownScene(account.OwnerGuid,account.Epoch,actor.Id,new(47,1,500,330,5))
            {Kind=LocalChannelKind.SpecialLobby,ChannelId=75,SelectionGeneration=1};
        var channel=new LocalChannelState(scene.Kind,true,scene.Position){SpecialChannelId=75,SelectionGeneration=1};
        static LocalAssetsSnapshot Stored(LocalAssetsSnapshot plan)=>plan with
        {
            Items=plan.Items.Select(row=>row.InstanceId==Guid.Empty?row with {InstanceId=Guid.NewGuid()}:row).ToImmutableArray()
        };
        foreach(uint id in new uint[]{490019749,490019750,490019768,490019769,490019772})
        {
            var raw=provider.ReadText(index[id],provider.BudgetPolicy.MaxScriptBytes).Replace("\r","");
            var template=items.Get(id)!;
            var def=items.GetPotion(id)??throw new InvalidDataException($"Missing Ilrustrea supply {id}");
            Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,raw));
            int start=raw.IndexOf("[usable channel kind name]",StringComparison.Ordinal);
            string block=raw[start..];
            foreach(string bad in new[]{raw[..start],raw+block,raw.Replace("`[ilrustrea]`","`[town]`"),
                raw.Replace("`[ilrustrea]`","`[ilrustrea]` `[town]`"),raw.Replace("[/usable channel kind name]",""),
                raw.Replace("[cool time]\n10000","[cool time]\n10001")})
                Check.Throws<InvalidDataException>(()=>LocalPvfPotionCatalog.Parse(template,bad,true));
            void Use(LocalAssetsSnapshot bag)
            {
                var src=bag.Items.Single(x=>x.Template.TemplateId==id);
                var request=new LocalPotionUseCommand(10,src.Slot,0,123,id);
                foreach(var wrong in new[]{scene with {ChannelId=69,Position=new(126,1,500,330,5),RelaxedClient110Admission=true},
                    scene with {Owner=Guid.NewGuid()},scene with {Epoch=2},scene with {CharacterId=2},scene with {Position=new(38,1,500,330,5)}})
                    Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,request,def,now,townScene:wrong));
                var town=account with {Phase=LocalEntryPhase.TownReady};
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(town,bag,request,def,now));
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,request,def with {CooldownGroup=77},now,townScene:scene));
                var used=LocalPotionRules.Plan(account,bag,request,def,now,townScene:scene);
                Check.Equal(id switch {490019749=>3000U,490019750 or 490019768=>4000U,_=>1000U},used.Character.Gameplay.Progression.Hp);
                Check.Equal(id==490019772?2900U:500U,used.Character.Gameplay.Progression.Mp);
                Check.Equal(actor.Stats,used.Character.Stats);
                Check.Equal(1U,used.Assets.Items.Single(x=>x.InstanceId==src.InstanceId).Count);
                Check.Equal(now+10000,used.Character.Gameplay.PotionCooldowns["group:"+def.CooldownGroup]);
                Check.Equal(bag.Gold,used.Assets.Gold);
                var room=PotionRoom(account,400001003) with {Client110SpecialLobbyEntry=true,Gate=265};
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,request,def,now,room));
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,request,def,now,room,channel:channel with {SpecialChannelId=69}));
                Check.Throws<InvalidDataException>(()=>LocalPotionRules.Plan(account,bag,request,def,now,room with {DungeonCleared=true},channel:channel));
                Check.Equal(used.Character.Gameplay.Progression,LocalPotionRules.Plan(account,bag,request,def,now,room,channel:channel).Character.Gameplay.Progression);
                if(bag.Items.SingleOrDefault(x=>x.Template.TemplateId==490019298) is {} cost)
                    Check.Equal(cost,used.Assets.Items.Single(x=>x.InstanceId==cost.InstanceId));
            }
            if(id is 490019749 or 490019750)
            {
                Check.Equal(999U,def.NativeAnyStatusRecoveryLevel!.Value);
                Use(Stored(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(template,2,time))));
                continue;
            }
            foreach(var (npc,shop) in new[]{(400001173U,400000146U),(400001170U,400000155U)})
            {
                var rule=shops.ResolveNpc(scene.TownCharacter(account),npc,shop,id).Purchase!;
                var cost=rule.Payments.Single();
                Check.Equal(490019298U,cost.Template.TemplateId);
                Check.Equal(100U,cost.Count);
                var proof=new LocalNpcPurchaseProof(new(1,id,2,npc,shop),time,0){TownScene=scene};
                var ready=Stored(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(cost.Template,300,time)));
                var sale=LocalNpcPurchaseRules.Plan(account,ready,proof,shops);
                LocalNpcPurchaseRules.Validate(account,ready,sale.Character,sale.Assets,proof,shops);
                Check.Equal(100U,sale.Assets.Items.Single(x=>x.Template.TemplateId==490019298).Count);
                Use(Stored(sale.Assets));
            }
        }
        foreach(uint id in new uint[]{490019630,490019631,490019763,490019764,490019765,490019766})
            Check.True(items.GetPotion(id) is null);
        return Task.CompletedTask;
    }

    private static async Task IlrustreaUse(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);
        await using var db=await MySqlTestDatabase.CreateAsync();
        await using var f=await Fixture.CreateMySql(db);
        var before=f.F.Account.Selected!;
        var grants=new uint[]{490019768,490019769,490019772}.Select(id=>new LocalAssetGrant(items.Get(id)!,2,new(0,0))).ToArray();
        var granted=LocalAssetsRules.PlanGrant(f.F.Account,f.F.Assets,grants);
        using(var write=await f.F.AssetsStore.PrepareGameplayChangeAsync(f.F.Account,f.F.Assets,before,granted,default))
        {write.Commit();f.F.Account=write.ProposedAccount;f.F.Assets=write.ProposedAssets;}
        f.PotionCatalog=new LocalPvfItemTemplates(provider);
        var hp=f.Request(490019768);
        await f.Apply(LocalPotionStatus.Rejected,hp);
        await f.F.Reconnect(Guid.NewGuid(),specialLobby:true);
        var active=new LocalChannelState(LocalChannelKind.SpecialLobby,true,new(47,1,500,330,5))
            {SpecialChannelId=75,RelaxedClient110Admission=true,SelectionGeneration=1};
        f.Channel=active with {PendingPlacement=true};
        await f.Apply(LocalPotionStatus.Rejected,f.Request(490019768,322));
        f.Channel=active with {SpecialChannelId=69,Position=new(126,1,500,330,5)};
        await f.Apply(LocalPotionStatus.Rejected,f.Request(490019768,323));
        Check.Equal(2U,f.Count(490019768));
        f.Channel=active;
        var use=f.Request(490019768,324);
        await f.Apply(LocalPotionStatus.Used,use);
        await f.Apply(LocalPotionStatus.Replay,use);
        await f.Apply(LocalPotionStatus.Used,f.Request(490019772,325));
        await f.Apply(LocalPotionStatus.Used,f.Request(490019769,326));
        await f.F.Reconnect(Guid.NewGuid(),specialLobby:true);f.Replay=null;
        f.Channel=active with {SelectionGeneration=2};
        var saved=f.F.Account.Selected!;
        Check.Equal(LocalEntryPhase.Selected,f.F.Account.Phase);
        Check.Equal(before.Town,saved.Town);Check.Equal(before.Area,saved.Area);
        Check.Equal(4000U,saved.Gameplay.Progression.Hp);Check.Equal(2900U,saved.Gameplay.Progression.Mp);
        foreach(string key in new[]{"group:0","group:1","group:10"})Check.Equal(f.Now+10000,saved.Gameplay.PotionCooldowns[key]);
        foreach(uint id in new uint[]{490019768,490019769,490019772})Check.Equal(1U,f.Count(id));
        f.Now+=9999;
        await f.Apply(LocalPotionStatus.Rejected,f.Request(490019768,327));
        f.Now++;
        await f.Apply(LocalPotionStatus.Used,f.Request(490019768,328));
        await f.F.Reconnect(Guid.NewGuid());f.Channel=null;f.Replay=null;
        Check.Equal(0U,f.Count(490019768));
        Check.Equal(7000U,f.F.Account.Selected!.Gameplay.Progression.Hp);
        await f.Apply(LocalPotionStatus.Rejected,f.Request(490019772,329));
        Check.Equal(1U,f.Count(490019772));
    }
}
