namespace Serve100.Game;

// The two special dungeons are independent of the ordinary experience table.
// A character who left the result menu may still enter at the original town gate.
public static class Client110AccelerationAwakening
{
    public static bool MemoryLayer(LocalDungeonDefinition? definition, LocalDungeonRoom room) =>
        definition is { Id: 100003275, MazeIndex: 0, BossX: 1, BossY: 0, QuestConnections.IsEmpty: true }
        && room is { MapId: 100008313, X: 1, Y: 0, Monsters: [
            { Code: 107009972, Level: 99, Type: 3, Dummy: true, BlocksRoom: true, AiScriptIndex: null },
            { Code: 25537, AiScriptIndex: 0, BlocksRoom: true },
            { Code: 5549, AiScriptIndex: 1, BlocksRoom: true },
            { Code: 10556, AiScriptIndex: 2, BlocksRoom: true }],
            CinematicLayer: { MapId: 100008314, X: 1, Y: 0, Companions.IsEmpty: true, Monsters: [var terminal] } }
        && room.MapAliases.SetEquals([100008314]) && terminal == room.Monsters[0];

    // Only the three APCs in the bound base scene can unlock the movie layer.
    // A delayed projection may lack a dead actor even after its receipt committed.
    // Rebuild on a private copy and publish nothing until all three validate.
    internal static LocalDungeonState? VerifyMemoryBattle(LocalAccountSnapshot account, LocalAssetsSnapshot assets,
        LocalDungeonState run, LocalDungeonRoom room)
    {
        ushort first = LocalDungeonNavigation.ActorBase(run);
        bool waiting = false;
        for (int i = 1; i <= 3; i++)
        {
            ushort actor = checked((ushort)(first + i));
            if (!run.DeadActors.Contains(actor) && !assets.Receipts.ContainsKey(LocalDungeonCombatRules.DeathKey(run, room, actor)))
            {
                waiting = true;
                continue;
            }
            run = run with { DeadActors = run.DeadActors.Add(actor) };
            LocalDungeonCombatRules.ReadCommittedDeath(account, assets, run, room, actor, allowScriptTerminal: false);
        }
        return waiting ? null : run;
    }

    public static bool Eligible(LocalCharacter character, byte stage)
    {
        byte packed = character.Gameplay.Progression.GrowType;
        int branch = packed & 15;
        return stage is 1 or 2 or 3 && character.Gameplay.Initialized && character.Job <= 16
            && character.Level >= (stage switch { 1 => 51, 2 => 75, _ => 100 }) && character.Level < 110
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
        if (!designated || skills is null || !run.DungeonCleared || run.CharacterId != character.Id || run.RunId == Guid.Empty)
            throw new InvalidDataException("Level acceleration awakening requires its designated character and cleared run");
        if (stage == 3)
        {
            if (run is not { Gate: 100, RewardLevel: 99, Room: { } room }
                || definition is not { Difficulty: 2, DisableExperience: true, DisableClearReward: true,
                    EntryFatigueCost: 2, RoomFatigueCost: 0, Client110LevelAccelerationExperience: 433698606 }
                || !MemoryLayer(definition, room) || !run.InitializedLayers.Contains((room.X, room.Y))
                || !LocalDungeonScriptTerminal.AwakeningBattleEnded(run, room)
                || !run.DeadActors.Contains(LocalDungeonNavigation.ActorBase(run)))
                throw new InvalidDataException("Memory coffin requires the completed battle and terminal");
            // Preserve the normal level-99 experience path without skipping a missing earlier advancement.
            if (!Eligible(character, stage)) return character;
        }
        else if (!Eligible(character, stage)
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
