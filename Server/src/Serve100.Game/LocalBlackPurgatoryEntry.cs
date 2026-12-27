using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace Serve100.Game;

public readonly record struct LocalBlackPurgatoryEntryCounts(long Day,long Week,byte DailyUsed,byte WeeklyUsed);
public sealed record LocalBlackPurgatoryEntryReceipt(string Policy,Guid Owner,long Epoch,ushort CharacterId,long SelectionGeneration,
    LocalBlackPurgatoryRunIdentity Identity,DateTimeOffset EnteredAt,long Day,long Week,byte DailyOrdinal,byte WeeklyOrdinal,
    byte DailyLimit,byte WeeklyLimit,ushort FatigueCost,ushort FatigueBefore,ushort FatigueAfter,string QuotaHash);
public sealed record LocalBlackPurgatoryEntryPlan(LocalCharacter Character,LocalAssetsSnapshot Assets,
    LocalBlackPurgatoryEntryReceipt Receipt,LocalBlackPurgatoryEntryCounts Counts,LocalDungeonState Run,LocalBlackPurgatoryModeDefinition Mode)
{
    // Only for prepared-write revalidation. The roster and the quest waiver are never persisted.
    internal SessionSnapshot? Access {get;init;}
}
public static class LocalBlackPurgatoryEntryRules
{
    public const string Policy="LocalBlackPurgatorySharedEntry/v1";
    public const string UnlimitedPolicy="LocalBlackPurgatoryUnlimitedChallenges/v1";
    private const string Policy110="LocalBlackPurgatorySharedEntry/110/v1";
    private const string UnlimitedPolicy110="LocalBlackPurgatoryUnlimitedChallenges/110/v1";
    public const ushort LegacyFatigue=30;
    public const ushort Client110Fatigue=8;
    private const string Prefix="black-purgatory-entry:";
    public static string RunKey(Guid id)=>Prefix+"run:"+id.ToString("N");
    private static string DayKey(long day,byte ordinal)=>Prefix+"day:"+day.ToString(CultureInfo.InvariantCulture)+":"+ordinal;
    private static string WeekKey(long week,byte ordinal)=>Prefix+"week:"+week.ToString(CultureInfo.InvariantCulture)+":"+ordinal;
    public static LocalBlackPurgatoryEntryCounts Read(LocalAssetsSnapshot assets,DateTimeOffset now)
    {
        var periods=LocalOculusEntryRules.Periods(now);long day=periods.Day,week=periods.Week;int daily=0,weekly=0;
        var expected=new HashSet<string>(StringComparer.Ordinal);var entries=new List<LocalBlackPurgatoryEntryReceipt>();
        foreach(var pair in assets.Receipts.Where(row=>row.Key.StartsWith(Prefix+"run:",StringComparison.Ordinal)).OrderBy(row=>row.Value.Revision))
        {
            var saved=pair.Value;LocalBlackPurgatoryEntryReceipt entry;
            try {entry=JsonSerializer.Deserialize<LocalBlackPurgatoryEntryReceipt>(saved.Input)??throw new InvalidDataException("Empty Black Purgatory admission");}
            catch(JsonException error){throw new InvalidDataException("Malformed Black Purgatory admission",error);}
            var observed=LocalOculusEntryRules.Periods(entry.EnteredAt);
            bool unlimited=entry.Policy is UnlimitedPolicy or UnlimitedPolicy110;
            bool client110=entry.Policy is Policy110 or UnlimitedPolicy110;
            if(entry.Policy is not (Policy or UnlimitedPolicy or Policy110 or UnlimitedPolicy110)||entry.Identity is null||!entry.Identity.Valid||pair.Key!=RunKey(entry.Identity.ChallengeId)
                ||saved.Key!=pair.Key||saved.Result!="admitted"||saved.Revision<=0||saved.Revision>assets.Revision||!saved.Grants.IsEmpty
                ||entry.Owner==Guid.Empty||entry.CharacterId!=assets.CharacterId||entry.Epoch<=0||entry.SelectionGeneration<=0
                ||entry.EnteredAt.Offset!=TimeSpan.Zero||entry.Day<observed.Day||entry.Week<observed.Week
                ||entry.Day<20000101||entry.Week<19991230||entry.DailyLimit!=1||entry.WeeklyLimit!=2
                ||!unlimited&&(entry.DailyOrdinal is <1 or >1||entry.WeeklyOrdinal is <1 or >2)
                ||unlimited&&(entry.DailyOrdinal!=0||entry.WeeklyOrdinal!=0)||entry.FatigueCost!=(client110?Client110Fatigue:LegacyFatigue)
                ||entry.FatigueBefore<entry.FatigueCost||entry.FatigueAfter!=entry.FatigueBefore-entry.FatigueCost
                ||entry.QuotaHash is not {Length:64}||JsonSerializer.Serialize(entry)!=saved.Input)
                throw new InvalidDataException("Black Purgatory admission facts conflict with their source and original owner");
            foreach(string key in unlimited?new[]{pair.Key}:new[]{pair.Key,DayKey(entry.Day,entry.DailyOrdinal),WeekKey(entry.Week,entry.WeeklyOrdinal)})
            {
                if(!expected.Add(key)||!assets.Receipts.TryGetValue(key,out var copy)||copy.Input!=saved.Input||copy.Result!=saved.Result
                    ||copy.Revision!=saved.Revision||!copy.Grants.IsEmpty)throw new InvalidDataException("Black Purgatory admission lacks its unique jointly committed period indexes");
            }
            entries.Add(entry);day=Math.Max(day,entry.Day);week=Math.Max(week,entry.Week);
        }
        if(assets.Receipts.Keys.Any(key=>key.StartsWith(Prefix,StringComparison.Ordinal)&&!expected.Contains(key)))throw new InvalidDataException("Orphan Black Purgatory admission index");
        daily=entries.Count(entry=>entry.Policy is (Policy or Policy110)&&entry.Day==day);
        weekly=entries.Count(entry=>entry.Policy is (Policy or Policy110)&&entry.Week==week);
        if(daily>1||weekly>2)throw new InvalidDataException("Black Purgatory shared quotas were overdrawn");
        return new(day,week,(byte)daily,(byte)weekly);
    }
    // C1851 and the end of the countdown both consult fresh inventories under the
    // participants' session reservations. Client quest projections are not admission proof.
    internal static (LocalBlackPurgatoryEntryCounts Counts,LocalProgressionState Progress) CheckAdmission(
        LocalAccountSnapshot account,LocalAssetsSnapshot before,LocalBlackPurgatoryModeDefinition mode,
        long selectionGeneration,DateTimeOffset now,SessionSnapshot? access)
    {
        LocalAssetsRules.Validate(before,account);
        if(account.Phase!=LocalEntryPhase.Selected||account.Selected is not {Level:>=100,Gameplay.Initialized:true} character
            ||selectionGeneration<=0)
            throw new InvalidDataException("Black Purgatory requires an initialized level 100 selection");
        ushort cost=mode.Rules.NeedFatigue;
        if(cost is not (LegacyFatigue or Client110Fatigue)||mode.Mazes.IsDefaultOrEmpty
            ||mode.Mazes.Any(row=>row.Dungeon.EntryFatigueCost!=cost||row.Dungeon.RoomFatigueCost!=0))
            throw new InvalidDataException("Black Purgatory entry fee differs from its frozen mode");
        if(character.Gameplay.Quests.Cleared.GetValueOrDefault((ushort)12392)==0)
        {
            if(cost!=Client110Fatigue||access is null||access.Get<LocalAccountSnapshot>()!=account
                ||access.Get<LocalChannelState>() is not {Kind:LocalChannelKind.SpecialLobby,SpecialChannelId:73,
                    Ready:true,PendingPlacement:false,RelaxedClient110Admission:true} channel||channel.SelectionGeneration!=selectionGeneration
                ||!Client110WorldAccess.Eligible(access with
                    {Modules=access.Modules!.SetItem(typeof(LocalAssetsSnapshot),before)},character))
                throw new InvalidDataException("Black Purgatory requires quest 12392 or a current 110CN world designation");
        }
        var quota=mode.Rules.EntryQuota??throw new InvalidDataException("Black Purgatory quota source is unavailable");
        if(quota.DailyLimit!=1||quota.WeeklyLimit!=2||quota.SourceHash.Length!=64
            ||!quota.RawColumns.SequenceEqual(new[]{0,4,100000521,100000526,100000527,100002663,1,0,2}))
            throw new InvalidDataException("Black Purgatory quota source changed");
        var counts=Read(before,now);
        if(!mode.Rules.UnlimitedChallenges&&(counts.DailyUsed>=quota.DailyLimit||counts.WeeklyUsed>=quota.WeeklyLimit))
            throw new InvalidDataException("Black Purgatory shared daily or weekly admission is exhausted");
        var progress=LocalProgressionRules.RefreshFatigue(character.Gameplay.Progression,now);
        if(progress.Hp==0||progress.Fatigue<cost)
            throw new InvalidDataException($"Black Purgatory requires a living character with {cost} fatigue");
        return (counts,progress);
    }
    public static LocalBlackPurgatoryEntryPlan Plan(LocalAccountSnapshot account,LocalAssetsSnapshot before,LocalDungeonState run,
        LocalBlackPurgatoryModeDefinition mode,long selectionGeneration,DateTimeOffset now,SessionSnapshot? access=null)
    {
        var (counts,progress)=CheckAdmission(account,before,mode,selectionGeneration,now,access);
        var character=account.Selected!;var marker=run.BlackPurgatoryEntry;var quota=mode.Rules.EntryQuota!;
        if(marker is null||!marker.Matches(run)||marker.Mode!=mode.Mode||marker.ModeHash!=mode.SourceHash||selectionGeneration<=0
            ||run.Owner!=account.OwnerGuid||run.Epoch!=account.Epoch||run.CharacterId!=character.Id||run.Phase!=LocalDungeonPhase.Loading
            ||run.Room!=run.Definition!.Start||run.Death is not null||run.DungeonCleared||!run.DeadActors.IsEmpty
            ||marker.MemberCharacters.Length!=(mode.Mode==0?4:1)
            ||run.Definition.EntryFatigueCost!=mode.Rules.NeedFatigue||run.Definition.RoomFatigueCost!=0
            ||before.Receipts.ContainsKey(RunKey(marker.ChallengeId)))throw new InvalidDataException("Black Purgatory admission lacks its unchanged qualified fresh scene");
        ushort remaining=checked((ushort)(progress.Fatigue-mode.Rules.NeedFatigue));
        var next=character with {Gameplay=character.Gameplay with {Progression=progress with {Fatigue=remaining}}};
        string policy=mode.Rules.NeedFatigue==Client110Fatigue
            ?mode.Rules.UnlimitedChallenges?UnlimitedPolicy110:Policy110
            :mode.Rules.UnlimitedChallenges?UnlimitedPolicy:Policy;
        var receipt=new LocalBlackPurgatoryEntryReceipt(policy,account.OwnerGuid,account.Epoch,character.Id,selectionGeneration,marker,
            now.ToUniversalTime(),counts.Day,counts.Week,mode.Rules.UnlimitedChallenges?(byte)0:(byte)(counts.DailyUsed+1),mode.Rules.UnlimitedChallenges?(byte)0:(byte)(counts.WeeklyUsed+1),quota.DailyLimit,quota.WeeklyLimit,
            mode.Rules.NeedFatigue,progress.Fatigue,remaining,quota.SourceHash);
        string input=JsonSerializer.Serialize(receipt);string key=RunKey(marker.ChallengeId);
        var assets=LocalAssetMutations.PlanChange(account,before,[],[],new(),new(key,input,"admitted"));
        if(!mode.Rules.UnlimitedChallenges)assets=LocalReceiptChanges.Add(
            LocalReceiptChanges.Add(assets,new(DayKey(receipt.Day,receipt.DailyOrdinal),input,"admitted")),
            new(WeekKey(receipt.Week,receipt.WeeklyOrdinal),input,"admitted"));
        return new(next,assets,receipt,mode.Rules.UnlimitedChallenges?counts:new(counts.Day,counts.Week,receipt.DailyOrdinal,receipt.WeeklyOrdinal),run,mode)
            {Access=character.Gameplay.Quests.Cleared.GetValueOrDefault((ushort)12392)==0?access:null};
    }
    public static void ValidatePlan(LocalAccountSnapshot account,LocalAssetsSnapshot before,LocalBlackPurgatoryEntryPlan plan)
    {
        var layout=LocalBlackPurgatoryLayoutRules.Create(plan.Mode,plan.Receipt.Identity.ChallengeId);
        if(JsonSerializer.Serialize(layout.Dungeon)!=JsonSerializer.Serialize(plan.Run.Definition))
            throw new InvalidDataException("Black Purgatory admission changed its frozen complete layout");
        var expected=Plan(account,before,plan.Run,plan.Mode,plan.Receipt.SelectionGeneration,plan.Receipt.EnteredAt,plan.Access);
        if(expected.Receipt!=plan.Receipt||expected.Counts!=plan.Counts||expected.Character!=plan.Character||!LocalItemRules.SameAssets(expected.Assets,plan.Assets))
            throw new InvalidDataException("Black Purgatory prepared admission differs from the complete frozen plan");
    }
    public static LocalBlackPurgatoryEntryReceipt Require(LocalAccountSnapshot account,LocalAssetsSnapshot assets,LocalDungeonState run)
    {
        _=Read(assets,DateTimeOffset.UtcNow);var marker=run.BlackPurgatoryEntry;
        if(marker is null||!marker.Matches(run)||!assets.Receipts.TryGetValue(RunKey(marker.ChallengeId),out var saved))throw new InvalidDataException("Black Purgatory scene lacks committed admission");
        var receipt=JsonSerializer.Deserialize<LocalBlackPurgatoryEntryReceipt>(saved.Input)!;
        if(receipt.FatigueCost!=run.Definition!.EntryFatigueCost||!assets.Current(account)||!run.Current(account)||receipt.Owner!=run.FactOwner||receipt.Epoch!=run.FactEpoch||receipt.CharacterId!=account.Selected?.Id
            ||JsonSerializer.Serialize(receipt.Identity)!=JsonSerializer.Serialize(marker))throw new InvalidDataException("Black Purgatory scene differs from committed original admission");return receipt;
    }
}
