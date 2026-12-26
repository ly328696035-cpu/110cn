using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Serve100.Game;

public sealed partial record LocalGameplayProfile
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<Client110RecentPartner>? Client110RecentPartners { get; init; }
}

public sealed record Client110RecentPartner(LocalClient110FriendIdentity Identity, uint Dungeon, uint ClearedAt);

public sealed record Client110PartnerProfile(LocalClient110FriendIdentity Identity, string Name, byte Level, byte Job, byte GrowType);

public interface IClient110RecentPartners
{
    Task<IReadOnlyList<Client110PartnerProfile>> ReadRecentPartnersAsync(LocalAccountSnapshot owner, CancellationToken token);
}

public static class Client110RecentPartnerRules
{
    // Local retention policy, shared with the 110CN character friend directory.
    public const int Capacity = LocalClient110FriendExecutor.Capacity;
    public const byte Server = 1;

    // Freeze the full group once, after the coordinator has bound shared combat progress.
    public static ImmutableArray<LocalGuildPartyDungeonMemberCommit> RecordClear(
        ImmutableArray<LocalGuildPartyDungeonMemberCommit> members, DateTimeOffset now)
    {
        if (members.Length < 2 || members[0].NextRun.Definition is not { Id: > 0 } dungeon
            || members.Any(m => m.BeforeRun.DungeonCleared || !m.NextRun.DungeonCleared))
            return members;

        var run = members[0].NextRun.RunId;
        if (run == Guid.Empty || members.Any(m => m.BeforeRun.RunId != run || m.NextRun.RunId != run
            || m.NextRun.Definition?.Id != dungeon.Id || m.NextRun.CharacterId != m.Character.Id))
            throw new InvalidDataException("Recent party clear lost its shared run");

        var roster = members.Select(m => LocalClient110FriendIdentity.From(Server, m.Expected, m.Character)).ToArray();
        var clearedAt = checked((uint)now.ToUnixTimeSeconds());
        return members.Select(m => m with
        {
            Character = Remember(m.Character, m.Expected.Account, roster, dungeon.Id, clearedAt)
        }).ToImmutableArray();
    }

    internal static LocalCharacter Remember(LocalCharacter actor, string owner, IEnumerable<LocalClient110FriendIdentity> others,
        uint dungeon, uint clearedAt)
    {
        var history = others.Select(identity => new Client110RecentPartner(identity, dungeon, clearedAt))
            .Concat(actor.Gameplay.Client110RecentPartners ?? [])
            .Where(row => row.Identity.Account != owner && row.Identity.Character != actor.Id && row.Identity.Server == Server)
            .DistinctBy(row => row.Identity.Character)
            .Take(Capacity).ToImmutableArray();
        return actor with { Gameplay = actor.Gameplay with { Client110RecentPartners = history } };
    }
}
