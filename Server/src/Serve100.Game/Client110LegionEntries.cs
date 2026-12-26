using System.Collections.Immutable;

namespace Serve100.Game;

public enum Client110LegionSlot { Ispins, Cloister, Dusky }

public sealed record Client110LegionQuota(Client110LegionSlot Slot, ushort Limit);

public sealed record Client110LegionEntries(long WeekKey, ushort Ispins = 0, ushort Cloister = 0,
    ushort Dusky = 0, ushort PreBakal = 0)
{
    public ImmutableDictionary<Guid, string> PreBakalAttempts { get; init; } = ImmutableDictionary<Guid, string>.Empty;

    // Same Thursday 06:00 UTC+8 boundary as paid admissions. Keep the existing host's tick key.
    public static long CurrentWeek(DateTimeOffset now)
    {
        var day = now.UtcDateTime.AddHours(2).Date;
        return day.AddDays(-((7 + (int)day.DayOfWeek - (int)DayOfWeek.Thursday) % 7)).Ticks;
    }

    public static Client110LegionEntries ForWeek(Client110LegionEntries? stored, long week)
    {
        if (stored?.WeekKey > week)
            throw new InvalidDataException("Legion admission belongs to an earlier week");
        return stored?.WeekKey == week ? stored : new(week);
    }

    public Client110LegionEntries Enter(Client110LegionQuota quota) => quota.Slot switch
    {
        Client110LegionSlot.Ispins when Ispins < quota.Limit => this with { Ispins = checked((ushort)(Ispins + 1)) },
        Client110LegionSlot.Cloister when Cloister < quota.Limit => this with { Cloister = checked((ushort)(Cloister + 1)) },
        Client110LegionSlot.Dusky when Dusky < quota.Limit => this with { Dusky = checked((ushort)(Dusky + 1)) },
        _ => throw new InvalidDataException("Legion weekly quota exhausted")
    };

    public static string PreBakalRoster(ImmutableArray<LocalAccountSnapshot> members, Guid attempt, int limit)
    {
        if (members.IsDefaultOrEmpty || members.Length > 4 || attempt == Guid.Empty || limit is < 1 or > ushort.MaxValue
            || members.Any(m => !LocalEntryRules.Owns(m, m.OwnerGuid) || m.Selected is null
                || m.Phase is not (LocalEntryPhase.Selected or LocalEntryPhase.TownReady))
            || members.Select(m => m.Account).Distinct(StringComparer.Ordinal).Count() != members.Length
            || members.Select(m => m.OwnerGuid).Distinct().Count() != members.Length
            || members.Select(m => m.Selected!.Id).Distinct().Count() != members.Length)
            throw new InvalidDataException("Invalid Pre-Bakal admission roster");
        return string.Join(",", members.Select(m => m.Selected!.Id).Order());
    }

    public Client110LegionEntries EnterPreBakal(Guid attempt, string roster, int limit)
    {
        if (PreBakalAttempts.TryGetValue(attempt, out var original))
            return original == roster ? this : throw new InvalidDataException("Pre-Bakal admission roster changed");
        if (PreBakal >= limit)
            throw new InvalidDataException("Pre-Bakal weekly quota exhausted");
        return this with { PreBakal = checked((ushort)(PreBakal + 1)), PreBakalAttempts = PreBakalAttempts.Add(attempt, roster) };
    }
}

public interface IClient110LegionEntryStore
{
    Task<Client110LegionEntries> ReadLegionEntriesAsync(string account, ushort characterId, long weekKey, CancellationToken token);
    Task<ImmutableDictionary<ushort, Client110LegionEntries>> EnterPreBakalAsync(
        ImmutableArray<LocalAccountSnapshot> members, Guid attempt, long weekKey, int limit,
        Func<DateTimeOffset> clock, CancellationToken token);
}

public sealed partial class InMemoryClient110AdvancedDungeonStore : IClient110LegionEntryStore
{
    private readonly Dictionary<(string Account, ushort CharacterId), Client110LegionEntries> _legion = new();

    public Task<Client110LegionEntries> ReadLegionEntriesAsync(string account, ushort characterId, long weekKey, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(Client110LegionEntries.ForWeek(_legion.GetValueOrDefault((account, characterId)), weekKey));
    }

    public Task<ImmutableDictionary<ushort, Client110LegionEntries>> EnterPreBakalAsync(
        ImmutableArray<LocalAccountSnapshot> members, Guid attempt, long weekKey, int limit,
        Func<DateTimeOffset> clock, CancellationToken token)
    {
        var roster = Client110LegionEntries.PreBakalRoster(members, attempt, limit);
        lock (_gate)
        {
            var next = members.ToImmutableDictionary(m => m.Selected!.Id, m =>
                Client110LegionEntries.ForWeek(_legion.GetValueOrDefault((m.Account, m.Selected!.Id)), weekKey)
                    .EnterPreBakal(attempt, roster, limit));
            token.ThrowIfCancellationRequested();
            if (Client110LegionEntries.CurrentWeek(clock()) != weekKey)
                throw new InvalidDataException("Pre-Bakal admission crossed a weekly reset");
            foreach (var m in members)
                _legion[(m.Account, m.Selected!.Id)] = next[m.Selected.Id];
            return Task.FromResult(next);
        }
    }
}
