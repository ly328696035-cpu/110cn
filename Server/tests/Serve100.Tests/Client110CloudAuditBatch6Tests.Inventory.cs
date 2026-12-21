using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class Client110CloudAuditBatch6Tests
{
    private sealed class BookmarkStore : IClient110ItemDictionaryBookmarkStore
    {
        internal int Reads, Writes;
        internal Client110ItemDictionaryBookmarkState State = Client110ItemDictionaryBookmarkState.Empty.Apply(1, 2, 7);

        public Task<Client110ItemDictionaryBookmarkState> ReadItemDictionaryBookmarksAsync(
            LocalAccountSnapshot expected, CancellationToken token)
        {
            Reads++;
            return Task.FromResult(State);
        }

        public Task<Client110ItemDictionaryBookmarkState> UpdateItemDictionaryBookmarksAsync(
            LocalAccountSnapshot expected, byte operation, short category, uint itemId, CancellationToken token)
        {
            Writes++;
            State = State.Apply(operation, category, itemId);
            return Task.FromResult(State);
        }
    }

    private static LocalAccountSnapshot InventoryOwner(Guid owner, LocalSpecialAssetsState? special = null)
        => CreateAccount(special: special) with { Account = LocalAccountSnapshot.LocalAccount, OwnerGuid = owner };

    private static LocalAssetsSnapshot Inventory(LocalAccountSnapshot actor, params LocalItemAsset[] items)
        => new(actor.OwnerGuid, actor.Epoch, actor.Selected!.Id, actor.Selected.Revision, [])
        { Items = [.. items], AccountRevision = actor.AssetRevision };

    private static async Task BookmarkInput(byte operation, uint itemId, bool reject)
    {
        var actor = InventoryOwner(Guid.NewGuid());
        var context = ChannelTownFeatureTestStore.Context(actor, Inventory(actor), new(LocalChannelKind.Town, true));
        var store = new BookmarkStore();
        var executor = new Client110ItemDictionaryBookmarkExecutor(store, new SeedOnlyExecutor());
        var result = await executor.ExecuteAsync(new Client110ItemDictionaryBookmarkCommand(operation, 2, itemId, 0), context, default);
        Check.Equal(reject ? "Rejected" : "Applied", result.Outcome!.Status);
        Check.Equal(reject ? 0 : 1, store.Writes);
        Check.Equal(0, store.Reads);
        Check.Equal(reject, store.State.Categories.ContainsKey(2));
    }

    private static RouteContext InventoryRoute(GameSession session, List<WirePacket> frames)
        => new(session, (raw, _) =>
        {
            frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true, NativeRequestIsNew = true };

    private static Task<RouteResult> InventoryRequest(RouteContext ctx, ushort opcode, byte[] body, CancellationToken token = default)
    {
        var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, 3, false, body, []);
        var routes = opcode == 2032 ? Client110ItemDictionaryBookmarkModule.Routes() : Client110AssetsSkillsModule.CommandRoutes();
        return routes.Single(pair => pair.Key == packet.Key).Value.HandleAsync(packet, ctx, token).AsTask();
    }

    private static async Task BookmarkRepeat(bool stale)
    {
        var store = new BookmarkStore();
        await using var session = new GameSession(8, new Client110ItemDictionaryBookmarkExecutor(store, new SeedOnlyExecutor()));
        await session.SubmitAsync(new SeedOnlyCommand([InventoryOwner(session.Id)]));
        var frames = new List<WirePacket>();
        var ctx = InventoryRoute(session, frames) with { NativeRequestIsNew = !stale };
        await InventoryRequest(ctx, 2032, [4, 2, 0, 0, 0, 0, 0]);
        Check.Equal(stale ? 0 : 1, store.Writes);
        Check.Equal(stale ? 1 : 0, store.Reads);
        Check.Equal((ushort)2224, frames.Single().Opcode);
        Check.Bytes(stale ? [1, 0, 0, 0, 2, 0, 1, 0, 7, 0, 0, 0] : [0, 0, 0, 0], frames.Single().Body);
    }

    private static async Task BookmarkWait(bool reselected)
    {
        var store = new BookmarkStore();
        await using var session = new GameSession(8, new Client110ItemDictionaryBookmarkExecutor(store, new SeedOnlyExecutor()));
        var channel = new LocalChannelState(LocalChannelKind.Town, true) { SelectionGeneration = 4 };
        await session.SubmitAsync(new SeedOnlyCommand([InventoryOwner(session.Id), channel]));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var gate = LocalSessionProjectionGate.For(session);
        await gate.WaitAsync(limit.Token);
        Task<RouteResult> request;
        try
        {
            request = InventoryRequest(InventoryRoute(session, []), 2032, [2, 2, 7, 0, 0, 0, 0], limit.Token);
            Check.False(request.IsCompleted);
            if (reselected)
                await session.SubmitAsync(new SeedOnlyCommand([channel with { SelectionGeneration = 5 }]), limit.Token);
        }
        finally { gate.Release(); }
        await request.WaitAsync(limit.Token);
        Check.Equal(reselected ? 0 : 1, store.Writes);
        Check.Equal(reselected, store.State.Categories.ContainsKey(2));
    }

    private static async Task BookmarkDelivery(bool reselected, bool entry)
    {
        var store = new BookmarkStore();
        await using var session = new GameSession(8, new Client110ItemDictionaryBookmarkExecutor(store, new SeedOnlyExecutor()));
        var channel = new LocalChannelState(LocalChannelKind.Town, true) { SelectionGeneration = 6 };
        await session.SubmitAsync(new SeedOnlyCommand([InventoryOwner(session.Id), channel]));
        var sent = new List<WirePacket>();
        Func<bool>? deliver = null;
        var ctx = InventoryRoute(session, sent) with
        {
            TrySendBatch = (batch, guard) =>
            {
                Check.Equal((ushort)2224, PacketCodec.Decode(batch.Single(), TransportKind.Game, PacketDirection.ServerToClient).Opcode);
                deliver = guard;
                return true;
            }
        };
        if (entry) await Client110ItemDictionaryBookmarkModule.ProjectTownAsync(ctx, 3, default);
        else await InventoryRequest(ctx, 2032, [3, 2, 0, 0, 0, 0, 0]);
        if (reselected) await session.SubmitAsync(new SeedOnlyCommand([channel with { SelectionGeneration = 7 }]));
        Check.Equal(!reselected, sent.Count > 0 || deliver?.Invoke() == true);
        Check.Equal(1, store.Reads);
    }
}
