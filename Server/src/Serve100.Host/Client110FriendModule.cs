using System.Runtime.CompilerServices;
using Serve100.Game;
using Serve100.Protocol;
using Recipient = Serve100.Game.LocalClient110FriendRecipient;

namespace Serve100.Host;

public sealed class Client110FriendModule(Client110AccountFriendModule? accountFriends = null) : IFrameHandler
{
    private const byte ServerGroup = (byte)Client110ChannelDirectoryPackets.DefaultServerGroup;
    private readonly ConditionalWeakTable<GameSession, EntryProjection> _entries = new();

    public IEnumerable<KeyValuePair<RouteKey, IFrameHandler>> Routes()
    {
        var serialized = LocalSessionProjectionGate.Serialize(this);
        yield return new(RouteTableBuilder.GameKey(Client110FriendPackets.AddOpcode), serialized);
        yield return new(RouteTableBuilder.GameKey(Client110FriendPackets.RemoveOpcode), serialized);
        yield return new(RouteTableBuilder.GameKey(Client110PreferencePackets.AccountFriendRefreshOpcode), serialized);
    }

    public IFrameHandler WrapEntry(IFrameHandler inner) => new EntryHandler(this, inner);

    public IFrameHandler WrapDeparture(IFrameHandler inner) => new DepartureHandler(inner);

    public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
    {
        var recipient = Recipient.Capture(context.Session.Snapshot);
        if (packet.Opcode == Client110PreferencePackets.AccountFriendRefreshOpcode)
        {
            var refresh = await SubmitAsync(context, recipient, new(LocalClient110FriendAction.List, ServerGroup), token);
            if (refresh.Status == LocalClient110FriendStatus.LeaseLost)
                return new("Client110FriendLeaseLost", refresh.Reason);
            if (refresh.Status == LocalClient110FriendStatus.Listed)
                await SendListAsync(context, recipient, refresh.Friends, full: true, token);
            if (accountFriends is not null && recipient.Current(context.Session))
                await accountFriends.ProjectAllAsync(context, packet.Sequence, token);
            await context.RecordResultAsync("Client110AccountFriendRefreshed", $"count={refresh.Friends.Count}");
            return new("Client110AccountFriendRefreshed", $"count={refresh.Friends.Count}");
        }
        bool add = packet.Opcode == Client110FriendPackets.AddOpcode;
        var request = add ? Client110FriendPackets.ReadAdd(packet.Body) : Client110FriendPackets.ReadRemove(packet.Body);
        var action = add ? LocalClient110FriendAction.Add : LocalClient110FriendAction.Remove;
        var outcome = await SubmitAsync(context, recipient, new(action, request.Server == 0 ? ServerGroup : request.Server, request.Name), token);
        if (outcome.Status == LocalClient110FriendStatus.LeaseLost)
            return new("Client110FriendLeaseLost", outcome.Reason);

        bool accepted = outcome.Status is LocalClient110FriendStatus.Added or LocalClient110FriendStatus.AlreadyAdded
            or LocalClient110FriendStatus.Removed;
        string? removed = outcome.Status == LocalClient110FriendStatus.Removed ? outcome.Target!.Character.Name : null;
        await SendAsync(context, recipient, 1, packet.Opcode, packet.Sequence,
            add ? Client110FriendPackets.AddReply(accepted) : Client110FriendPackets.RemoveReply(removed), token);

        switch (outcome.Status)
        {
            case LocalClient110FriendStatus.Added:
                await SendListAsync(context, recipient, [outcome.Target!], full: false, token);
                break;
            case LocalClient110FriendStatus.AlreadyAdded:
            case LocalClient110FriendStatus.RemovalMissing:
                await SendListAsync(context, recipient, outcome.Friends, full: true, token);
                break;
            case LocalClient110FriendStatus.Removed:
                await SendAsync(context, recipient, 0, Client110FriendPackets.ListNoticeOpcode, 0,
                    Client110FriendPackets.FriendRemoved(ServerGroup, removed!), token);
                break;
        }
        return new("Client110Friend" + outcome.Status, outcome.Reason);
    }

    public static bool Follows(LocalAccountSnapshot viewer, LocalAccountSnapshot subject)
        => subject.Selected is { } target && viewer.Selected?.Gameplay.Client110Friends is { IsDefault: false } identities
            && identities.Any(friend => friend?.Matches(subject, target, ServerGroup) == true);

