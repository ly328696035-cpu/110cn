using System.Collections.Immutable;

namespace Serve100.Game;

// A missing field in a pre-upgrade settlement proves no special condition.
[Flags]
public enum LocalRaidQuestFlags : ushort
{
    None=0,RaidLeader=1,PartyLeader=2,Deathless=4,NoPhantomClear=8,NoRoxyKill=16,
    NoRestrictedEntry=32,NoCoinSpent=64,ChaosOne=128,ChaosTwo=256,
    NoGrandGarden=512,NoBaseWarning=1024,NoRadarOrTurret=2048,TeamMember=4096,PreyInterceptors=8192
}
internal sealed record LocalRaidQuestRoles(ushort RaidLeader,ImmutableHashSet<ushort> PartyLeaders)
{
    internal ImmutableHashSet<ushort> PartyMembers {get;init;}=[];
}

// Each row is a character's committed quest-eligible phase, independent of card delivery.
public sealed record LocalRaidQuestPhase(Guid RaidId,byte RaidType,byte StageIndex,DateTimeOffset CompletedAt)
{
    public LocalRaidMode Mode {get;init;}
    public LocalRaidQuestFlags QuestFlags {get;init;}
    public string Key=>RaidType switch
    {
        0=>$"anton-phase:{RaidId:N}:{StageIndex}",1=>$"luke-phase:{RaidId:N}:{StageIndex}",
        2=>$"fiendwar-phase:{RaidId:N}:{StageIndex}",
        3=>$"prey-phase:{RaidId:N}:{StageIndex}",6=>$"siroco-phase:{RaidId:N}:{StageIndex}",
        7=>$"ozma-phase:{RaidId:N}:{StageIndex}",_=>throw new InvalidDataException("Unknown quest raid")
    };
}
public interface ILocalRaidPhaseQuestStore
{
    ValueTask<ImmutableArray<LocalRaidQuestPhase>> ReadRecentRaidPhasesAsync(LocalAccountSnapshot account,
        IReadOnlyDictionary<byte,uint> limits,CancellationToken token);
}

