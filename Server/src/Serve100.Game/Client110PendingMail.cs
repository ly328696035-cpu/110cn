using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Serve100.Game;

// A queued grant has no item UIDs yet. The existing system-mail or direct inventory
// transaction allocates them once, when the original character can accept delivery.
public sealed record Client110PendingMail(string Account, ushort CharacterId, string DeliveryKey,
    LocalSystemMailDraft Draft, bool PreferDirectBag = false)
{
    // Null must serialize exactly like a v1 row: its original bytes are still
    // compared against the permanent issue fingerprint after an uncertain commit.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalBakalQuestClear? BakalClear { get; init; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Account) || CharacterId == 0 || string.IsNullOrWhiteSpace(DeliveryKey)
            || DeliveryKey.Length > 200 || DeliveryKey.Trim() != DeliveryKey || DeliveryKey.Any(char.IsControl)
            || Draft.Attachments.IsDefault || Draft.Attachments.Length > 100
            || (Draft.Attachments.IsEmpty && Draft.Gold == 0 && BakalClear is null))
            throw new InvalidDataException("Invalid pending reward identity or payload");
        if (BakalClear is { } clear)
        {
            if (!PreferDirectBag || Draft.Gold != 0)
                throw new InvalidDataException("Bakal raid flips require direct delivery without gold");
            clear.Validate(CharacterId, DeliveryKey);
        }
        else if (DeliveryKey.StartsWith("bakal-raid:", StringComparison.Ordinal)
            && (PreferDirectBag || DeliveryKey.Contains(":flip:", StringComparison.Ordinal)))
            throw new InvalidDataException("Bakal raid flip lacks its settlement evidence");
    }

    public Client110PendingMail Freeze()
    {
        Validate();
        return this with { Draft = Draft with { Attachments = Draft.Attachments.Select(a => a with
        {
            Raw119 = a.Raw119.IsDefault ? ImmutableArray.CreateRange(new byte[119]) : a.Raw119,
            Detail = a.Detail.IsDefault ? [] : a.Detail
        }).ToImmutableArray() } };
    }

    public string Fingerprint() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Freeze())));

    public static bool Ready(SessionSnapshot snapshot, Guid sessionId)
    {
        if (!snapshot.Active || snapshot.Get<LocalAccountSnapshot>() is not { Selected.Gameplay.Initialized: true } account
            || !LocalEntryRules.Owns(account, sessionId) || snapshot.Get<LocalTownRecovery>()?.Current(account) == true
            || snapshot.Get<LocalDungeonState>() is { Phase: not LocalDungeonPhase.Idle })
            return false;
        var channel = snapshot.Get<LocalChannelState>();
        return account.Phase == LocalEntryPhase.TownReady ||
            (LocalSpecialChannelRules.CanProjectAssets(account, channel) && channel is { PendingPlacement: false });
    }
}

public interface IClient110PendingMailStore
{
    Task AppendPendingMailAsync(IEnumerable<Client110PendingMail> rows, CancellationToken token);
    Task<ImmutableArray<Client110PendingMail>> ReadPendingMailAsync(string account, ushort characterId, CancellationToken token);
    ValueTask<IPreparedLocalAssetsWrite> PreparePendingMailAsync(LocalAccountSnapshot account, LocalAssetsSnapshot before,
        LocalCharacter character, LocalAssetsSnapshot next, LocalCommerceCommand command, LocalChannelTownScene? townScene, CancellationToken token);
}

public static class Client110AuctionMail
{
    public static string Manifest(LocalGoldDebitCommand command, LocalAccountSnapshot account)
    {
        var rows = command.AuctionMail;
        if (rows.IsDefaultOrEmpty || command.Amount == 0 || command.Reason != "BakalRaidAuction"
            || rows[0].Account != account.Account || rows[0].CharacterId != account.Selected?.Id
            || rows[0].DeliveryKey != command.DeliveryKey || rows[0].Draft.Attachments.Length != 1 || rows[0].Draft.Gold != 0
            || rows.Any(row => row.PreferDirectBag || row.BakalClear is not null)
            || rows.DistinctBy(row => row.CharacterId).Count() != rows.Length)
            throw new InvalidDataException("Invalid Bakal auction prize or buyer");
        uint share = rows.Length > 1 ? command.Amount / (uint)(rows.Length - 1) : 0;
        string suffix = $":{rows[0].CharacterId}";
        if (!command.DeliveryKey.StartsWith("bakal-raid:", StringComparison.Ordinal) ||
            !command.DeliveryKey.Contains(":auction:", StringComparison.Ordinal) ||
            !command.DeliveryKey.EndsWith(suffix, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid Bakal auction delivery key");
        string dividendPrefix = command.DeliveryKey[..^suffix.Length].Replace(":auction:", ":auction-div:", StringComparison.Ordinal);
        foreach (var row in rows.Skip(1))
            if (share == 0 || row.Draft.Gold != share || !row.Draft.Attachments.IsEmpty ||
                row.DeliveryKey != $"{dividendPrefix}:{row.CharacterId}")
                throw new InvalidDataException("Invalid Bakal auction dividend");
        return JsonSerializer.Serialize(rows.Select(row => new
        {
            row.Account, row.CharacterId, row.DeliveryKey, row.Draft.Gold,
            Items = row.Draft.Attachments.Select(item => new { item.Template.TemplateId, item.Count })
        }));
    }
}
