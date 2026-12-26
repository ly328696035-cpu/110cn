using System.Collections.Immutable;

namespace Serve100.Game;

// Each row is an eligible character's committed phase, independent of card delivery.
public sealed record LocalRaidQuestPhase(Guid RaidId,byte RaidType,byte StageIndex,DateTimeOffset CompletedAt)
{
    public LocalRaidMode Mode {get;init;}
    public string Key=>RaidType==6?$"siroco-phase:{RaidId:N}:{StageIndex}":$"ozma-phase:{RaidId:N}:{StageIndex}";
}
public interface ILocalRaidPhaseQuestStore
{
    ValueTask<ImmutableArray<LocalRaidQuestPhase>> ReadRecentRaidPhasesAsync(LocalAccountSnapshot account,
        uint sirocoLimit,uint ozmaLimit,CancellationToken token);
}

public static class LocalRaidPhaseQuestRules
{
    private const ushort Daily=8746,Remnant=16001,SirocoTitle=8728,OzmaTitle=7030;
    private static readonly ushort[] QuestIds=[Daily,Remnant,SirocoTitle,OzmaTitle];
    public static bool HasActive(LocalCharacter character)
        =>QuestIds.Any(character.Gameplay.Quests.Active.ContainsKey);
    internal static bool Tracks(LocalQuestDefinition q)
        =>q.Kind==LocalQuestKind.RaidPhaseClear&&(q.Id==Daily||q.Client110Verified&&q.Id is Remnant or SirocoTitle or OzmaTitle);
    private static uint Count(ushort id)=>id switch
    {
        Daily=>2,Remnant=>5,SirocoTitle or OzmaTitle=>30,
        _=>throw new InvalidDataException("Unknown raid phase quest")
    };
    internal static uint Required(LocalQuestDefinition q)=>Count(q.Id);
    internal static int ObjectiveCount(ushort id)=>id is Daily or Remnant?2:1;
    internal static ImmutableArray<uint> Initial(LocalQuestDefinition q)
        =>Tracks(q)?[..Enumerable.Repeat(Required(q),ObjectiveCount(q.Id))]:[1u];
    // A legacy one-step objective had no trustworthy acceptance time. Rebind it
    // once without inheriting ordinary clears or replaying past raids.
    internal static bool Legacy(LocalQuestDefinition q,LocalActiveQuest active)
        =>q.Id!=Daily&&Tracks(q)&&active is {RaidAcceptedAt:null,Remaining:[0 or 1]};
    // Stage 1 is the final settlement. Both title quests display one counter.
    private static byte RaidType(ushort id)=>(byte)(id==OzmaTitle?7:6);
    private static int ObjectiveIndex(ushort id,byte raid,byte stage,LocalRaidMode mode)
    {
        if(stage>1||raid!=RaidType(id))return -1;
        if(id==Daily)return stage;
        if(mode!=LocalRaidMode.Normal&&(mode!=LocalRaidMode.Hard||id==OzmaTitle))return -1;
        if(id==Remnant)return stage;
        return stage==1?0:-1;
    }
    internal static bool Admitted(ushort id,SessionSnapshot snapshot,LocalAccountSnapshot account,LocalDungeonState? run)
    {
        var projection=snapshot.Get<LocalRaidSharedPlayerProjection>();
        return run is {Phase:LocalDungeonPhase.Loading or LocalDungeonPhase.Ready,Death:null}&&run.Current(account)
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
                int index=ObjectiveIndex(id,c.RaidType,c.StageIndex,c.Mode);
                if(index>=0&&active.Remaining[index]>0&&c.CompletedAt>since
                    &&c.Members.Any(m=>m.Eligible&&m.Member.Account==account.Account&&m.Member.Uid==selected.Id)
                    &&!active.Receipts.Contains(new LocalRaidQuestPhase(c.RaidId,c.RaidType,c.StageIndex,c.CompletedAt).Key))return true;
            }
        }
        return false;
    }

    internal static async ValueTask<LocalCharacter> Refresh(ILocalAssetsStore store,LocalAccountSnapshot account,LocalCharacter character,
        ILocalQuestCatalog catalog,CancellationToken token,ushort? claim=null)
    {
        var activeIds=QuestIds.Where(id=>(claim is null||claim==id)&&character.Gameplay.Quests.Active.ContainsKey(id)).ToArray();
        uint sirocoLimit=activeIds.Where(id=>id!=OzmaTitle).Select(Count).DefaultIfEmpty(0u).Max();
        uint ozmaLimit=activeIds.Contains(OzmaTitle)?Count(OzmaTitle):0;
        ImmutableArray<LocalRaidQuestPhase> facts=default;
        foreach(var id in activeIds)
        {
            if(catalog.Get(id) is not {} q||!Tracks(q))continue;
            var active=character.Gameplay.Quests.Active[id];
            LocalQuestsRules.ValidateActive(q,active);
            if(store is not ILocalRaidPhaseQuestStore ledger)throw new InvalidDataException("Raid phase settlement store is unavailable");
            if(facts.IsDefault)facts=await ledger.ReadRecentRaidPhasesAsync(account,sirocoLimit,ozmaLimit,token);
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
            if(fact.RaidId==Guid.Empty||fact.RaidType is not (6 or 7)||fact.StageIndex>1||!Enum.IsDefined(fact.Mode))throw new InvalidDataException("Invalid settled raid phase");
            int index=ObjectiveIndex(q.Id,fact.RaidType,fact.StageIndex,fact.Mode);
            if(index>=0&&fact.CompletedAt>active.RaidAcceptedAt&&remaining[index]>0&&receipts.Add(fact.Key))
                remaining[index]--;
        }
        if(active.Remaining.SequenceEqual(remaining)&&active.Receipts.SetEquals(receipts))return active;
        return active with {Remaining=remaining.ToImmutableArray(),Receipts=receipts.ToImmutable()};
    }
}
