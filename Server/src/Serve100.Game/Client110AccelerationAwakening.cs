namespace Serve100.Game;

// The two special dungeons are independent of the ordinary experience table.
// A character who left the result menu may still enter at the original town gate.
public static class Client110AccelerationAwakening
{
    public static bool Eligible(LocalCharacter character, byte stage)
    {
        byte packed = character.Gameplay.Progression.GrowType;
        int branch = packed & 15;
        return stage is 1 or 2 && character.Gameplay.Initialized && character.Job <= 16
            && character.Level >= (stage == 1 ? 51 : 75) && character.Level < 110
            && (packed >> 4) == stage - 1
            && (character.Job is 9 or 10 ? branch == 0 : branch is >= 1 and <= 5);
    }

    // The retry button can lead to a free awakening map. Never exempt a retry
    // of the paid source itself. The catalog has already checked the PVF link.
    internal static bool CanChain(SessionSnapshot snapshot, LocalAccountSnapshot account, LocalDungeonState run)
    {
        if (run.Definition is not { Client110LevelAccelerationExperience: > 0, MaterialEntryCost: null } source)
            return false;
        byte stage = (source.Id, source.Client110LevelAccelerationNextDungeon, run.Gate) switch
        {
            (9563, 9582, 7) => 1,
            (9554, 9583, 17) => 2,
            _ => 0
        };
        return stage != 0 && Client110AccelerationRoster.Enabled(snapshot, account, run.CharacterId)
            && Eligible(account.Selected!, stage);
    }

    // At level 51 the event panel advances past the first awakening gate. Only
    // a new ordinary selection may repair a missed gate, never a live room.
    public static bool MissedFirst(SessionSnapshot snapshot, LocalAccountSnapshot account) =>
        CanRecoverFirst(account)
        && snapshot.Get<LocalChannelState>() is null or { Kind: LocalChannelKind.Town }
        && snapshot.Get<LocalDungeonState>() is not { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready }
        && Client110AccelerationRoster.Enabled(snapshot, account, account.Selected!.Id);

    private static bool CanRecoverFirst(LocalAccountSnapshot account) =>
        account.Phase == LocalEntryPhase.Selected && account.Selected is { } character
        && !LocalTutorialRules.Pending(character) && Eligible(character, 1);

    internal static LocalGameplayProfile RecoverFirst(LocalAccountSnapshot account, ILocalSkillCatalog skills)
    {
        if (!CanRecoverFirst(account))
            throw new InvalidDataException("Missing first awakening requires a qualified selection");
        var character = account.Selected!;
        byte grow = checked((byte)(character.Gameplay.Progression.GrowType | 0x10));
        return LocalSkillsRules.Advance(character.Job, character.Level, character.Gameplay, grow, skills);
    }

    // Called only after the normal settlement receipt has been validated and replay excluded.
    internal static LocalCharacter Complete(LocalCharacter character, LocalDungeonState run,
        bool designated, ILocalSkillCatalog? skills)
    {
        var definition = run.Definition!;
        byte stage = definition.Client110AccelerationAwakening;
        if (!designated || skills is null || !Eligible(character, stage)
            || !run.DungeonCleared || run.CharacterId != character.Id || run.RunId == Guid.Empty
            || definition is not { Difficulty: 2, DisableExperience: true, DisableClearReward: true,
                DisableDrops: true, EntryFatigueCost: 0, RoomFatigueCost: 0, Client110LevelAccelerationExperience: 0 }
            || (stage, definition.Id, run.Gate) is not ((1, 9582, 7) or (2, 9583, 17))
            || LocalDungeonSettlementRules.EffectiveSettlementRoom(run) is not { Monsters: [{ Type: 3, BlocksRoom: true } boss] } scene
            || (stage, scene.MapId, boss.Code) is not ((1, 53762, 70226) or (2, 53707, 63464))
            || !run.DeadActors.Contains(LocalDungeonNavigation.ActorBase(run with { Room = scene })))
            throw new InvalidDataException("Level acceleration awakening lacks its qualified character or cleared boss");

        byte grow = checked((byte)((character.Gameplay.Progression.GrowType & 15) | stage << 4));
        try
        {
            return character with { Gameplay = LocalSkillsRules.Advance(character.Job, character.Level, character.Gameplay, grow, skills) };
        }
        catch (LocalSkillRuleException error)
        {
            throw new InvalidDataException("Level acceleration awakening skill projection failed", error);
        }
    }
}
