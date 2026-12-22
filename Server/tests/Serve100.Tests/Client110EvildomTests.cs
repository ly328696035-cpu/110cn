using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using static Serve100.Tests.LocalEvildomWarAdmissionTests;
using static Serve100.Game.LocalEvildomWarAdmissionRules;

namespace Serve100.Tests;

internal static class Client110EvildomTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return ("110CN Evildom binds fatigue and party size to the receipt profile for limited and unlimited entry", Profiles);
        yield return ("110CN Evildom shares legacy quotas across a profile upgrade and rejects edited receipts", Upgrade);
    }
    public static IEnumerable<(string,Func<Task>)> FullCases()
    {
        if(Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is {Length:>0} pvf
            &&Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is {Length:>0} profile)
            yield return ("110CN Evildom actual five modes resolve all challenge maps and freeze real rewards before admission",()=>Resources(pvf,profile));
    }
    private static LocalEvildomWarModeDefinition Current(ushort id,bool unlimited=false)
    {
        var legacy=Mode(id);
        return legacy with {MemberCount=(byte)(id is 0 or 1?2:1),Rules=legacy.Rules with {Client110=true,NeedFatigue=8,UnlimitedChallenges=unlimited}};
    }
    private static (LocalAccountSnapshot Account,LocalAssetsSnapshot Assets) Save(LocalAccountSnapshot account,LocalAssetsSnapshot before,LocalEvildomWarAdmissionPlan plan)
    {
        long revision=before.Revision+1;
        var assets=plan.Assets with {Revision=revision,Receipts=plan.Assets.Receipts.ToImmutableDictionary(p=>p.Key,p=>p.Value.Revision==0?p.Value with {Revision=revision}:p.Value)};
        return(LocalAssetsRules.ProposedGameplayAccount(account,before,plan.Character,assets),assets);
    }
    private static Task Profiles()
    {
        foreach(ushort id in new ushort[]{0,1,2,4,6})
        foreach(bool unlimited in new[]{false,true})
        {
            var (account,assets)=Source();
            var mode=Current(id,unlimited);
            var context=Context(account,mode);
            var plan=Plan(account,assets,context,mode,Now);
            Check.Equal((ushort)92,plan.Receipt.FatigueAfter);
            ValidatePlan(account,assets,context,mode,plan);
            var saved=Save(account,assets,plan);
            Check.Equal((ushort)8,ValidateCommitted(saved.Account,saved.Assets,context,mode).FatigueCost);
            Check.Equal((byte)(unlimited?0:1),Read(saved.Assets,Now).WeeklyUsed);
            Check.Throws<InvalidDataException>(()=>ValidateCommitted(saved.Account,saved.Assets,context,Mode(id)));
            Check.Throws<InvalidDataException>(()=>Plan(account,assets,context,mode with {Rules=mode.Rules with {NeedFatigue=30}},Now));
            Check.Throws<InvalidDataException>(()=>Plan(account,assets,context,mode with {Rules=mode.Rules with {Client110=false}},Now));
            var wrong=mode with {MemberCount=(byte)(mode.MemberCount==1?2:4)};
            Check.Throws<InvalidDataException>(()=>Plan(account,assets,Context(account,wrong),wrong,Now));
            var character=account.Selected!;
            foreach(ushort fuel in new ushort[]{7,8})
            {
                var updated=character with {Gameplay=character.Gameplay with {Progression=character.Gameplay.Progression with {Fatigue=fuel}}};
                var limited=account with {Characters=[updated],Selected=updated};
                if(fuel==7)Check.Throws<InvalidDataException>(()=>Plan(limited,assets,context,mode,Now));
                else Check.Equal((ushort)0,Plan(limited,assets,context,mode,Now).Receipt.FatigueAfter);
            }
        }
        return Task.CompletedTask;
    }
    private static Task Upgrade()
    {
        var (account,assets)=Source();
        var old=Mode(0);
        var source=Plan(account,assets,Context(account,old),old,Now);
        Check.Equal((ushort)30,source.Receipt.FatigueCost);
        var first=Save(account,assets,source);
        var mode=Current(2);
        var context=Context(first.Account,mode);
        Check.Throws<InvalidDataException>(()=>Plan(first.Account,first.Assets,context,mode,Now));
        var plan=Plan(first.Account,first.Assets,context,mode,Now.AddDays(7));
        var next=Save(first.Account,first.Assets,plan);
        Check.Equal((byte)1,Read(next.Assets,Now.AddDays(7)).WeeklyUsed);
        foreach(var changed in new[]{plan.Receipt with {Policy=Policy},plan.Receipt with {FatigueCost=30,FatigueAfter=(ushort)(plan.Receipt.FatigueBefore-30)}})
        {
            var forged=next.Assets with {Receipts=next.Assets.Receipts.ToImmutableDictionary(p=>p.Key,p=>p.Value.Revision==next.Assets.Revision
                ?p.Value with {Input=JsonSerializer.Serialize(changed)}:p.Value)};
            Check.Throws<InvalidDataException>(()=>Read(forged,Now));
        }
        return Task.CompletedTask;
    }
    private static Task Resources(string pvf,string profile)
    {
        using var provider=new PvfResourceProvider(pvf,profile,budgetPolicy:ResourceBudgetPolicy.Client110);
        var catalog=new LocalEvildomWarCatalog(provider);
        Check.Equal(5,catalog.Prepare());
        var rewards=new LocalEvildomWarRewardCatalog(catalog,new LocalCommerceCatalog(provider));
        Check.Equal(5,rewards.Prepare());
        foreach(var mode in catalog.Modes)
        {
            Check.True(mode.Rules.Client110);
            Check.Equal(Current(mode.Mode).MemberCount,mode.MemberCount);
            var all=mode.Dungeons.Append(mode.HiddenDungeon).ToArray();
            Check.Equal(6,all.Length);
            Check.True(all.All(d=>d.MapVariants.Length>0&&d.Dungeon.RoomFatigueCost==0&&d.Dungeon.EntryFatigueCost==0));
            if(mode.Mode==4)
            {
                var ids=all.SelectMany(d=>d.MapVariants).Select(v=>checked((int)v.Room.MapId)).Distinct().Order();
                Check.True(ids.SequenceEqual(Enumerable.Range(100000685,24)));
                Check.True(all.Single(d=>d.DungeonId==100000227).MapVariants.Any(v=>v.Room.MapId==100000695&&v.Y==1));
            }
            var (account,assets)=Source();
            var context=Context(account,mode);
            Check.Throws<InvalidDataException>(()=>Plan(account,assets,context,mode,Now));
            var table=rewards.Prepare(mode,account.Selected!,Now);
            var frozen=LocalEvildomWarRewardRules.FreezeForAdmission(table,account,assets,Now,_=>0);
            context=context with {Rewards=frozen};
            var plan=Plan(account,assets,context,mode,Now);
            Check.Equal((ushort)8,plan.Receipt.FatigueCost);
            var saved=Save(account,assets,plan);
            ValidateCommitted(saved.Account,saved.Assets,context,mode);
        }
        return Task.CompletedTask;
    }
}
