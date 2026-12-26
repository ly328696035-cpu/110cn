using System.Collections.Immutable;

namespace Serve100.Game;

// Each row is an eligible character's committed phase, independent of card delivery.
public sealed record LocalSirocoQuestPhase(Guid RaidId,byte StageIndex,DateTimeOffset CompletedAt)
{
    public LocalRaidMode Mode {get;init;}
    public string Key=>$"siroco-phase:{RaidId:N}:{StageIndex}";
}
public interface ILocalSirocoQuestStore
{
    ValueTask<ImmutableArray<LocalSirocoQuestPhase>> ReadRecentSirocoPhasesAsync(LocalAccountSnapshot account,CancellationToken token);
}

public static class LocalSirocoQuestRules
{
    private const ushort Daily=8746,Remnant=16001;
    private static readonly ushort[] QuestIds=[Daily,Remnant];
    public static bool HasActive(LocalCharacter character)
        =>QuestIds.Any(character.Gameplay.Quests.Active.ContainsKey);
    internal static bool Tracks(LocalQuestDefinition q)
        =>q.Kind==LocalQuestKind.RaidPhaseClear&&(q.Id==Daily||q.Client110Verified&&q.Id==Remnant);
    internal static uint Required(LocalQuestDefinition q)=>q.Id==Daily?2u:5u;
    internal static ImmutableArray<uint> Initial(LocalQuestDefinition q)
        =>Tracks(q)?[Required(q),Required(q)]:[1u];
    // Older 110CN saves have one client-owned step and no acceptance time. Bind this
    // non-abandonable side quest once on upgrade, never credit pre-acceptance history.
    internal static bool Legacy(LocalQuestDefinition q,LocalActiveQuest active)
        =>q.Id==Remnant&&Tracks(q)&&active is {RaidAcceptedAt:null,Remaining:[0 or 1]};
    private static bool Counts(ushort id,LocalRaidMode mode)
        =>id==Daily||mode is LocalRaidMode.Normal or LocalRaidMode.Hard;
    internal static bool Admitted(SessionSnapshot snapshot,LocalAccountSnapshot account,LocalDungeonState? run)
    {
        var projection=snapshot.Get<LocalRaidSharedPlayerProjection>();
        return run is {Phase:LocalDungeonPhase.Loading or LocalDungeonPhase.Ready,Death:null}&&run.Current(account)
            &&run.RunId!=Guid.Empty&&account.Selected is {Gameplay.Initialized:true,Gameplay.Progression.Hp:>0}
            &&snapshot.Get<LocalTownRecovery>()?.Current(account)!=true
            &&projection is {Runtime:{Phase:LocalRaidSharedRuntimePhase.Running,Admission:not null} runtime,
                Raid:{RaidType:6,Phase:LocalRaidPhase.Running} raid,Run:{Entered:true} shared}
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
            if(selected.Gameplay.Quests.Active.GetValueOrDefault(id) is not {RaidAcceptedAt:{} since,Remaining.Length:2} active)continue;
            if(runtime.SettledCompletions.Values.Any(c=>c.RaidType==6&&c.StageIndex<2&&Counts(id,c.Mode)&&active.Remaining[c.StageIndex]>0
                &&c.CompletedAt>since&&c.Members.Any(m=>m.Eligible&&m.Member.Account==account.Account&&m.Member.Uid==selected.Id)
                &&!active.Receipts.Contains(new LocalSirocoQuestPhase(c.RaidId,c.StageIndex,c.CompletedAt).Key)))return true;
        }
        return false;
    }

    internal static async ValueTask<LocalCharacter> Refresh(ILocalAssetsStore store,LocalAccountSnapshot account,LocalCharacter character,
        ILocalQuestCatalog catalog,CancellationToken token,ushort? claim=null)
    {
        ImmutableArray<LocalSirocoQuestPhase> facts=default;
        foreach(var id in QuestIds)
        {
            if(claim is not null&&claim!=id||!character.Gameplay.Quests.Active.TryGetValue(id,out var active)
                ||catalog.Get(id) is not {} q||!Tracks(q))continue;
            LocalQuestsRules.ValidateActive(q,active);
            if(store is not ILocalSirocoQuestStore ledger)throw new InvalidDataException("Siroco phase settlement store is unavailable");
            if(facts.IsDefault)facts=await ledger.ReadRecentSirocoPhasesAsync(account,token);
            var updated=Recount(q,active,facts);
            if(ReferenceEquals(active,updated))continue;
            var state=character.Gameplay.Quests;
            character=character with {Gameplay=character.Gameplay with {Quests=state with {Active=state.Active.SetItem(id,updated)}}};
        }
        return character;
    }

    internal static LocalActiveQuest Recount(LocalQuestDefinition q,LocalActiveQuest active,ImmutableArray<LocalSirocoQuestPhase> facts)
    {
        var receipts=ImmutableHashSet.CreateBuilder<string>();
        uint[] remaining=[Required(q),Required(q)];
        foreach(var fact in facts)
        {
            if(fact.RaidId==Guid.Empty||fact.StageIndex>1||!Enum.IsDefined(fact.Mode))throw new InvalidDataException("Invalid settled Siroco phase");
            if(Counts(q.Id,fact.Mode)&&fact.CompletedAt>active.RaidAcceptedAt&&remaining[fact.StageIndex]>0&&receipts.Add(fact.Key))
                remaining[fact.StageIndex]--;
        }
        if(active.Remaining.SequenceEqual(remaining)&&active.Receipts.SetEquals(receipts))return active;
        return active with {Remaining=remaining.ToImmutableArray(),Receipts=receipts.ToImmutable()};
    }
}
