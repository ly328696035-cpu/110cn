namespace Serve100.Game;

internal static class LocalPreyQuestRules
{
    // The Big Garden is optional. A clear by any party disqualifies the raid.
    internal static LocalRaidQuestFlags Capture(LocalRaidSharedPhaseCompletion capture,ushort uid)
    {
        if(capture.Stage.Scope is not {RaidType:3,StageIndex:1}||!capture.Stage.Cleared
            ||capture.Participation.ClearEvidence.Values.Any(e=>e.StageIndex==1&&e.Dungeon is 5002 or 291100396))
            return LocalRaidQuestFlags.None;
        return LocalRaidQuestFlags.NoGrandGarden;
    }
}
