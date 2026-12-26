using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Serve100.Game;

// Captured once under the coordinator's raid lock, before the ending movie.
// Delivery may run much later on another session of the same character.
public sealed record LocalBakalQuestClear(uint RaidId, long StartedAtUnixSec, DateTimeOffset CompletedAt,
    ushort CharacterId, LocalRaidMode Mode, uint Anger, bool RaidLeader, bool UsedReviveCoin,
    bool UsedCommanderBuff, bool FirstEncounter)
{
    [JsonIgnore]
    public string DeliveryKey => $"bakal-raid:{RaidId}:{StartedAtUnixSec}:flip:{CharacterId}";

    internal void Validate(ushort characterId, string deliveryKey)
    {
        if (RaidId == 0 || CharacterId == 0 || CharacterId != characterId || DeliveryKey != deliveryKey
            || StartedAtUnixSec <= 0 || CompletedAt.ToUnixTimeSeconds() < StartedAtUnixSec
            || Mode is not (LocalRaidMode.Normal or LocalRaidMode.Hard) || Anger > 10000)
            throw new InvalidDataException("Bakal settlement does not match the recipient, mode or ending");
    }
}

internal static class LocalBakalQuestRules
{
    private const string Prefix = "direct-reward:";
    private static readonly (ushort Id, int Count, int Condition)[] Objectives =
    [
        (21064, 30, 2), (21065, 5, 21), (21066, 30, 0), (21067, 1, 20),
        (21068, 5, 22), (21069, 10, 23), (21390, 1, 1)
    ];

    internal static bool Tracks(LocalQuestDefinition q)
        => q is { Client110Verified: true, Kind: LocalQuestKind.RaidPhaseClear, Id: >= 21064 and <= 21069 or 21390 };

    internal static bool Legacy(LocalQuestDefinition q, LocalActiveQuest active)
        => Tracks(q) && active is { RaidAcceptedAt: null, Remaining: [0 or 1] };

    internal static ImmutableArray<uint> Initial(LocalQuestDefinition q)
    {
        if (Tracks(q) && q.Subtype == 0 && q.Grade == (q.Id == 21390 ? "110lv growth guide" : "title")
            && q.Data is [0, 8, int count, int condition] && Objectives.Contains((q.Id, count, condition)))
            return [(uint)count];
        throw new InvalidDataException("Unsupported Bakal quest objective");
    }

    internal static void ValidateActive(LocalQuestDefinition q, LocalActiveQuest active)
    {
        if (active.RaidAcceptedAt is null || active.Remaining is not [uint remaining]
            || remaining + (long)active.Receipts.Count != Initial(q)[0]
            || active.Receipts.Any(key => !key.StartsWith(Prefix + "bakal-raid:", StringComparison.Ordinal)))
            throw new InvalidDataException("Bakal objective lacks the accepted time or settlement keys");
    }

    private static bool Qualifies(ushort id, LocalBakalQuestClear clear) => id switch
    {
        21390 or 21064 => true,
        21065 => clear.Anger <= 5000,
        21066 => clear.RaidLeader,
        21067 => !clear.UsedReviveCoin,
        21068 => !clear.UsedCommanderBuff,
        21069 => clear.FirstEncounter,
        _ => false
    };

    // Store only keys in the quest. Full evidence lives in the immutable reward
    // receipt and commits together with inventory, any overflow mail and progress.
    internal static LocalCharacter Apply(LocalCharacter character, LocalBakalQuestClear clear)
    {
        var quests = character.Gameplay.Quests;
        var active = quests.Active;
        string key = Prefix + clear.DeliveryKey;
        foreach (var (id, count, _) in Objectives)
        {
            if (!active.TryGetValue(id, out var row) || row.RaidAcceptedAt is not { } since
                || clear.CompletedAt <= since || row.Remaining is not [> 0] || row.Receipts.Contains(key)
                || !Qualifies(id, clear) || row.Remaining[0] + row.Receipts.Count != count)
                continue;
            active = active.SetItem(id, row with { Remaining = [row.Remaining[0] - 1], Receipts = row.Receipts.Add(key) });
        }
        return ReferenceEquals(active, quests.Active) ? character
            : character with { Gameplay = character.Gameplay with { Quests = quests with { Active = active } } };
    }

    internal static void RequireCompleted(LocalCharacter character, LocalAssetsSnapshot assets, LocalQuestDefinition q)
    {
        if (!character.Gameplay.Quests.Active.TryGetValue(q.Id, out var active) || active.Remaining is not [0])
            throw new InvalidDataException("Bakal objective is not complete");
        LocalQuestsRules.ValidateActive(q, active);
        foreach (var key in active.Receipts)
        {
            if (!assets.Receipts.TryGetValue(key, out var receipt) || receipt.Key != key
                || receipt.Revision <= 0 || receipt.Revision > assets.Revision)
                throw new InvalidDataException("Missing committed Bakal reward");
            LocalBakalQuestClear? clear;
            try { clear = JsonSerializer.Deserialize<LocalBakalQuestClear>(receipt.Result); }
            catch (JsonException error) { throw new InvalidDataException("Malformed Bakal receipt", error); }
            if (clear is null || clear.CompletedAt <= active.RaidAcceptedAt || !Qualifies(q.Id, clear))
                throw new InvalidDataException("Bakal receipt does not meet the quest condition");
            clear.Validate(character.Id, key[Prefix.Length..]);
        }
    }
}
