using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class WeiyangDisjointTests
{
    private sealed class NativeJadeOwner(Fixture f) : ICommandExecutor
    {
        internal readonly Store Data = new(f);

        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is ObserveFrameCommand { Name: "LoadJades" }
                ? ValueTask.FromResult(new CommandEffect("LoadJades", new LocalSocialOutcome("Loaded", [Data.Account, Data.Assets])))
                : new LocalWeiyangDisjointExecutor(Data, f.Planner, f.Catalog, f.Catalog, f.Catalog, new FoundationExecutor())
                    .ExecuteAsync(command, context, token);
    }

    private static async Task NativeJades(bool padded)
    {
        var f = new Fixture();
        var bootstrap = new NativeJadeOwner(f);
        await using var session = new GameSession(8, bootstrap);
        var character = f.Account.Selected! with { Level = 110 };
        bootstrap.Data.Account = f.Account with { OwnerGuid = session.Id, Selected = character, Characters = [character] };
        bootstrap.Data.Assets = f.Assets with { Owner = session.Id };
        await session.SubmitAsync(new ObserveFrameCommand("LoadJades"));
        var handler = Client110FestivalItemsModule.BuildCommandHandlers(Client110FestivalCatalog.Empty, null,
            () => DateTimeOffset.UtcNow)[26];
        var sequence = new NativeRequestSequence();
        async Task<byte[]> Send(ushort seq, ushort slot, string expected, bool pad = false, bool corrupt = false)
        {
            byte[] body = f.Command(slot).Body.ToArray();
            if (pad) Array.Resize(ref body, 16);
            if (corrupt) body[^1] = 1;
            var replies = new List<WirePacket>();
            long position = sequence.Observe(seq);
            var route = new RouteContext(session, (bytes, _) =>
            {
                replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 26, seq, false, body, []);
            int count = bootstrap.Data.Prepares;
            var result = await handler.HandleAsync(packet, route, default);
            Check.True(result.Outcome == "Client110Disassemble" + expected,
                $"C26 jade slot {slot} expected {expected}, got {result.Outcome} {result.Detail}. Writes {count}->{bootstrap.Data.Prepares}");
            return replies.Single(p => p.Class == 1 && p.Opcode == 26 && p.Sequence == seq).Body;
        }
        if (padded) await Send(14, 0, "Rejected", pad: true, corrupt: true);
        Check.Equal(0, bootstrap.Data.Prepares);
        var receipt = await Send(15, 0, "Disassembled", pad: padded);
        Check.Bytes(receipt, await Send(15, 0, "Replayed"));
        var saved = bootstrap.Data.Assets;
        await Send(15, 100, "Rejected");
        Check.Equal(1, bootstrap.Data.Prepares);
        Check.True(LocalItemRules.SameAssets(saved, bootstrap.Data.Assets));
        Check.Bytes(receipt, await Send(15, 0, "Replayed", pad: padded));
        await Send(16, 100, "Disassembled", pad: padded);
        var after = bootstrap.Data.Assets;
        Check.Equal(2, bootstrap.Data.Prepares);
        Check.Equal(3u, after.Items.Single(r => r.Template.TemplateId == 11).Count);
        Check.Equal(6u, after.Items.Single(r => r.Template.TemplateId == 12).Count);
        Check.True(after.Items.All(r => r.Location != 47));
        Check.Equal(2, after.Receipts.Count);
        Check.True(after.Receipts.Values.All(r => !r.Input.Contains("NativeRequest", StringComparison.Ordinal)));
        Check.Equal(f.Assets.Gold, after.Gold);
    }
}