public static class LocalRaidPhaseQuestRules
{
    private const ushort Daily=8746,Remnant=16001,DarkCrusade=12435;
    private sealed record Objective(byte Raid,uint Count,int Condition,LocalRaidQuestFlags Required=LocalRaidQuestFlags.None);
    private static readonly Dictionary<ushort,Objective> Objectives=new()
    {
        [Daily]=new(6,2,-1),[Remnant]=new(6,5,-1),[DarkCrusade]=new(7,5,1,LocalRaidQuestFlags.ChaosOne),
        [6742]=new(0,15,2,LocalRaidQuestFlags.TeamMember),[6743]=new(0,15,1,LocalRaidQuestFlags.PartyLeader),
        [6744]=new(0,15,0,LocalRaidQuestFlags.RaidLeader),
        [6755]=new(1,15,2,LocalRaidQuestFlags.TeamMember),[6756]=new(1,15,1,LocalRaidQuestFlags.PartyLeader),
        [6757]=new(1,15,0,LocalRaidQuestFlags.RaidLeader),
        [7004]=new(2,5,12,LocalRaidQuestFlags.NoBaseWarning),[7005]=new(2,10,11,LocalRaidQuestFlags.NoRadarOrTurret),
        [8919]=new(3,30,2),[8923]=new(3,10,14,LocalRaidQuestFlags.NoGrandGarden),
        [LocalPreyQuestRules.Interceptors]=new(3,LocalPreyQuestRules.RequiredDefeats,13,LocalRaidQuestFlags.PreyInterceptors),
        [8924]=new(3,1,15,LocalRaidQuestFlags.Deathless),
        [8728]=new(6,30,2),[8729]=new(6,15,0,LocalRaidQuestFlags.RaidLeader),
        [8730]=new(6,15,1,LocalRaidQuestFlags.PartyLeader),[8731]=new(6,10,16,LocalRaidQuestFlags.NoPhantomClear),
        [8732]=new(6,10,17,LocalRaidQuestFlags.NoRoxyKill),[8733]=new(6,1,15,LocalRaidQuestFlags.Deathless),
        [7028]=new(7,5,18,LocalRaidQuestFlags.NoRestrictedEntry),[7029]=new(7,5,19,LocalRaidQuestFlags.ChaosTwo),
        [7030]=new(7,30,2),[7031]=new(7,5,0,LocalRaidQuestFlags.RaidLeader),
        [7033]=new(7,1,20,LocalRaidQuestFlags.NoCoinSpent)
    };
    private static IEnumerable<ushort> QuestIds=>Objectives.Keys;
    internal static LocalRaidQuestFlags Conditions(LocalRaidSharedPhaseCompletion capture,ushort uid)
    {
        // Old phase snapshots have no capture boundary for the negative conditions.
        if(capture.QuestRoles is not {} roles)return LocalRaidQuestFlags.None;
        var participation=capture.Participation;
        var scope=capture.Stage.Scope;
        if(scope.RaidType==2)return LocalFiendwarQuestRules.Capture(capture,uid);
        if(scope is {RaidType:3,StageIndex:0})return LocalPreyQuestRules.InterceptorCredit(capture,uid);
        if(scope.RaidType==7&&scope.StageIndex==0)
            return Chaos(capture);
        if(scope.StageIndex!=1)return LocalRaidQuestFlags.None;
        var deathless=participation.DeathCounts.GetValueOrDefault(uid)==0?LocalRaidQuestFlags.Deathless:LocalRaidQuestFlags.None;
        if(scope.RaidType==3)return deathless|LocalPreyQuestRules.Capture(capture,uid);
        var flags=roles.RaidLeader==uid?LocalRaidQuestFlags.RaidLeader:LocalRaidQuestFlags.None;
        if(scope.RaidType is 0 or 1 or 6&&roles.PartyLeaders.Contains(uid))flags|=LocalRaidQuestFlags.PartyLeader;
        if(scope.RaidType is 0 or 1&&flags==LocalRaidQuestFlags.None&&roles.PartyMembers.Contains(uid))
            flags|=LocalRaidQuestFlags.TeamMember;
        if(scope.RaidType==6)
        {
            flags|=deathless;
            if(!participation.ClearEvidence.Values.Any(e=>e.Dungeon is 100000243 or 100000244 or 100000355 or 100000356))
                flags|=LocalRaidQuestFlags.NoPhantomClear;
            if(!participation.RoxyKilled)flags|=LocalRaidQuestFlags.NoRoxyKill;
        }
        if(scope.RaidType==7)
        {
            flags|=Chaos(capture);
            if(!participation.OzmaRestrictedEntrants.Contains(uid))flags|=LocalRaidQuestFlags.NoRestrictedEntry;
            if(!participation.OzmaCoinPayers.Contains(uid))flags|=LocalRaidQuestFlags.NoCoinSpent;
        }
        return flags;
    }
    // HARDMODE CLEAR COUNT is frozen independently on each phase, as for party cards and bidding.
    private static LocalRaidQuestFlags Chaos(LocalRaidSharedPhaseCompletion capture)
        =>capture.Stage.Symbols.GetValueOrDefault(201) switch
        {
            1=>LocalRaidQuestFlags.ChaosOne,
            >=2=>LocalRaidQuestFlags.ChaosOne|LocalRaidQuestFlags.ChaosTwo,
            _=>LocalRaidQuestFlags.None
        };
    public static void ValidateObjective(ushort id,string grade,int subtype,ImmutableArray<int> data,
        ImmutableArray<int> checks,string rewardType,string conditionMessage)
    {
        if(id==Daily||!Objectives.TryGetValue(id,out var objective)||objective.Raid==3)return;
        int count=checked((int)objective.Count),raid=objective.Raid,condition=objective.Condition;
        bool match;
        if(ObjectiveCount(id)==2)
            match=grade=="side"&&subtype==(id==DarkCrusade?4:0)&&data.AsSpan().SequenceEqual([0,raid,count,condition,1,raid,count,condition]);
        else
        {
            // Luke has no int data in this 110CN archive. Bind the role to the
            // original task text so swapping titles cannot silently swap credit.
            bool binding=raid==1
                ?data.IsEmpty&&conditionMessage.Trim(' ','\r','\n','\t','\u0060')==(id switch
                {
                    6755=>"作为队员， 通关卢克团队模式15次。 (第二阶段为基础)",
                    6756=>"作为小队队长， 通关卢克团队模式15次。 (第二阶段为基础)",
                    6757=>"作为攻坚队队长， 通关卢克团队模式15次。 (第二阶段为基础)",
                    _=>throw new InvalidDataException("Unknown Luke raid title")
                })
                :data.AsSpan().SequenceEqual([raid==2?0:1,raid,count,condition]);
            match=grade=="title"&&subtype==0&&binding&&(count==1?checks.IsEmpty:checks is [var target]&&target==count);
        }
        if(!match||rewardType!="item")throw new InvalidDataException("Unsupported raid phase objective");
    }
    public static bool HasActive(LocalCharacter character)
        =>QuestIds.Any(character.Gameplay.Quests.Active.ContainsKey);
    internal static bool Tracks(LocalQuestDefinition q)
        =>q.Kind==LocalQuestKind.RaidPhaseClear&&(q.Id==Daily||q.Client110Verified&&Objectives.ContainsKey(q.Id));
    private static uint Count(ushort id)=>Objectives[id].Count;
    internal static uint Required(LocalQuestDefinition q)=>Count(q.Id);
    internal static int ObjectiveCount(ushort id)=>id is Daily or Remnant or DarkCrusade?2:1;
    internal static ImmutableArray<uint> Initial(LocalQuestDefinition q)
        =>Tracks(q)?[..Enumerable.Repeat(Required(q),ObjectiveCount(q.Id))]:[1u];
    // A legacy one-step objective had no trustworthy acceptance time. Rebind it
    // once without inheriting ordinary clears or replaying past raids.
    internal static bool Legacy(LocalQuestDefinition q,LocalActiveQuest active)
        =>q.Id!=Daily&&Tracks(q)&&active is {RaidAcceptedAt:null,Remaining:[0 or 1]};
    // Fiendwar has one phase. Each title displays one counter.
    private static byte RaidType(ushort id)=>Objectives[id].Raid;
    private static int ObjectiveIndex(ushort id,byte raid,byte stage,LocalRaidMode mode,LocalRaidQuestFlags flags)
    {
        if(stage>1||raid!=RaidType(id))return -1;
        if(id==Daily)return stage;
        if(mode!=LocalRaidMode.Normal&&!(raid==6&&mode==LocalRaidMode.Hard)&&!(raid==3&&mode==LocalRaidMode.Guide))return -1;
        var required=Objectives[id].Required;
        if((flags&required)!=required)return -1;
        if(id==LocalPreyQuestRules.Interceptors)return stage==0&&mode==LocalRaidMode.Normal?0:-1;
        if(ObjectiveCount(id)==2)return stage;
        return stage==(raid==2?0:1)?0:-1;
    }
    internal static bool Admitted(ushort id,SessionSnapshot snapshot,LocalAccountSnapshot account,LocalDungeonState? run)
    {
        var projection=snapshot.Get<LocalRaidSharedPlayerProjection>();
        return Objectives.ContainsKey(id)&&run is {Phase:LocalDungeonPhase.Loading or LocalDungeonPhase.Ready,Death:null}&&run.Current(account)
            &&run.RunId!=Guid.Empty&&account.Selected is {Gameplay.Initialized:true,Gameplay.Progression.Hp:>0}
            &&snapshot.Get<LocalTownRecovery>()?.Current(account)!=true
            &&projection is {Runtime:{Phase:LocalRaidSharedRuntimePhase.Running,Admission:not null} runtime,
                Raid:{Phase:LocalRaidPhase.Running} raid,Run:{Entered:true} shared}&&raid.RaidType==RaidType(id)
            &&projection.Current(account,snapshot.Get<LocalChannelState>())&&runtime.RaidId==raid.RaidId
            &&shared.RunId==run.RunId&&runtime.Runs.TryGetValue(shared.PartyId,out var published)&&ReferenceEquals(published,shared)
            &&shared.Members.Any(m=>m.Identity==projection.Identity&&m.Life is LocalRaidSharedMemberLife.Loading or LocalRaidSharedMemberLife.Ready);
    }

