namespace Serve100.Game;

// Unknown Forest has a shared weekly quota but no ticket or fatigue cost.
public sealed record Client110ForestAdmission(uint DungeonId, long Week,
    System.Collections.Immutable.ImmutableArray<LocalAccountSnapshot> Members, Func<bool> IsCurrent)
{
    public void Validate()
    {
        if (DungeonId is not (Client110AdvancedDungeonWeeklyRules.UnknownForestNormalDungeonId
                or Client110AdvancedDungeonWeeklyRules.UnknownForestEvilDungeonId)
            || Members.IsDefaultOrEmpty || Members.Length > 6
            || Members.Any(a => a.Selected is not { Id: > 0 } || a.OwnerGuid == Guid.Empty)
            || Members.DistinctBy(a => a.Account, StringComparer.Ordinal).Count() != Members.Length
            || Members.DistinctBy(a => a.Selected!.Id).Count() != Members.Length)
            throw new InvalidDataException("Invalid Unknown Forest admission");
    }
}

// A paid solo run or strict legion cohort carries its quota alongside its original payment.
public sealed record Client110AdvancedAdmission(
    IClient110AdvancedDungeonStore Store, uint DungeonId, DateTimeOffset At, Func<DateTimeOffset> Clock,
    Client110NoblessePersistedState? Board = null, Guid PreviousRunId = default)
{
    public Client110LegionQuota? Legion { get; init; }

    public long Week => Client110AdvancedDungeonWeeklyRules.CurrentWeek(At);

    public static bool IsEnhancedTicket(System.Collections.Immutable.ImmutableArray<uint> priority, uint ticket)
        => ticket != 0 && !priority.IsDefaultOrEmpty && priority.Contains(ticket);

    public static Client110AdvancedDungeonWeeklyState Enter(
        Client110AdvancedDungeonWeeklyState previous, long week, ushort actor, uint dungeonId)
    {
        if (previous.Week > week || !Client110AdvancedDungeonWeeklyRules.HasEntryRemaining(previous, week, actor, dungeonId))
            throw new InvalidDataException("Advanced dungeon weekly quota exhausted or week changed");
        return Client110AdvancedDungeonWeeklyRules.RecordEntry(previous, week, actor, dungeonId);
    }

    public void ValidateBoard(LocalAccountSnapshot account, Client110NoblessePersistedState? saved)
    {
        if (DungeonId != Client110AdvancedDungeonWeeklyRules.NoblesseBoardFinalDungeonId && Board is null)
            return;
        if (DungeonId != Client110AdvancedDungeonWeeklyRules.NoblesseBoardFinalDungeonId
            || Board is not { BoardInitialized: true, RoomState: 1, Areas.Length: 48, LastRunSucceeded: false } next
            || next.ActiveCharacterId != account.Selected?.Id || next.RewardRunId == Guid.Empty
            || next.RewardRunId == PreviousRunId || saved is null
            || saved.RunCounter != next.RunCounter - 1 || saved.RewardRunId != PreviousRunId
            || saved.RewardDeliverySequence != next.RewardDeliverySequence
            || saved.BoardInitialized && saved.RoomState is 0 or 1 or 2 or 3
            || saved.LastRunSucceeded && !saved.LootItems.IsDefaultOrEmpty
            || !saved.PendingAssignments.IsDefaultOrEmpty
            || saved.HasSavedData && saved.ActiveCharacterId == next.ActiveCharacterId && saved.Difficulty != next.Difficulty)
            throw new InvalidDataException("Noblesse board changed before admission");
    }
}
