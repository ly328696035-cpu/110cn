using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

/// <summary>
/// Native 110CN Dungeon & Life (魔界农场) persistent build/layout module (C1921, C1908, C1924, N2089, N2090, N2086, N2096).
/// </summary>
public sealed class Client110DungeonAndLifeModule(IClient110DungeonAndLifeStore store)
{
    public IEnumerable<KeyValuePair<RouteKey, IFrameHandler>> Routes()
    {
        yield return Route(Client110DungeonAndLifePackets.FarmOpcode, new FarmHandler());
        yield return Route(Client110DungeonAndLifePackets.BuildOpcode, new BuildHandler(store));
        yield return Route(Client110DungeonAndLifePackets.RemoveTreeOpcode, new RemoveTreeHandler(store));
    }

    public static async ValueTask ProjectEntryAsync(
        RouteContext context,
        ushort sequence,
        IClient110DungeonAndLifeStore store,
        CancellationToken token, Client110FarmCatalogSnapshot? farmCatalog = null)
    {
        var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
        if (account is null || string.IsNullOrEmpty(account.Account) || !LocalEntryRules.Owns(account, context.Session.Id))
            return;

        var state = await store.ReadAsync(account.Account, token);
        await SendBuildInfoAsync(context, sequence, state, token);
        await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0,
            Client110DungeonAndLifePackets.GoldNoticeOpcode, sequence,
            Client110DungeonAndLifePackets.GoldNotice(state.FarmGold)), token);
        uint points = farmCatalog is null ? state.PlayPoint
            : Client110FarmRules.AvailablePoints(state, farmCatalog, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await SendPointsAsync(context, sequence, points, token);
        if (farmCatalog is not null || !state.Crops.IsDefaultOrEmpty)
            await SendFarmAsync(context, sequence, state, token);
    }

    private static ValueTask SendPointsAsync(RouteContext context, ushort sequence, uint points, CancellationToken token)
        => context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0,
            Client110DungeonAndLifePackets.PlayPointNoticeOpcode, sequence,
            Client110DungeonAndLifePackets.PlayPointNotice(points)), token);

    private static ValueTask SendFarmAsync(RouteContext context, ushort sequence, Client110DungeonAndLifeState state, CancellationToken token)
    {
        var crops = state.Crops.ToDictionary(c => c.FieldId);
        var rows = state.Buildings.Where(b => b.IsStored == 0 && Client110FarmRules.IsField(b.BuildingId))
            .Select(b => b.BuildingId).Distinct().Order().Select(id => crops.TryGetValue(id, out var crop)
                ? new Client110FarmWireRow(id, crop.SeedId, crop.ReadyAt, 0)
                : new Client110FarmWireRow(id, uint.MaxValue, uint.MaxValue, 0)).ToArray();
        return context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0,
            Client110DungeonAndLifePackets.FarmNoticeOpcode, sequence, Client110DungeonAndLifePackets.FarmNotice(rows)), token);
    }

    private sealed class FarmHandler : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var request = Client110DungeonAndLifePackets.ReadFarm(packet.Body);
            var result = context.NativeRequestIsNew != false
                ? (await context.Session.SubmitAsync(
                    new Client110FarmCommand(request.Action, request.FieldId, request.SeedId), token)).Outcome as Client110FarmOutcome
                : new Client110FarmOutcome("Replay");
            if (result is null || result.Status == "LeaseLost")
                throw new ProtocolException("Farm session owner unavailable");
            if (result.Farm is not { } farm || result.Assets is not { } assets)
            {
                await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1,
                    Client110DungeonAndLifePackets.FarmOpcode, packet.Sequence,
                    Client110DungeonAndLifePackets.FarmRejected()), token);
                await context.RecordResultAsync("Client110FarmRejected", result.Status);
                return new("Client110FarmRejected", result.Status);
            }

            if (request.Action != 2)
                await Client110FestivalItemsModule.SendOrdinaryBag188Async(context, packet.Sequence, assets, token);
            await SendPointsAsync(context, packet.Sequence, farm.PlayPoint, token);
            // Planting waits for N2090. Harvest uses the cached plot until ACK1924.
            if (request.Action == 1) await SendFarmAsync(context, packet.Sequence, farm, token);
            await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1,
                Client110DungeonAndLifePackets.FarmOpcode, packet.Sequence, Client110DungeonAndLifePackets.FarmAccepted()), token);
            if (request.Action != 1) await SendFarmAsync(context, packet.Sequence, farm, token);
            string detail = $"action={request.Action}; field={request.FieldId}; seed={request.SeedId}";
            await context.RecordResultAsync("Client110FarmCommitted", detail);
            return new("Client110FarmCommitted", detail);
        }
    }

    private static ValueTask SendBuildInfoAsync(
        RouteContext context,
        ushort sequence,
        Client110DungeonAndLifeState state,
        CancellationToken token)
    {
        var buildings = state.Buildings.IsDefaultOrEmpty
            ? Array.Empty<Client110DnlBuildingWireRow>()
            : state.Buildings.Select(b => new Client110DnlBuildingWireRow(
                b.BuildingId, b.PosX, b.PosY, b.Level, b.Field10, b.Field14, b.IsStored)).ToArray();
        var decos = state.Decorations.IsDefaultOrEmpty
            ? Array.Empty<Client110DnlDecorationWireRow>()
            : state.Decorations.Select(d => new Client110DnlDecorationWireRow(
                d.DecoId, d.PosX, d.PosY, d.ExtraParam)).ToArray();
        var trees = state.RemovedTrees.IsDefaultOrEmpty
            ? Array.Empty<byte>()
            : state.RemovedTrees.ToArray();
        var plots = state.Plots.IsDefaultOrEmpty
            ? Array.Empty<Client110DnlPlotWireRow>()
            : state.Plots.Select(p => new Client110DnlPlotWireRow(p.PlotIndex, p.CropId, p.SubState)).ToArray();
        byte[] body = Client110DungeonAndLifePackets.BuildInfoNotice(
            state.FarmScore,
            state.AppearanceSlot0,
            state.AppearanceSlot1,
            state.AppearanceSlot2,
            buildings,
            decos,
            trees,
            state.FieldLevel,
            plots,
            state.FieldAttr34);
        return context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0,
            Client110DungeonAndLifePackets.BuildInfoNoticeOpcode, sequence, body), token);
    }

    private static KeyValuePair<RouteKey, IFrameHandler> Route(ushort opcode, IFrameHandler handler)
        => new(new(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode), handler);

    private sealed class BuildHandler(IClient110DungeonAndLifeStore store) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            var req = Client110PreferencePackets.ReadDungeonAndLifeBuild(packet.Body);
            var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            byte isUpgradeFlag = 0;
            bool accepted = account?.Selected is not null && LocalEntryRules.Owns(account, context.Session.Id)
                && await store.TryMutateAsync(account, state => Client110DungeonAndLifeRules.TryApplyBuild(
                    state, req.Action, req.BuildCategory, req.Slot0Id, req.Slot1Id, req.Slot2Id,
                    req.ObjectId, req.PosX, req.PosY, req.OldPosX, req.OldPosY, out isUpgradeFlag), token);
            if (!accepted)
            {
                await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1,
                    Client110DungeonAndLifePackets.BuildOpcode, packet.Sequence,
                    Client110PreferencePackets.DungeonAndLifeBuildRejected(1)), token);
                string rejected = $"action={req.Action}; cat={req.BuildCategory}; obj={req.ObjectId}";
                await context.RecordResultAsync("Client110DungeonAndLifeBuildRejected", rejected);
                return new("Client110DungeonAndLifeBuildRejected", rejected);
            }

            await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1,
                Client110DungeonAndLifePackets.BuildOpcode, packet.Sequence,
                Client110PreferencePackets.DungeonAndLifeBuildAccepted(req, isUpgradeFlag)), token);
            string detail = $"action={req.Action}; cat={req.BuildCategory}; obj={req.ObjectId}; pos=({req.PosX},{req.PosY}); upgrade={isUpgradeFlag}";
            await context.RecordResultAsync("Client110DungeonAndLifeBuildAccepted", detail);
            return new("Client110DungeonAndLifeBuildAccepted", detail);
        }
    }

    private sealed class RemoveTreeHandler(IClient110DungeonAndLifeStore store) : IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            byte treeId = Client110DungeonAndLifePackets.ReadRemoveTree(packet.Body);
            var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            bool accepted = account?.Selected is not null && LocalEntryRules.Owns(account, context.Session.Id)
                && await store.TryMutateAsync(account,
                    state => Client110DungeonAndLifeRules.TryApplyRemoveTree(state, treeId), token);
            if (!accepted)
            {
                await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1,
                    Client110DungeonAndLifePackets.RemoveTreeOpcode, packet.Sequence,
                    Client110DungeonAndLifePackets.RemoveTreeRejected(1)), token);
                await context.RecordResultAsync("Client110DungeonAndLifeRemoveTreeRejected", $"tree={treeId}");
                return new("Client110DungeonAndLifeRemoveTreeRejected", $"tree={treeId}");
            }

            await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 1,
                Client110DungeonAndLifePackets.RemoveTreeOpcode, packet.Sequence,
                Client110DungeonAndLifePackets.RemoveTreeAccepted(treeId)), token);
            string detail = $"tree={treeId}";
            await context.RecordResultAsync("Client110DungeonAndLifeRemoveTreeAccepted", detail);
            return new("Client110DungeonAndLifeRemoveTreeAccepted", detail);
        }
    }
}
