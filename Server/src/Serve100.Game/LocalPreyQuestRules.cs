using System.Collections.Immutable;

namespace Serve100.Game;

internal sealed record LocalPreyEncounter(PreyDefenceDispatch Dispatch,Guid Party,uint Dungeon,ImmutableArray<ushort> Entrants);

internal static class LocalPreyQuestRules
{
    internal const ushort Interceptors=8921;
    internal const int MaximumEncounters=7,RequiredDefeats=5;
    internal static LocalRaidSharedParticipation ObserveEntry(LocalRaidSharedParticipation counts,
        LocalRaidMechanicsSnapshot mechanics,LocalRaidSharedRun run)
    {
        if(mechanics.PreyAreas is not {Mode:LocalRaidMode.Normal,Scope:{RaidType:3,StageIndex:0}} areas
            ||mechanics.PreyPresence is not {} presence||presence.Scope!=areas.Scope
            ||presence.Runs.SingleOrDefault(r=>r.RunId==run.RunId&&r.PartyId==run.PartyId) is not {} actual
            ||actual.Dungeon.Value!=run.Prepared.Dungeon||areas.Areas[actual.Area] is not {TypeRaw:5,Dispatch:{} dispatch} slot
            ||slot.Dungeon!=actual.Dungeon.Value)return counts;
        var entrants=run.Members.Where(m=>m.Life==LocalRaidSharedMemberLife.Loading&&actual.Members.Contains(m.Identity.Uid))
            .Select(m=>m.Identity.Uid).ToImmutableArray();
        var key=new LocalRaidSharedClearKey(areas.Scope.PhaseGeneration,run.RunId);
        return counts with {PreyEncounters=counts.PreyEncounters.Add(key,new(dispatch,run.PartyId,run.Prepared.Dungeon,entrants))};
    }

    // One phase, one character. A failed attempt consumes an encounter. The same
    // dispatched unit cannot be credited twice even if the dungeon ID is reused.
    internal static LocalRaidQuestFlags InterceptorCredit(LocalRaidSharedPhaseCompletion capture,ushort uid)
    {
        var scope=capture.Stage.Scope;
        if(scope is not {RaidType:3,StageIndex:0}||!capture.Stage.Cleared)return LocalRaidQuestFlags.None;
        var counts=capture.Participation;
        var defeated=new HashSet<PreyDefenceDispatch>();
        int attempts=0;
        foreach(var (key,entry) in counts.PreyEncounters)
        {
            if(key.PhaseGeneration!=scope.PhaseGeneration||!entry.Entrants.Contains(uid))continue;
            if(++attempts>MaximumEncounters)return LocalRaidQuestFlags.None;
            if(counts.ClearEvidence.TryGetValue(key,out var proof)&&proof.StageIndex==0
                &&proof.Basis==LocalRaidSharedClearBasis.ActualRunClear&&proof.Dungeon==entry.Dungeon
                &&proof.Fence.RaidId==scope.RaidId&&proof.Fence.PhaseGeneration==scope.PhaseGeneration
                &&proof.Fence.RunId==key.RunId&&proof.Fence.PartyId==entry.Party&&proof.Fence.SourceIdentity==scope.SourceIdentity
                &&proof.Participants.Contains(uid))defeated.Add(entry.Dispatch);
        }
        return defeated.Count>=RequiredDefeats?LocalRaidQuestFlags.PreyInterceptors:LocalRaidQuestFlags.None;
    }

    // The Big Garden is optional. A clear by any party disqualifies the raid.
    internal static LocalRaidQuestFlags Capture(LocalRaidSharedPhaseCompletion capture,ushort uid)
    {
        if(capture.Stage.Scope is not {RaidType:3,StageIndex:1}||!capture.Stage.Cleared
            ||capture.Participation.ClearEvidence.Values.Any(e=>e.StageIndex==1&&e.Dungeon is 5002 or 291100396))
            return LocalRaidQuestFlags.None;
        return LocalRaidQuestFlags.NoGrandGarden;
    }
}
