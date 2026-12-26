using Serve100.Game;
using Serve100.Protocol;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110FarmShopTests
{
    public static IEnumerable<(string,Func<Task>)> FullCases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} pvf
            &&Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is {Length:>0} profile)
            yield return ("110CN farm shop MySQL Goodman ownership, 12 seal prices and opening a purchased bag",
                ()=>Purchase(pvf,profile));
    }

    private static async Task Purchase(string pvf,string profile)
    {
        const uint npc=400001308,shop=100000529,bag=10333134,seal=490023875;
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var script=provider.ReadText(provider.ReadCommerceIndex("itemshop").Entries[shop],1024*1024);
        Check.Equal(12,LocalPvfNpcShopCatalog.ParseGoodmanSeedBags(script).Length);
        Check.Throws<InvalidDataException>(()=>LocalPvfNpcShopCatalog.ParseGoodmanSeedBags(script+"\n1"));
        Check.Throws<InvalidDataException>(()=>LocalPvfNpcShopCatalog.ParseGoodmanSeedBags(script.Replace("400001308","400001309")));
        Check.Throws<InvalidDataException>(()=>LocalPvfNpcShopCatalog.ParseGoodmanSeedBags(script.Replace("10333134","10333135")));
        Check.Throws<InvalidDataException>(()=>LocalPvfNpcShopCatalog.ParseProducts(script,0,isClient110:true));

        var catalog=new LocalCommerceCatalog(provider);
        catalog.Prepare();
        var items=new LocalPvfItemTemplates(provider);
        items.RegisterGiftTemplates(catalog.NpcPurchaseTemplates);
        await using var f=await QuestCinematicTests.Fixture.CreateMySql();
        await f.Position(136,0,100,100);
        var buyer=f.Account.Selected!;
        uint[] prices=[24,12,12,30,48,30,48,60,60,90,12,12];
        Check.Equal(npc,catalog.ResolveShopOwnerNpc(shop));
        Check.Equal(prices.Length,catalog.NpcPurchaseOffers(buyer,npc).Length);
        for(int i=0;i<prices.Length;i++)
        {
            uint id=bag+(uint)i;
            var offer=catalog.ResolveNpc(buyer,npc,shop,id);
            Check.Equal(0u,offer.UnitPrice);
            Check.Equal(id,offer.Purchase!.Product.TemplateId);
            Check.Equal(new LocalNpcMaterialCost(seal,prices[i]),offer.Materials.Single());
        }
        // Validate the actor and current location again even after the offer has been read.
        Check.Throws<InvalidDataException>(()=>catalog.ResolveNpc(buyer with {Town=39},npc,shop,bag));
        Check.Throws<InvalidDataException>(()=>catalog.ResolveNpc(buyer with {Area=1},0,shop,bag));
        Check.Throws<InvalidDataException>(()=>catalog.NpcPurchaseOffers(buyer with {Area=1},npc));
        Check.Throws<InvalidDataException>(()=>catalog.ResolveNpc(buyer,2,shop,bag));
        Check.Throws<InvalidDataException>(()=>catalog.ResolveNpc(buyer,npc,100000572,bag));
        Check.Throws<InvalidDataException>(()=>catalog.ResolveNpc(buyer,2,15,bag));
        Check.Throws<InvalidDataException>(()=>catalog.ResolveNpc(buyer,npc,shop,10333147));

        var now=DateTimeOffset.UtcNow;
        var payment=catalog.ResolveNpc(buyer,0,shop,bag).Purchase!.Payments.Single();
        var seeded=LocalAssetsRules.PlanGrant(f.Account,f.Assets,LocalGiftBoxRules.Grant(payment.Template,25,now));
        using(var write=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,buyer,seeded,default))
        {
            write.Commit();
            f.Account=write.ProposedAccount;
            f.Assets=write.ProposedAssets;
        }
        var layout=(IClient110DungeonAndLifeStore)f.AssetsStore;
        var executor=new LocalCommerceExecutor(f.AssetsStore,catalog,items,new FoundationExecutor(),clock:()=>now);
        var request=new LocalNpcBuyCommand(1,bag,1,0,shop);
        async Task Reject(LocalNpcBuyCommand invalid)
        {
            var effect=await executor.ExecuteAsync(invalid,f.Context(),default);
            using var write=effect.Prepared;
            Check.True(write is null&&effect.Outcome is LocalCommerceOutcome {Result:LocalCommerceStatus.Rejected});
        }
        await Reject(request);
        Check.True(await layout.TryMutateAsync(f.Account,state=>state with {Buildings=[new(2,5,5)]},default));
        await Reject(request with {Seq=2,Npc=2});
        await Reject(request with {Seq=3,Count=2});
        var gold=f.Assets.Gold;
        await NpcPurchaseTests.Buy(f,executor,request with {Seq=4});
        var purchased=await f.AssetsStore.ReadAssetsAsync(f.Account,default);
        Check.Equal(gold,purchased.Gold);
        Check.Equal(1u,purchased.Items.Single(row=>row.Template.TemplateId==seal).Count);
        var source=purchased.Items.Single(row=>row.Template.TemplateId==bag);
        Check.Equal(1u,source.Count);
        var body=new PacketWriter(6).U16(source.Slot).U32(1).Bytes();
        var wire=Client110MallGiftPackets.ReadGiftBoxUse110(body);
        var open=new LocalCashPackageOpenCommand(5,wire.Slot)
        {
            RequestOpcode=160,RandomRequest=wire.Random,OpenCount=wire.OpenCount,Body=[..body]
        };
        var effect=await executor.ExecuteAsync(open,f.Context(),default);
        using(var change=effect.Prepared)
        {
            if(change is null)throw new InvalidDataException("Purchased bag cannot open: "+(effect.Outcome as LocalCommerceOutcome)?.Reason);
            Check.True(change.Commit() is null);
            var outcome=(LocalCommerceOutcome)change.Success.Outcome!;
            Check.Equal(LocalCommerceStatus.PackageOpened,outcome.Result);
            f.Account=outcome.Account;f.Assets=outcome.Assets!;
        }
        var opened=await (await f.ColdMySqlStoreAsync()).ReadAssetsAsync(f.Account,default);
        Check.True(opened.Items.All(row=>row.Template.TemplateId!=bag));
        Check.Equal(1u,opened.Items.Single(row=>row.Template.TemplateId==seal).Count);
        Check.Equal(3u,opened.Items.Single(row=>row.Template.TemplateId==10332626).Count);
    }
}
