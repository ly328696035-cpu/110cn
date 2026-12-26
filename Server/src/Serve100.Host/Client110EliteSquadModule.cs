using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

internal static class Client110EliteSquadModule
{
    // The 110CN mycharacters_apc_contents table uses group 2 for Black Purgatory.
    private const ushort SquadGroup = 2;

    internal static IEnumerable<KeyValuePair<RouteKey, IFrameHandler>> Routes()
    {
        yield return new(RouteTableBuilder.GameKey(Client110EliteSquadPackets.SaveOpcode), new SaveHandler());
        yield return new(RouteTableBuilder.GameKey(Client110EliteSquadPackets.TagInfoOpcode), new TagHandler());
    }

    private static LocalAccountSnapshot? Selected(RouteContext context)
    {
        var snapshot = context.Session.Snapshot;
        return context.Client110Bridge && snapshot.Active && snapshot.Get<LocalAccountSnapshot>() is { } account
            && LocalEntryRules.Owns(account, context.Session.Id) && LocalEliteSquadRules.CanSave(account)
            ? account : null;
    }

    private static ImmutableArray<ushort> Roster(LocalAccountSnapshot? account, LocalChannelState? channel)
        => account is null ? [] : channel is { SelectionRoster.IsDefaultOrEmpty: false }
            ? channel.SelectionRoster : account.Characters.Select(c => c.Id).ToImmutableArray();

    internal static byte[] SelectInfoNotice(LocalAccountSnapshot? account, LocalChannelState? channel = null)
    {
        var roster = Roster(account, channel);
        int last = account?.Adventure.EliteGroup(3) is null ? SquadGroup : 3;
        var groups = new List<Client110EliteSelection>(last);
        for (ushort group = 1; group <= last; group++)
        {
            var members = ImmutableArray.CreateBuilder<Client110EliteSlot>(Client110EliteSquadPackets.SlotCount);
            if (account is not null && account.Adventure.EliteGroup(group) is { } saved)
            {
                for (int i = 0; i < saved.Members.Length; i++)
                {
                    if (saved.Members[i] is not { } member)
                        continue;
                    int index = roster.IndexOf(member.Character);
                    if (index >= 0)
                        members.Add(new(i + 1, index, member.Skills));
                }
            }
            groups.Add(new(group, members.ToImmutable()));
        }
        return Client110EliteSquadPackets.SelectInfoNotice(groups);
    }

    private static byte[] Frame(byte packetClass, ushort opcode, ushort sequence, byte[] body) =>
        PacketCodec.EncodeGame(PacketDirection.ServerToClient, packetClass, opcode, sequence, body);

    private sealed class SaveHandler : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var account = Selected(context);
            var channel = context.Session.Snapshot.Get<LocalChannelState>();
            var roster = Roster(account, channel);
            LocalEliteSquadOutcome? outcome = null;
            bool parsed = Client110EliteSquadPackets.TryReadSave(packet.Body, out var selection);
            if (account is not null && parsed && selection is not null
                && selection.Members.All(m => m.RosterIndex < roster.Length))
            {
                var entries = selection.Members.Select(m =>
                    new LocalEliteSquadEntry(m.Slot, roster[m.RosterIndex], m.Skills)).ToImmutableArray();
                var result = await context.Session.SubmitAsync(new LocalEliteSquadCommand(selection.Group, entries), token);
                outcome = result.Outcome as LocalEliteSquadOutcome
                    ?? throw new ProtocolException("Elite setting omitted its command outcome");
                account = outcome.Account;
            }

            // No ACK1718. A rejected edit must also replace the client's tentative roster.
            await context.SendAsync(Frame(0, Client110EliteSquadPackets.SelectInfoNoticeOpcode, packet.Sequence,
                SelectInfoNotice(account, channel)), token);
            var name = outcome?.Error == 0 ? "Client110EliteSquadSaved" : "Client110EliteSquadRejected";
            string detail = $"group={selection?.Group ?? 0}; slots={selection?.Members.Length ?? 0}; error={outcome?.Error ?? 1}";
            await context.RecordResultAsync(name, detail);
            return new(name, detail);
        }
    }

    private static byte[] BuildSquad(LocalAccountSnapshot account, ushort group, out int count)
    {
        ushort owner = account.Selected!.Id;
        var apcs = new List<(byte, LocalCharacterView)>(Client110EliteSquadPackets.SlotCount);
        if (group == SquadGroup && account.Adventure.EliteGroup(group) is { } saved)
        {
            for (int i = 0; i < saved.Members.Length; i++)
            {
                if (saved.Members[i] is not { } member || member.Character == owner)
                    continue;
                var actor = account.Characters.FirstOrDefault(c => c.Id == member.Character);
                if (actor is not null)
                    apcs.Add(((byte)i, LocalEntryModule.View(actor)));
            }
        }
        count = apcs.Count;
        return count == 0 ? Client110NoblesseCodePackets.N1382SquadSoloInfo(owner)
            : Client110EliteSquadPackets.N1382SquadWithApcs(owner, apcs);
    }

    private sealed class TagHandler : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            byte[]? squad = null;
            int count = 0;
            if (Client110EliteSquadPackets.TryReadTagInfo(packet.Body, out ushort group) && Selected(context) is { } account)
            {
                // Finish encoding the entire party before sending a positive ACK.
                try { squad = BuildSquad(account, group, out count); }
                catch (Exception e) when (e is ProtocolException or InvalidDataException or OverflowException)
                {
                    squad = null;
                }
            }
            if (squad is null)
            {
                await context.SendAsync(Frame(1, Client110EliteSquadPackets.TagInfoOpcode, packet.Sequence,
                    Client110EntryPackets.Failure(1)), token);
                await context.RecordResultAsync("Client110EliteSquadTagInfoRejected", null);
                return new("Client110EliteSquadTagInfoRejected");
            }
            await context.SendAsync(Frame(1, Client110EliteSquadPackets.TagInfoOpcode, packet.Sequence, [1]), token);
            await context.SendAsync(Frame(0, Client110NoblesseCodePackets.SquadCharacterInfoNoticeOpcode,
                packet.Sequence, squad), token);
            await context.SendAsync(Frame(0, Client110EliteSquadPackets.TagDoneNoticeOpcode, packet.Sequence,
                Client110EliteSquadPackets.TagDone(group)), token);
            string detail = $"group={group}; apcs={count}";
            await context.RecordResultAsync("Client110EliteSquadTagInfo", detail);
            return new("Client110EliteSquadTagInfo", detail);
        }
    }
}
