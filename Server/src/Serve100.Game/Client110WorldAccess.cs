using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Serve100.Game;

// Selected designation evidence shared by world-map projection and scoped admission. Never modifies quests.
public static class Client110WorldAccess
{
    private const string CapsulePrefix = "level100-capsule:";
    private sealed record CapsuleInput(LocalLevel100CapsuleCommand Request, Guid Source, uint Template, string Hash, byte Target);
    private sealed record CapsuleResult(int Version, byte Level, ulong Experience, ushort Sp, ushort Tp, byte Grow);
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        MaxDepth = 8,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    // Cache only the earliest proven revision for this immutable receipt root.
    // Ownership and revision are checked anew for every projection.
    private sealed record CapsuleHistory(long FirstRevision);
    private static readonly ConditionalWeakTable<ImmutableDictionary<string, LocalRewardReceipt>, CapsuleHistory> History = new();

    public static bool Eligible(SessionSnapshot snapshot, LocalCharacter character)
    {
        if (!snapshot.Active || snapshot.Get<LocalAccountSnapshot>() is not
            { Phase: LocalEntryPhase.Selected or LocalEntryPhase.TownLoading or LocalEntryPhase.TownReady,
              Selected: { Id: > 0, Level: > 0 and <= 110, Gameplay.Initialized: true } selected } account
            || !LocalEntryRules.Owns(account, account.OwnerGuid)
            || character.Id != selected.Id || character.Revision != selected.Revision || character.Level != selected.Level)
            return false;

        // The designation survives reaching 110 even though accelerated dungeons do not.
        if (snapshot.Get<Client110AccelerationRoster>() is { } roster
            && roster.Account == account.Account && roster.Owner == account.OwnerGuid && roster.Epoch == account.Epoch
            && !roster.CharacterIds.IsDefaultOrEmpty && roster.CharacterIds.Contains(selected.Id))
            return true;

        // Town position saves can advance the character revision independently.
        // A committed capsule receipt is permanent, but never crosses a lease or character.
        if (snapshot.Get<LocalAssetsSnapshot>() is not { Revision: > 0, Receipts.IsEmpty: false } assets
            || !assets.BelongsTo(account) || assets.Revision > selected.Revision)
            return false;
        long first = History.GetValue(assets.Receipts, ReadHistory).FirstRevision;
        return first > 0 && first <= assets.Revision;
    }

    private static CapsuleHistory ReadHistory(ImmutableDictionary<string, LocalRewardReceipt> receipts)
    {
        long first = 0;
        foreach (var (key, receipt) in receipts)
        {
            if (!key.StartsWith(CapsulePrefix, StringComparison.Ordinal)
                || receipt is not { Revision: > 0, Input.Length: > 0 and <= 65536, Result.Length: > 0 and <= 65536 }
                || key != receipt.Key || !receipt.Grants.IsDefaultOrEmpty || first != 0 && first <= receipt.Revision)
                continue;
            try
            {
                var input = JsonSerializer.Deserialize<CapsuleInput>(receipt.Input, ReceiptJson);
                if (input is not { Request: { Action: LocalLevel100CapsuleRules.NativeAction, List: 0, Reserved: 0,
                        Argument0: <= 5, Argument1: 0 } request, Target: >= 2 and <= 110,
                        Template: > 0 and < uint.MaxValue, Hash.Length: 64 }
                    || input.Source == Guid.Empty || !input.Hash.All(Uri.IsHexDigit)
                    || !LocalItemQuickSlots.Slot(request.Slot) && (request.Slot is < 65 or > 120)
                    || key != $"{CapsulePrefix}{input.Source:N}:{receipt.Revision}")
                    continue;
                var result = JsonSerializer.Deserialize<CapsuleResult>(receipt.Result, ReceiptJson);
                if (result is { Version: 1, Experience: > 0 } && result.Level == input.Target
                    && (result.Grow >> 4) <= 3 && (result.Grow & 15) <= 5
                    && (request.Argument0 == 0 || request.Argument0 == (result.Grow & 15)))
                    first = receipt.Revision;
            }
            catch (JsonException)
            {
                // An unrecognized historical payload grants nothing. Other receipts are independent.
            }
        }
        return new(first);
    }
}
