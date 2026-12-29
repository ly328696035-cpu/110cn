using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

public static partial class Client110ItemsAndGrowthTests
{
    private static readonly DateTimeOffset TimedGrant=DateTimeOffset.FromUnixTimeSeconds(1_680_000_000);
    private const uint TimedCoat=100051112;

    private static LocalAssetGrant TimedEquipment(Client110GrowthCatalog catalog,int offset=0)
    {
        var template=catalog.PrepareEquipmentTemplate(TimedCoat)!;
        var options=catalog.ValidCustomOptions(TimedCoat,template.WornSlot).Distinct().Order().Skip(offset).Take(4).ToArray();
        var grant=LocalGiftBoxRules.Grant(template,1,TimedGrant,123456);
        return grant with {Attributes=grant.Attributes with {Epic110Options=new(100,options[0],options[1],options[2],options[3])}};
    }

    private static Task TimedGrowthInputs(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);var catalog=new Client110GrowthCatalog(provider,items);
        var (account,empty)=BuildTownSessionState(Guid.NewGuid(),[],gold:0);
        // C2013 uses a dated donor. C2053 and C2082 use actual fixed, weekly, monthly and relative supplies.
        foreach(uint id in new uint[]{10334177,10350540,10345332,10345047,10345051,10345052})
        {
            var ticket=LocalGiftBoxRules.Grant(items.Get(id)!,1,TimedGrant);
            bool transmit=id==10334177,crystal=id is 10350540 or 10345332;
            var seed=LocalAssetMutations.PlanChange(account,empty,[],
                transmit?[TimedEquipment(catalog),TimedEquipment(catalog,4),ticket]:[TimedEquipment(catalog),ticket],new());
            var rows=LocalItemRules.All(seed).Select(r=>r with {InstanceId=Guid.NewGuid()}).ToArray();
            var target=rows.First(r=>r.Template.TemplateId==TimedCoat);
            var source=rows.Single(r=>r.Template.TemplateId==id);
            var donor=rows.Last(r=>r.Template.TemplateId==TimedCoat);
            long expiry=transmit?TimedGrant.ToUnixTimeSeconds()+100:source.Attributes.ExpiresAt!.Value;
            var before=LocalItemRules.WithItems(seed,rows.Select(r=>transmit&&r==donor
                ?LocalEquipmentCraftRules.WithAttributes(r,r.Attributes with {ExpiresAt=expiry}):r));
            SessionCommand request=transmit
                ?new LocalClient110OptionTransmitCommand(1,0,target.Slot,TimedCoat,0,donor.Slot,TimedCoat,0,source.Slot,0)
                :crystal?new LocalClient110OptionLotteryCommand(1,0,target.Slot,TimedCoat,0,source.Slot)
                :new LocalClient110EquipChangeCommand(1,Enumerable.Repeat(-1,14).ToImmutableArray().SetItem(2,target.Slot),
                    Enumerable.Repeat(0,14).ToImmutableArray().SetItem(2,(int)TimedCoat),0,source.Slot);
            LocalClient110GrowthPlan Plan(long at)=>LocalClient110GrowthRules.Plan(account,before,request,catalog,at,123456);
            var valid=Plan(expiry-1);
            LocalClient110GrowthRules.ValidatePlan(account,before,valid);
            Check.Equal(expiry-1,valid.UsedAt);Check.Equal(0L,valid.Assets.Gold);
            var result=LocalItemRules.All(valid.Assets).Single();
            Check.Equal(target.InstanceId,result.InstanceId);
            Check.Equal(transmit||crystal?(byte)0:(byte)3,result.Location);
            Check.Throws<InvalidDataException>(()=>Plan(expiry));
            Check.Throws<InvalidDataException>(()=>Plan(expiry+1));
            Check.Throws<InvalidDataException>(()=>LocalClient110GrowthRules.ValidatePlan(account,before,valid with {UsedAt=expiry}));
        }
        return Task.CompletedTask;
    }

    internal static async Task TimedCrystalMySql(string pvf,string profile)
    {
        const uint crystal=10350540;
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var items=new LocalPvfItemTemplates(provider);var catalog=new Client110GrowthCatalog(provider,items);
        await using var f=await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with {Level=110});
        var seed=LocalAssetMutations.PlanChange(f.Account,f.Assets,[],
            [TimedEquipment(catalog),LocalGiftBoxRules.Grant(items.Get(crystal)!,1,TimedGrant)],new());
        using(var write=await f.AssetsStore.PrepareGameplayChangeAsync(f.Account,f.Assets,f.Account.Selected!,seed,default))
        {write.Commit();f.Account=write.ProposedAccount;f.Assets=write.ProposedAssets;}
        var target=f.Assets.Items.Single(r=>r.Template.TemplateId==TimedCoat);
        var supply=f.Assets.Items.Single(r=>r.Template.TemplateId==crystal);
        long now=supply.Attributes.ExpiresAt!.Value-1;
        var request=new LocalClient110OptionLotteryCommand(1,0,target.Slot,TimedCoat,0,supply.Slot);
        var executor=new LocalClient110GrowthExecutor(f.AssetsStore,catalog,new SeedOnlyExecutor(),()=>now,()=>123456);
        string start=await f.ReadFactsAsync();
        var cancelled=await executor.ExecuteAsync(request,f.Context(),default);
        Check.True(cancelled.Prepared is not null);
        cancelled.Prepared!.Dispose();
        Check.Equal(start,await f.ReadFactsAsync());
        now++;
        var expired=await executor.ExecuteAsync(request,f.Context(),default);
        Check.True(expired.Prepared is null&&expired.Outcome is LocalClient110GrowthOutcome {StatusKind:LocalClient110GrowthStatus.Rejected});
        Check.Equal(start,await f.ReadFactsAsync());
        now--;
        var effect=await executor.ExecuteAsync(request,f.Context(),default);
        using(var write=effect.Prepared!)
        {
            Check.True(write is not null);
            var outcome=(LocalClient110GrowthOutcome)(write!.Commit()??write.Success).Outcome!;
            Check.Equal(LocalClient110GrowthStatus.Succeeded,outcome.StatusKind);
            f.Account=outcome.Account;f.Assets=outcome.Assets!;
        }
        var saved=f.Assets.Items.Single(r=>r.InstanceId==target.InstanceId);
        Check.True(saved.Attributes.Epic110Options!=target.Attributes.Epic110Options);
        string committed=await f.ReadFactsAsync();
        var replay=await executor.ExecuteAsync(request,f.Context(),default);
        Check.True(replay.Prepared is null&&replay.Outcome is LocalClient110GrowthOutcome {StatusKind:LocalClient110GrowthStatus.Rejected});
        Check.Equal(committed,await f.ReadFactsAsync());
        await f.Reconnect(Guid.NewGuid());
        Check.True(!f.Assets.Items.Any(r=>r.InstanceId==supply.InstanceId));
        Check.Equal(saved.Attributes.Epic110Options!,f.Assets.Items.Single(r=>r.InstanceId==saved.InstanceId).Attributes.Epic110Options!);
    }
}
