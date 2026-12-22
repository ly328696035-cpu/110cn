using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Serve100.Game;

// A display index only identifies a character for the lifetime of that roster.
// The account keeps permanent character IDs and preserves holes in the three slots.
public sealed record LocalEliteMember(ushort Character, ImmutableArray<int> Skills);

public sealed record LocalEliteGroup(int Group, ImmutableArray<LocalEliteMember?> Members)
{
    public static bool Same(LocalEliteGroup? left, LocalEliteGroup? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Group != right.Group || left.Members.Length != right.Members.Length)
            return false;
        for (int i = 0; i < left.Members.Length; i++)
        {
            var a = left.Members[i];
            var b = right.Members[i];
            if (a is null ? b is not null : b is null || a.Character != b.Character || !a.Skills.SequenceEqual(b.Skills))
                return false;
        }
        return true;
    }
}

public sealed partial record LocalAdventureState
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableDictionary<int, LocalEliteGroup>? EliteSquads { get; init; }

    public LocalEliteGroup? EliteGroup(int group) => EliteSquads?.GetValueOrDefault(group);

    private bool SameEliteSquads(LocalAdventureState other) =>
        (EliteSquads?.Count ?? 0) == (other.EliteSquads?.Count ?? 0)
        && (EliteSquads is null || EliteSquads.All(pair => LocalEliteGroup.Same(pair.Value, other.EliteGroup(pair.Key))));

    public LocalAdventureState WithoutEliteCharacter(ushort character)
    {
        if (EliteSquads is null) return this;
        var updated = EliteSquads;
        foreach (var (id, group) in EliteSquads)
        {
            for (int i = 0; i < group.Members.Length; i++)
            {
                if (group.Members[i]?.Character != character) continue;
                updated = updated.SetItem(id, group with { Members = group.Members.SetItem(i, null) });
                break; // Character IDs are unique within a group.
            }
        }
        return ReferenceEquals(updated, EliteSquads) ? this : this with { EliteSquads = updated };
    }
}

public sealed record LocalEliteSquadEntry(int Slot, ushort Character, ImmutableArray<int> Skills);
public sealed record LocalEliteSquadCommand(int Group, ImmutableArray<LocalEliteSquadEntry> Entries) : SessionCommand;

public sealed record LocalEliteSquadOutcome(ushort Error, LocalAccountSnapshot Account, bool PublishAccount = false,
    string? Reason = null) : IModuleOutcome
{
    public string Status => Error == 0 ? "Accepted" : "Rejected";
    public ImmutableArray<IModuleState> StateChanges => PublishAccount ? [Account] : [];
}

public static class LocalEliteSquadRules
{
    public const int MinGroup = 1;
    public const int MaxGroup = 3;
    public const int Slots = 3;
    public const int MaxSkillsPerSlot = 30;
    public const int MaxSkillId = 512;

    public static void Validate(ImmutableDictionary<int, LocalEliteGroup>? squads)
    {
        if (squads is null) return;
        if (squads.Count > MaxGroup) throw new InvalidDataException("Too many elite groups");
        foreach (var (id, group) in squads)
        {
            if (id is < MinGroup or > MaxGroup || group is null || group.Group != id
                || group.Members.IsDefault || group.Members.Length != Slots)
                throw new InvalidDataException("Invalid elite group or slot count");
            var seen = new HashSet<ushort>();
            foreach (var member in group.Members)
            {
                if (member is null) continue;
                if (member.Character == 0 || !seen.Add(member.Character)
                    || member.Skills.IsDefault || member.Skills.Length > MaxSkillsPerSlot
                    || member.Skills.Any(s => s is <= 0 or >= MaxSkillId)
                    || member.Skills.Distinct().Count() != member.Skills.Length)
                    throw new InvalidDataException("Invalid elite character or skills");
            }
        }
    }

    public static bool CanSave(LocalAccountSnapshot account) =>
        account.Phase is LocalEntryPhase.Selected or LocalEntryPhase.TownLoading or LocalEntryPhase.TownReady
        && account.Selected is { Id: > 0 } actor && !account.Characters.IsDefaultOrEmpty
        && account.Characters.Any(c => c.Id == actor.Id);

    public static LocalEliteGroup? Plan(LocalAccountSnapshot account, LocalEliteSquadCommand request)
    {
        if (!CanSave(account) || request.Group is < MinGroup or > MaxGroup
            || request.Entries.IsDefault || request.Entries.Length > Slots) return null;
        var members = new LocalEliteMember?[Slots];
        var seen = new HashSet<ushort>();
        foreach (var entry in request.Entries)
        {
            if (entry is null || entry.Slot is < 1 or > Slots || members[entry.Slot - 1] is not null
                || entry.Character == 0 || !seen.Add(entry.Character) || !account.Characters.Any(c => c.Id == entry.Character)
                || entry.Skills.IsDefault || entry.Skills.Length > MaxSkillsPerSlot
                || entry.Skills.Any(s => s is < 0 or >= MaxSkillId)) return null;
            members[entry.Slot - 1] = new(entry.Character, entry.Skills.Where(s => s != 0).Distinct().ToImmutableArray());
        }
        return new(request.Group, [..members]);
    }
}

public interface ILocalEliteSquadStore
{
    ValueTask<IPreparedLocalEntryWrite> PrepareEliteSquadAsync(LocalAccountSnapshot account, LocalEliteGroup group,
        CancellationToken token);
}

public static class LocalEliteSquadExecutor
{
    public static async ValueTask<CommandEffect> ExecuteAsync(ILocalEntryStore store, LocalEliteSquadCommand request,
        CommandContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!context.Snapshot.Active || context.Snapshot.Get<LocalAccountSnapshot>() is not { } account
            || !LocalEntryRules.Owns(account, context.SessionId)) throw new LocalEntryLeaseException();
        CommandEffect Reply(ushort error, string? reason = null) =>
            new("LocalEliteSquad", new LocalEliteSquadOutcome(error, account, Reason: reason));
        if (!LocalEliteSquadRules.CanSave(account)) return Reply(2, "selection");
        if (LocalEliteSquadRules.Plan(account, request) is not { } group) return Reply(1, "invalid-roster");
        if (store is not ILocalEliteSquadStore elite) return Reply(3, "store-unavailable");
        try
        {
            var saved = account.Adventure.EliteGroup(group.Group);
            if (LocalEliteGroup.Same(saved, group) || saved is null && request.Entries.IsEmpty)
            {
                // A duplicate must never acknowledge an old connection after another owner takes over.
                var live = await store.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, token);
                if (live.Account != account.Account || live.OwnerGuid != account.OwnerGuid || live.Epoch != account.Epoch
                    || live.Phase != account.Phase || live.Selected?.Id != account.Selected?.Id
                    || live.Selected?.Revision != account.Selected?.Revision || !live.Adventure.Same(account.Adventure))
                    throw new LocalEntryLeaseException();
                return Reply(0);
            }
            var write = await elite.PrepareEliteSquadAsync(account, group, token);
            var success = new CommandEffect("LocalEliteSquad", new LocalEliteSquadOutcome(0, write.Proposed, PublishAccount: true));
            return new("LocalEliteSquad", Prepared: new Prepared(write, success));
        }
        catch (LocalEntryPersistenceException) { return Reply(3, "persistence-failure"); }
    }

    private sealed class Prepared(IPreparedLocalEntryWrite write, CommandEffect success) : IPreparedCommandEffect
    {
        public CommandEffect Success => success;
        public CommandEffect? Commit() { write.Commit(); return null; }
        public void Dispose() => write.Dispose();
    }
}