    // Only a newly committed phase can wake the town heartbeat. Login and hand-in
    // also consult the permanent ledger so delivery/reconnect order is immaterial.
    public static bool HasNewSettlement(LocalAccountSnapshot account,LocalRaidSharedPlayerProjection? projection,LocalChannelState? channel)
    {
        if(account.Selected is not {} selected||projection?.Runtime is not {} runtime||!projection.Current(account,channel))return false;
        foreach(var id in QuestIds)
        {
            if(selected.Gameplay.Quests.Active.GetValueOrDefault(id) is not {RaidAcceptedAt:{} since} active
                ||active.Remaining.Length!=ObjectiveCount(id))continue;
            foreach(var c in runtime.SettledCompletions.Values)
            {
                var member=c.Members.SingleOrDefault(m=>m.Member.Account==account.Account&&m.Member.Uid==selected.Id
                    &&(m.Eligible||c is {RaidType:3,StageIndex:0,Mode:LocalRaidMode.Normal}&&m.QuestFlags==LocalRaidQuestFlags.PreyInterceptors));
                if(member is null)continue;
                int index=ObjectiveIndex(id,c.RaidType,c.StageIndex,c.Mode,member.QuestFlags);
                if(index>=0&&active.Remaining[index]>0&&c.CompletedAt>since
                    &&!active.Receipts.Contains(new LocalRaidQuestPhase(c.RaidId,c.RaidType,c.StageIndex,c.CompletedAt).Key))return true;
            }
        }
        return false;
    }

