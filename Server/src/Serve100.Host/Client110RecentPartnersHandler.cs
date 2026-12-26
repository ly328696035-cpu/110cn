using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

internal sealed class Client110RecentPartnersHandler(IClient110RecentPartners? directory) : IFrameHandler
{
    public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
    {
        Client110FriendPackets.ReadRecentPartners(packet.Body);
        var snapshot = context.Session.Snapshot;
        var recipient = LocalClient110FriendRecipient.Capture(snapshot);
        var rows = new List<Client110RecentPartnerRow>();
        if (snapshot.Get<LocalAccountSnapshot>() is { Selected: { } selected } owner
            && recipient.Current(context.Session) && selected.Gameplay.Client110RecentPartners is { Length: > 0 } history)
        {
            if (directory is null)
                throw new InvalidOperationException("110CN recent partner directory is unavailable");
            var profiles = (await directory.ReadRecentPartnersAsync(owner, token)).ToDictionary(p => p.Identity);
            var online = context.Players?.CurrentPlayers() ?? [];
            foreach (var entry in history)
            {
                var identity = entry.Identity;
                if (identity.Account == owner.Account || identity.Character == selected.Id
                    || identity.Server != Client110RecentPartnerRules.Server || !profiles.Remove(identity, out var profile))
                    continue;
                var peer = online.FirstOrDefault(player => player.Account.Selected is { } character
                    && identity.Matches(player.Account, character, Client110RecentPartnerRules.Server));
                ushort channel = peer is null || LocalCommunityStatus.Current(peer.Snapshot)?.Value == 0
                    ? (ushort)0 : Client110FriendModule.OnlineChannelNo(peer.Identity.ChannelId);
                rows.Add(new(identity.Server, channel, profile.Name, profile.Level, profile.Job, profile.GrowType,
                    entry.Dungeon, entry.ClearedAt));
            }
        }

        bool Current() => recipient.Character is null
            ? context.Session.Snapshot is { Active: true } live && recipient == LocalClient110FriendRecipient.Capture(live)
            : recipient.Current(context.Session);
        if (!Current()) return new("Client110RecentPartnersStale");
        var frame = PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1, packet.Opcode, packet.Sequence,
            Client110FriendPackets.RecentPartners(rows));
        if (context.SendCompletedAsync is { } send)
        {
            try { await send(frame, Current, token); }
            catch (LocalPlayerProjectionStaleException) { return new("Client110RecentPartnersStale"); }
        }
        else
            await context.SendAsync(frame, token);
        string detail = $"count={rows.Count}";
        await context.RecordResultAsync("Client110RecentPartners", detail);
        return new("Client110RecentPartners", detail);
    }
}
