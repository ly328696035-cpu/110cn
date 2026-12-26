namespace Serve100.Game;

internal static class LocalFiendwarQuestRules
{
    internal static LocalRaidQuestFlags AtVictory(StageExecutionState stage,FiendwarDomainSnapshot? world)
    {
        if(stage.Scope is not {RaidType:2,StageIndex:0}||!stage.Cleared||world?.Scope!=stage.Scope)
            return LocalRaidQuestFlags.None;
        var flags=world.BaseWarned?LocalRaidQuestFlags.None:LocalRaidQuestFlags.NoBaseWarning;
        if(!world.CapturedFacilities.Contains(15)&&!world.CapturedFacilities.Contains(17))
            flags|=LocalRaidQuestFlags.NoRadarOrTurret;
        return flags;
    }

    internal static LocalRaidQuestFlags Capture(LocalRaidSharedPhaseCompletion capture,ushort uid)
    {
        var flags=capture.FiendwarConditions;
        // Also exclude a committed facility clear before its area refresh.
        if(capture.Participation.ClearEvidence.Values.Any(e=>e.Dungeon is 5353 or 5357 or 291100349 or 291100351))
            flags&=~LocalRaidQuestFlags.NoRadarOrTurret;
        return flags;
    }
}