    internal static async ValueTask<LocalCharacter> Refresh(ILocalAssetsStore store,LocalAccountSnapshot account,LocalCharacter character,
        ILocalQuestCatalog catalog,CancellationToken token,ushort? claim=null)
    {
        var activeIds=QuestIds.Where(id=>(claim is null||claim==id)&&character.Gameplay.Quests.Active.ContainsKey(id)).ToArray();
        var limits=activeIds.GroupBy(RaidType).ToDictionary(group=>group.Key,group=>group.Max(Count));
        ImmutableArray<LocalRaidQuestPhase> facts=default;
        foreach(var id in activeIds)
        {
            if(catalog.Get(id) is not {} q||!Tracks(q))continue;
            var active=character.Gameplay.Quests.Active[id];
            LocalQuestsRules.ValidateActive(q,active);
            if(store is not ILocalRaidPhaseQuestStore ledger)throw new InvalidDataException("Raid phase settlement store is unavailable");
            if(facts.IsDefault)facts=await ledger.ReadRecentRaidPhasesAsync(account,limits,token);
            var updated=Recount(q,active,facts);
            if(ReferenceEquals(active,updated))continue;
            var state=character.Gameplay.Quests;
            character=character with {Gameplay=character.Gameplay with {Quests=state with {Active=state.Active.SetItem(id,updated)}}};
        }
        return character;
    }

    internal static LocalActiveQuest Recount(LocalQuestDefinition q,LocalActiveQuest active,ImmutableArray<LocalRaidQuestPhase> facts)
    {
        var receipts=ImmutableHashSet.CreateBuilder<string>();
        var remaining=Initial(q).ToArray();
        foreach(var fact in facts)
        {
            if(fact.RaidId==Guid.Empty||fact.RaidType is not (0 or 1 or 2 or 3 or 6 or 7)||fact.StageIndex>1||!Enum.IsDefined(fact.Mode))throw new InvalidDataException("Invalid settled raid phase");
            int index=ObjectiveIndex(q.Id,fact.RaidType,fact.StageIndex,fact.Mode,fact.QuestFlags);
            if(index>=0&&fact.CompletedAt>active.RaidAcceptedAt&&remaining[index]>0&&receipts.Add(fact.Key))
                // Q8921's five kills must all be proven by this single settlement.
                remaining[index]=q.Id==LocalPreyQuestRules.Interceptors?0u:remaining[index]-1;
        }
        if(active.Remaining.SequenceEqual(remaining)&&active.Receipts.SetEquals(receipts))return active;
        return active with {Remaining=remaining.ToImmutableArray(),Receipts=receipts.ToImmutable()};
    }
}