    public static async ValueTask PublishDepartureAsync(LocalAccountSnapshot prior, Guid previousSession,
        Func<IReadOnlyList<RouteContext>> peers, CancellationToken token)
    {
        if (prior is not { Phase: not LocalEntryPhase.Exited, Selected: { } subject })
            return;

        var identity = LocalClient110FriendIdentity.From(ServerGroup, prior, subject);
        // Returning to the roster does not close the TCP connection. A fresh selection
        // on that same session supersedes its queued offline notice, too.
        bool Reconnected() => peers().Any(peer => peer.Session.Snapshot is { Active: true } snapshot
            && snapshot.Get<LocalAccountSnapshot>() is { Phase: not LocalEntryPhase.Exited, Selected: { } actor } account
            && snapshot.Get<LocalChannelState>() is { SelectionGeneration: > 0 }
            && LocalEntryRules.Owns(account, peer.Session.Id) && identity.Matches(account, actor, ServerGroup));
        if (Reconnected())
            return;

        var offline = new Client110FriendRow(ServerGroup, 0, subject.Name, subject.Level,
            subject.Job, subject.Gameplay.Progression.GrowType, 0);
        var status = PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0,
            Client110SocialPackets.CommunityStatusNoticeOpcode, 0,
            Client110SocialPackets.CommunityStatusNotice(ServerGroup, subject.Name, 0));
        await PublishToFollowersAsync(prior, previousSession, peers, [UpdateFrame(offline), status], () => !Reconnected(), token);
    }

    internal static ushort OnlineChannelNo(int channelId)
        => channelId is >= 1 and <= ushort.MaxValue ? (ushort)channelId : (ushort)1;

    private static byte[] UpdateFrame(Client110FriendRow row)
        => PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0, Client110FriendPackets.ListNoticeOpcode, 0,
            Client110FriendPackets.FriendUpdated([row]));

    private static Client110FriendRow OnlineRow(LocalCharacter subject, int channelId, SessionSnapshot snapshot)
    {
        byte status = LocalCommunityStatus.Current(snapshot)?.Value ?? LocalCommunityStatus.Online;
        return new(ServerGroup, OnlineChannelNo(channelId), subject.Name, subject.Level,
            subject.Job, subject.Gameplay.Progression.GrowType, status, IsOfflineMode: status == 0);
    }

    private static async ValueTask PublishToFollowersAsync(LocalAccountSnapshot subject, Guid sourceSession,
        Func<IReadOnlyList<RouteContext>> peers, byte[][] frames, Func<bool> sourceCurrent, CancellationToken token)
    {
        foreach (var peer in peers())
        {
            if (peer.Session.Id == sourceSession || !peer.Client110Bridge)
                continue;
            var initial = peer.Session.Snapshot;
            if (initial.Get<LocalAccountSnapshot>() is not { } owner || !Follows(owner, subject))
                continue;
            var recipient = Recipient.Capture(initial);
            bool Current() => peer.Session.Snapshot is { Active: true } snapshot
                && snapshot.Get<LocalAccountSnapshot>() is { Phase: not LocalEntryPhase.Exited, Selected: not null } viewer
                && LocalEntryRules.Owns(viewer, peer.Session.Id) && recipient == Recipient.Capture(snapshot)
                && Follows(viewer, subject) && sourceCurrent();
            if (!Current()) continue;
            try
            {
                if (peer.TrySendProjection is { } enqueue)
                    enqueue(frames, Current, static () => {});
                else if (peer.TrySendBatch is { } batch)
                    batch(frames, Current);
                else
                    foreach (var frame in frames)
                    {
                        if (!Current()) break;
                        await peer.SendAsync(frame, token);
                    }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or OperationCanceledException or ObjectDisposedException
                    or System.Net.Sockets.SocketException or System.Threading.Channels.ChannelClosedException)
            {
                // A retiring viewer must not suppress notifications to the remaining followers.
            }
        }
    }

    private async ValueTask<RouteResult> ProjectEntryAsync(RouteContext context, RouteResult result, CancellationToken token)
    {
        var snapshot = context.Session.Snapshot;
        if (snapshot.Get<LocalAccountSnapshot>()?.Selected is null)
            return result;
        var entry = _entries.GetValue(context.Session, static _ => new());
        var recipient = Recipient.Capture(snapshot);
        if (entry.Identity == recipient)
            return result;
        var outcome = await SubmitAsync(context, recipient, new(LocalClient110FriendAction.List, ServerGroup), token);
        if (outcome.Status == LocalClient110FriendStatus.Listed)
        {
            await SendListAsync(context, recipient, outcome.Friends, full: true, token);
            if (accountFriends is not null && recipient.Current(context.Session))
                await accountFriends.ProjectAllAsync(context, 0, token);
            if (!recipient.Current(context.Session)) return result;
            entry.Identity = recipient;
            var live = context.Session.Snapshot;
            if (context.OnlinePeers is { } peers && recipient == Recipient.Capture(live)
                && live.Get<LocalAccountSnapshot>() is { Phase: not LocalEntryPhase.Exited, Selected: { } subject } self)
            {
                var row = OnlineRow(subject, context.ChannelId, live);
                bool Current() => context.Session.Snapshot is { Active: true } latest
                    && latest.Get<LocalAccountSnapshot>() is { Phase: not LocalEntryPhase.Exited, Selected: { } actor } owner
                    && LocalEntryRules.Owns(owner, context.Session.Id) && recipient == Recipient.Capture(latest)
                    && actor.Name == row.Name && (LocalCommunityStatus.Current(latest)?.Value ?? LocalCommunityStatus.Online) == row.Status;
                await PublishToFollowersAsync(self, context.Session.Id, peers, [UpdateFrame(row)], Current, token);
            }
        }
        else
            await context.RecordResultAsync("Client110FriendEntry" + outcome.Status, outcome.Reason);
        return result;
    }

    private static async ValueTask<LocalClient110FriendOutcome> SubmitAsync(
        RouteContext context, Recipient recipient, LocalClient110FriendCommand command, CancellationToken token)
    {
        var result = await context.Session.SubmitAsync(command with { Requester = recipient }, token);
        return result.Outcome as LocalClient110FriendOutcome
            ?? throw new ProtocolException("Friend list owner omitted its result");
    }

    private static ValueTask SendListAsync(RouteContext context, Recipient recipient, IReadOnlyList<LocalSocialCharacter> friends,
        bool full, CancellationToken token)
    {
        var online = context.Players?.CurrentPlayers() ?? [];
        var rows = friends.OrderBy(friend => friend.Character.Id).Select(friend =>
        {
            var identity = LocalClient110FriendIdentity.From(ServerGroup, friend.Account, friend.Character);
            var player = online.FirstOrDefault(candidate => candidate.Account.Selected is { } target
                && identity.Matches(candidate.Account, target, ServerGroup));
            if (player?.Account.Selected is { } live)
                return OnlineRow(live, player.Identity.ChannelId, player.Snapshot);
            var character = friend.Character;
            return new Client110FriendRow(ServerGroup, 0, character.Name, character.Level,
                character.Job, character.Gameplay.Progression.GrowType, 0);
        }).ToArray();
        return SendAsync(context, recipient, 0, Client110FriendPackets.ListNoticeOpcode, 0,
            Client110FriendPackets.FriendList(full, rows), token);
    }

    private static async ValueTask SendAsync(RouteContext context, Recipient recipient, byte @class, ushort opcode,
        ushort sequence, byte[] body, CancellationToken token)
    {
        bool Current() => recipient.Current(context.Session);
        if (!Current()) return;
        var frame = PacketCodec.EncodeGame(PacketDirection.ServerToClient, @class, opcode, sequence, body);
        if (context.SendCompletedAsync is not { } send)
        {
            await context.SendAsync(frame, token);
            return;
        }
        try { await send(frame, Current, token); }
        catch (LocalPlayerProjectionStaleException) { }
    }

    private sealed class EntryProjection
    {
        public Recipient? Identity { get; set; }
    }

    private sealed class DepartureHandler(IFrameHandler inner) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var prior = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            bool completed = false;
            try
            {
                var result = await inner.HandleAsync(packet, context, token);
                completed = true;
                return result;
            }
            finally
            {
                var after = context.Session.Snapshot.Get<LocalAccountSnapshot>();
                if (prior is { Selected: { } subject } && context.OnlinePeers is { } peers
                    && (after is null || after.Phase == LocalEntryPhase.Exited || after.OwnerGuid != prior.OwnerGuid
                        || after.Epoch != prior.Epoch || after.Selected?.Id != subject.Id))
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await PublishDepartureAsync(prior, context.Session.Id, peers, deadline.Token);
                    }
                    catch (Exception) when (!completed)
                    {
                        // Preserve the original route failure after the departure was committed.
                    }
                }
            }
        }
    }

    private sealed class EntryHandler(Client110FriendModule module, IFrameHandler inner) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var result = await inner.HandleAsync(packet, context, token);
            if (result.Outcome is "LocalEntryTownReady" or "LocalEntryTownEntered" or "LocalEntryAlreadyTownReady"
                or "LocalEntrySpecialLobbyReady")
                return await LocalSessionProjectionGate.RunAsync(context, token, () => module.ProjectEntryAsync(context, result, token));
            return result;
        }
    }
}
