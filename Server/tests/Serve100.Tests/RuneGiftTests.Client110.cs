using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class RuneGiftTests
{
    private const uint ElvenmereRune=10332867;

    private static Task RuneMarkedSource()
    {
        const string mark="[icon marks]\n`Item/IconMark.img` 544\n[/icon marks]\n";
        const string marked=RuneSource+mark;
        foreach(string valid in new[]{marked,marked.Replace("Item/","item/"),marked.Replace("Mark.img","Mark_cn.img")})
        {
            Check.True(LocalRuneGiftCatalog.RequireSourceMetadata(new(valid),ElvenmereRune,true));
            Check.Throws<InvalidDataException>(()=>LocalRuneGiftCatalog.RequireSourceMetadata(new(valid),ElvenmereRune,false));
        }
        foreach(string bad in new[]{marked+mark,marked.Replace("[/icon marks]",""),marked.Replace("[icon marks]",""),
            marked.Replace("544","-1"),marked.Replace("544","2147483648"),marked.Replace("544","544 7"),
            marked.Replace("IconMark.img","Other.img"),marked.Replace("544","544\n[weight]\n1"),
            marked+"19\n",marked+"[hide booster info]\n1\n",marked.Replace("`[all]`","`[account]`"),
            marked.Replace("`[village]`","`[village]` `[dont use assult]`"),marked.Replace("1 0","1 0 0")})
            Check.Throws<InvalidDataException>(()=>LocalRuneGiftCatalog.RequireSourceMetadata(new(bad),ElvenmereRune,true));
        return Task.CompletedTask;
    }

    private static LocalAssetsSnapshot StoredRuneBag(LocalAssetsSnapshot bag)=>bag with
    {
        Items=bag.Items.Select(x=>x.InstanceId==Guid.Empty?x with {InstanceId=Guid.NewGuid()}:x).ToImmutableArray()
    };

    private static Task ElvenmereStone(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var shop=new LocalCommerceCatalog(provider);shop.Prepare();
        const uint npc=100001593,store=100000619;
        var account=RuneNativeAccount(Guid.NewGuid());
        var hero=account.Selected!;
        var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,hero.Id,hero.Revision,[]);
        var offer=shop.ResolveNpc(hero,npc,store,ElvenmereRune);
        var payment=offer.Purchase!.Payments.Single();
        Check.Equal(0u,offer.UnitPrice);Check.Equal(10336354u,payment.Template.TemplateId);Check.Equal(25u,payment.Count);
        var request=new LocalNpcPurchaseProof(new(1,ElvenmereRune,1,npc,store),RuneNow,0);
        LocalAssetsSnapshot Materials(uint count)=>StoredRuneBag(LocalAssetMutations.PlanGrant(account,empty,
            LocalGiftBoxRules.Grant(payment.Template,count,RuneNow)));
        Check.Throws<InvalidDataException>(()=>LocalNpcPurchaseRules.Plan(account,Materials(24),request,shop));
        var before=Materials(50);
        var sale=LocalNpcPurchaseRules.Plan(account,before,request,shop);
        LocalNpcPurchaseRules.Validate(account,before,hero,sale.Assets,request,shop);
        var bag=StoredRuneBag(sale.Assets);
        var source=bag.Items.Single(i=>i.Template.TemplateId==ElvenmereRune);
        var paid=bag.Items.Single(i=>i.Template.TemplateId==payment.Template.TemplateId);
        Check.Equal(25u,paid.Count);
        var gift=shop.EnsureGiftBox(ElvenmereRune)!;
        Check.True(ReferenceEquals(gift,shop.FindGiftBox(ElvenmereRune)));
        var rule=gift.RuneRandom!;
        Check.True(gift.Materials.IsEmpty&&LocalItemRules.SameBoxSourceTemplate(source.Template,rule.Source));
        Check.Equal((byte)0,rule.Group);Check.Equal(12u,rule.RuleIndex);Check.Equal(10000u,rule.OwnClassChance);
        Check.True(rule.Rarities.SequenceEqual(new LocalRuneRarityWeight[]{new(0,3333),new(1,3333),new(2,3333)}));
        foreach(var (job,grow) in new (byte,byte)[]{(0,0),(0,1),(12,2)})
        {
            var actor=hero with {Job=job,Gameplay=hero.Gameplay with {Progression=hero.Gameplay.Progression with {GrowType=grow}}};
            var acc=account with {Characters=[actor],Selected=actor};
            var rows=LocalRuneGiftRules.Pools(actor,rule).Single().Entries;
            var totals=rows.GroupBy(e=>e.Reward.SpecialProduct!.Template.RuneStone!.Rarity)
                .Select(g=>g.Aggregate(0UL,(sum,e)=>sum+e.Weight)).ToArray();
            Check.Equal(3,totals.Length);Check.True(totals[0]>0&&totals.Distinct().Count()==1);
            for(byte rarity=0;rarity<3;rarity++)
            {
                ulong roll=rows.TakeWhile(e=>e.Reward.SpecialProduct!.Template.RuneStone!.Rarity!=rarity)
                    .Aggregate(0UL,(sum,e)=>sum+e.Weight);
                var plan=LocalGiftBoxRules.Plan(acc,bag,source.Slot,[],gift,RuneNow,random:_=>roll);
                Check.Equal(paid,plan.Assets.Items.Single());Check.Equal(1,plan.Debits.Length);
                var reward=plan.Character.Gameplay.SpecialAssets.Items.Single();
                Check.Equal(LocalSpecialItemKind.RuneStone,reward.Template.Kind);
                var stone=reward.Template.RuneStone!;
                Check.Equal(rarity,stone.Rarity);
                if(grow!=0){Check.Equal(job,stone.Job);Check.Equal((ushort)(1<<grow),stone.GrowTypes);}
            }
        }
        return Task.CompletedTask;
    }

    private static Task MarkedRuneGifts(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var gifts=new LocalPvfGiftBoxCatalog(provider);
        uint[] pending=[490016607,490020208,490018709,490019063,490022987,490024986,490025329,10314867,10314235];
        gifts.Prepare([490014746,490016078,10339465,10348151,..pending]);
        foreach(uint id in pending)Check.True(gifts.Get(id) is null&&gifts.UnavailableReasons.ContainsKey(id));
        var account=RuneNativeAccount(Guid.NewGuid());
        var hero=account.Selected!;
        var empty=new LocalAssetsSnapshot(account.OwnerGuid,account.Epoch,hero.Id,hero.Revision,[]);
        foreach(var (id,child,count,group,rule) in new (uint,uint,uint,byte,uint)[]{
            (490014746,490014747,2,0,5),(490016078,490016101,1,1,5),(10339465,10339463,15,0,9),(10348151,10348153,30,0,9)})
        {
            var parent=gifts.Get(id)!;
            var gift=gifts.Get(child)!;
            var rune=gift.RuneRandom!;
            Check.Equal(group,rune.Group);Check.Equal(rule,rune.RuleIndex);
            Check.True(LocalItemRules.SameBoxSourceTemplate(rune.Source,gift.Template));
            var expiry=DateTimeOffset.FromUnixTimeSeconds(Math.Min(parent.Template.ResourceExpiration!.Value,gift.Template.ResourceExpiration!.Value));
            var time=expiry.AddHours(-1);
            var ready=StoredRuneBag(LocalAssetMutations.PlanGrant(account,empty,LocalGiftBoxRules.Grant(parent.Template,1,time)));
            var opened=LocalGiftBoxRules.Plan(account,ready,ready.Items.Single().Slot,[],parent,time,random:_=>0);
            var bag=StoredRuneBag(opened.Assets);
            var source=bag.Items.Single(i=>i.Template.TemplateId==child);
            Check.Equal(count,source.Count);
            Check.Equal(gift.Template.ResourceHash,source.Template.ResourceHash);
            Check.True(!bag.Items.Any(i=>i.Template.TemplateId==id));
            Check.Throws<InvalidDataException>(()=>LocalGiftBoxRules.Plan(account,bag,source.Slot,[],gift,expiry,
                random:_=>throw new Exception("Expired reward must not draw")));
            var taken=LocalGiftBoxRules.Plan(account,bag,source.Slot,[],gift,expiry.AddSeconds(-1),random:_=>0);
            Check.Equal(count-1,taken.Assets.Items.SingleOrDefault(i=>i.InstanceId==source.InstanceId)?.Count??0);
            foreach(var other in bag.Items.Where(i=>i.InstanceId!=source.InstanceId))
                Check.Equal(other,taken.Assets.Items.Single(i=>i.InstanceId==other.InstanceId));
            var item=taken.Character.Gameplay.SpecialAssets.Items.Single();
            Check.Equal(group==0?LocalSpecialItemKind.RuneStone:LocalSpecialItemKind.RuneTotem,item.Template.Kind);
            Check.Equal(153,item.Core153.Length);
        }
        return Task.CompletedTask;
    }

    private static async Task ElvenmereNativeUse(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog=new LocalPvfGiftBoxCatalog(provider);catalog.Prepare([ElvenmereRune]);
        await CheckNativeTransaction(catalog.Get(ElvenmereRune)!,LocalSpecialItemKind.RuneStone);
    }
}
