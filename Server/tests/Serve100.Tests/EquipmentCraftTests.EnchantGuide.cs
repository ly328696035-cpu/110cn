using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class EquipmentCraftTests
{
    private static async Task EnchantGuide(string pvf)
    {
        using var provider=new PvfResourceProvider(pvf,Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH"),
            budgetPolicy:ResourceBudgetPolicy.Client110);
        var quests=new LocalQuestCatalog(provider);
        quests.Prepare([9172,9173]);
        const ushort id=9173;
        var q=quests.Get(id)!;
        Check.True(q is {Grade:"guide",Client110Verified:true,ObjectiveType:"enchant",UnsupportedReason:null});
        var items=new LocalPvfItemTemplates(provider);
        items.Prepare([10327796,10327797]);
        await using var database=await MySqlTestDatabase.CreateAsync();
        await using var f=await Seed("110cn-enchant-guide",database:database);
        var actor=f.Account.Selected!;
        var state=actor.Gameplay.Quests;
        await f.Save(actor with {Gameplay=actor.Gameplay with {Quests=state with
            {Cleared=state.Cleared.Add(9172,1),Active=state.Active.Add(id,new(q.Hash,[0],["client-action:0"]))}}});
        uint Pending()=>LocalQuestsRules.Remaining(f.Account.Selected!,f.Assets,q,quests);
        var claims=new LocalQuestsExecutor(f.AssetsStore,quests,f.Progression,items.Get,new FoundationExecutor());
        async Task Claim(LocalGameplayStatus expected)
        {
            var effect=await claims.ExecuteAsync(new LocalQuestCompleteCommand(id),f.Context(),default);
            using var write=effect.Prepared;
            var result=(LocalGameplayOutcome)(write?.Success??effect).Outcome!;
            Check.True(result.Result==expected,$"Q9173 {result.Result} {result.Reason}");
            Check.True(write?.Commit() is null);
            if(result.Apply){f.Account=result.Account;f.Assets=result.Assets!;}
        }
        await Claim(LocalGameplayStatus.Rejected);
        Check.Equal(1u,Pending());
        Check.Throws<InvalidDataException>(()=>LocalQuestsRules.Trigger(f.Account.Selected!,f.Assets,q,0,1,quests));
        var catalog=new Catalog();var templates=new Templates();
        var executor=new LocalEquipmentCraftExecutor(f.AssetsStore,catalog,templates,new FoundationExecutor(),()=>0,quests:quests);
        var request=Command(f.Assets,LocalEquipmentCraftMethod.Enchant);
        var alternate=LocalEquipmentCraftRules.Plan(f.Account,f.Assets,Command(f.Assets,LocalEquipmentCraftMethod.Reinforce),catalog,templates,0);
        await Check.ThrowsAsync<InvalidDataException>(async()=>
        {
            using var wrong=await f.AssetsStore.PrepareEquipmentCraftGuideAsync(f.Account,f.Assets,alternate.Assets,catalog,templates,q,null,default);
        });
        await Check.ThrowsAsync<InvalidDataException>(async()=>
        {
            using var missing=await f.AssetsStore.PrepareEquipmentCraftGuideAsync(f.Account,f.Assets,f.Assets,catalog,templates,q,null,default);
        });
        string old=await f.ReadFactsAsync();
        using(var abandoned=(await executor.ExecuteAsync(request,f.Context(),default)).Prepared)
        {Check.True(abandoned is not null);}
        Check.Equal(old,await f.ReadFactsAsync());
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(1u,Pending());
        var effect=await executor.ExecuteAsync(request,f.Context(),default);
        using(var write=effect.Prepared)
        {
            var paid=(LocalEquipmentCraftOutcome)(write?.Success??effect).Outcome!;
            Check.True(paid.Result is {Succeeded:true},paid.Reason??"Expected bead success");
            Check.True(write is not null && write.Commit() is null);
            f.Account=paid.Account;f.Assets=paid.Assets!;
        }
        Check.Equal(0u,Pending());
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(0u,Pending());
        Check.Equal(2u,Item(f.Assets,Bead).Count);
        Check.Equal(Card,Item(f.Assets,Weapon).Attributes.Enchantment);
        await Claim(LocalGameplayStatus.Completed);
        foreach(uint reward in new uint[]{10327796,10327797})Check.Equal(1u,Item(f.Assets,reward).Count);
        await f.Reconnect(Guid.NewGuid());
        var paidFacts=await f.ReadFactsAsync();
        await Claim(LocalGameplayStatus.Completed);
        Check.Equal(paidFacts,await f.ReadFactsAsync());
        foreach(uint reward in new uint[]{10327796,10327797})Check.Equal(1u,Item(f.Assets,reward).Count);
    }
}
