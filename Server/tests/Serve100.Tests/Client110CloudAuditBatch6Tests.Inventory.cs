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

    private sealed class InventoryStore : ILocalAssetsStore
    {
        public LocalAssetsSnapshot Current = null!;
        public int Commits;
        public Task<LocalAssetsSnapshot> ReadAssetsAsync(LocalAccountSnapshot expected, CancellationToken token)
            => Task.FromResult(Current);

        public ValueTask<IPreparedLocalAssetsWrite> PrepareAssetsAsync(LocalAccountSnapshot expected,
            LocalAssetsSnapshot before, LocalAssetsSnapshot next, CancellationToken token)
            => PrepareGameplayChangeAsync(expected, before, expected.Selected!, next, token);

        public ValueTask<IPreparedLocalAssetsWrite> PrepareGameplayChangeAsync(LocalAccountSnapshot expected,
            LocalAssetsSnapshot before, LocalCharacter character, LocalAssetsSnapshot next, CancellationToken token)
        {
            LocalAssetsRules.ValidateGameplayPlan(expected, before, character, next);
            var rows = next with { Revision = before.Revision + 1 };
            var proposed = LocalAssetsRules.ProposedGameplayAccount(expected, before, character, rows);
            return ValueTask.FromResult<IPreparedLocalAssetsWrite>(new Write(this, proposed, rows));
        }

        private sealed class Write(InventoryStore store, LocalAccountSnapshot actor,
            LocalAssetsSnapshot assets) : IPreparedLocalAssetsWrite
        {
            public LocalAccountSnapshot ProposedAccount => actor;
            public LocalAssetsSnapshot ProposedAssets => assets;
            public void Commit()
            {
                store.Current = assets;
                store.Commits++;
            }
            public void Dispose() { }
        }
    }

    private static async Task SortDenial(byte list)
    {
        var store = new InventoryStore();
        await using var session = new GameSession(8, new LocalAssetsExecutor(store, new SeedOnlyExecutor()));
        var actor = InventoryOwner(session.Id) with { Phase = LocalEntryPhase.TownLoading };
        store.Current = Inventory(actor);
        await session.SubmitAsync(new SeedOnlyCommand([actor, store.Current]));
        var frames = new List<WirePacket>();
        await InventoryRequest(InventoryRoute(session, frames), 20, [list, 0, 2, 0, 1, 0, 0, 0]);
        Check.Equal(0, store.Commits);
        Check.Equal((ushort)20, frames.Single().Opcode);
        Check.Bytes([0, 0, 0, 4, 0, 0, 0, 8, list, 16, 0], frames.Single().Body);
    }

    private static async Task SortInput(bool malformed, bool stale)
    {
        var store = new InventoryStore();
        await using var session = new GameSession(8, new LocalAssetsExecutor(store, new SeedOnlyExecutor()));
        var actor = InventoryOwner(session.Id);
        var stack = StackableAsset(StackableTemplate(70110), 2, 0, 3);
        store.Current = Inventory(actor, stack);
        await session.SubmitAsync(new SeedOnlyCommand([actor, store.Current]));
        var frames = new List<WirePacket>();
        var ctx = InventoryRoute(session, frames) with { NativeRequestIsNew = !stale };
        var result = await InventoryRequest(ctx, 20, [2, 20, 2, 0, 1, 0, malformed ? (byte)1 : (byte)0, 0]);
        bool rejected = stale || malformed;
        Check.Equal(rejected ? "Client110InventorySortRejected" : "Client110InventorySortAccepted", result.Outcome);
        Check.Equal(rejected ? 0 : 1, store.Commits);
        Check.True(LocalItemRules.Same(stack with { Slot = rejected ? (ushort)0 : (ushort)1 }, store.Current.Items.Single()));
        Check.Equal(rejected ? 1 : 2, frames.Count);
        Check.Equal((ushort)20, frames[^1].Opcode);
        Check.Equal(rejected ? (byte)0 : (byte)1, frames[^1].Body[0]);
    }

    private static ImmutableArray<ushort> Permutation(params (int Left, int Right)[] swaps)
    {
        var order = Enumerable.Range(0, swaps.Max(x => Math.Max(x.Left, x.Right)) + 1).Select(n => (ushort)n).ToArray();
        foreach (var (a, b) in swaps) (order[a], order[b]) = (order[b], order[a]);
        return [.. order];
    }

    private static Task RuneSort(bool socket)
    {
        var stone = RuneEquipmentTests.Stone(socket ? (ushort)320 : (ushort)80);
        var worn = RuneEquipmentTests.Item() with { Location = 3, Slot = 34 };
        var actor = InventoryOwner(Guid.NewGuid(), new([worn, stone]));
        var result = LocalInventorySortRules.PlanClient110SpecialPermutation(actor, Inventory(actor),
            new(46, 18, Permutation((stone.Slot, 81))));
        Check.True(LocalSpecialAssetsRules.Same(stone with { Slot = socket ? (ushort)320 : (ushort)81 },
            result.Gameplay.SpecialAssets.Items.Single(x => x.InstanceId == stone.InstanceId)));
        return Task.CompletedTask;
    }

    private static LocalItemAsset Jade(ushort slot)
    {
        var grant = WeiyangMailTests.TwoOddDraft().Attachments[0];
        return new(Guid.NewGuid(), grant.Template, 1, 47, slot, grant.Attributes, grant.Raw119, []);
    }

    private static Task JadeSort(bool worn)
    {
        var row = Jade(worn ? (ushort)200 : (ushort)0);
        var actor = InventoryOwner(Guid.NewGuid());
        var after = LocalInventorySortRules.PlanClient110Permutation(actor, Inventory(actor, row),
            new(47, 0, Permutation((row.Slot, 1))));
        Check.True(LocalItemRules.Same(row with { Slot = worn ? (ushort)200 : (ushort)1 }, after.Items.Single()));
        return Task.CompletedTask;
    }

    private static Task JadePages(bool crossed)
    {
        var first = Jade(0);
        var second = Jade(2);
        var actor = InventoryOwner(Guid.NewGuid());
        var after = LocalInventorySortRules.PlanClient110Permutation(actor, Inventory(actor, first, second),
            new(47, 0, Permutation((0, crossed ? 100 : 99), (2, 3))));
        Check.True(LocalItemRules.Same(first with { Slot = crossed ? (ushort)0 : (ushort)99 },
            after.Items.Single(x => x.InstanceId == first.InstanceId)));
        Check.True(LocalItemRules.Same(second with { Slot = 3 }, after.Items.Single(x => x.InstanceId == second.InstanceId)));
        return Task.CompletedTask;
    }

    private static async Task PetSupplySort(bool locked)
    {
        var artifact = PetArtifactAsset(5000023, 162);
        var actor = InventoryOwner(Guid.NewGuid(), new([artifact]));
        var supply = StackableAsset(StackableTemplate(70090, 216, 271, petConsumable: true) with { PvfGiftItem = false },
            7, 216, 4, locked);
        var before = Inventory(actor, supply);
        var store = new InventoryStore { Current = before };
        var executor = new LocalAssetsExecutor(store, new SeedOnlyExecutor());
        var context = ChannelTownFeatureTestStore.Context(actor, before, new(LocalChannelKind.Town, true));
        var command = new LocalClient110PermutationSortCommand(7, 0, Permutation((162, 161), (216, 217)));
        var effect = await executor.ExecuteAsync(command, context, default);
        using var prepared = effect.Prepared;
        Check.True(prepared is not null, effect.Outcome?.Status ?? "Missing pet bag write");
        Check.True(prepared!.Commit() is null);
        Check.Equal(1, store.Commits);
        var owner = ((LocalAssetsOutcome)prepared.Success.Outcome!).Account;
        Check.True(LocalSpecialAssetsRules.Same(artifact with { Slot = 161 },
            owner.Selected!.Gameplay.SpecialAssets.Items.Single()));
        Check.True(LocalItemRules.Same(supply with { Slot = locked ? (ushort)216 : (ushort)217 }, store.Current.Items.Single()));
    }

    private static async Task MarkRequest(ushort opcode, bool malformed = false, bool stale = false, bool replaced = false)
    {
        var store = new InventoryStore();
        await using var session = new GameSession(8, new LocalAssetsExecutor(store, new SeedOnlyExecutor()));
        var actor = InventoryOwner(session.Id);
        var row = StackableAsset(StackableTemplate(70310), 0, 65, 3, locked: opcode is 268 or 269,
            unlockAt: opcode == 269 ? 2100000000L : null);
        if (opcode == 706) row = row with { Raw119 = row.Raw119.SetItem(96, 1) };
        var after = replaced ? row with { InstanceId = Guid.NewGuid() } : row;
        store.Current = Inventory(actor, after);
        await session.SubmitAsync(new SeedOnlyCommand([actor, Inventory(actor, row)]));
        var frames = new List<WirePacket>();
        var ctx = InventoryRoute(session, frames) with { NativeRequestIsNew = !stale };
        await InventoryRequest(ctx, opcode, malformed ? [0, 65] : [0, 65, 0]);
        bool denied = malformed || stale || replaced;
        var reply = frames.Single();
        Check.Equal(opcode, reply.Opcode);
        Check.Equal(denied ? (byte)0 : (byte)1, reply.Body[0]);
        Check.Equal(opcode switch { 268 => denied ? 7 : 8, 705 or 706 => 4, _ => denied ? 3 : 4 }, reply.Body.Length);
        Check.Equal(denied ? 0 : 1, store.Commits);
        var current = store.Current.Items.Single();
        if (denied) Check.True(LocalItemRules.Same(after, current));
        else if (opcode is 705 or 706) Check.Equal(opcode == 705 ? (byte)1 : (byte)0, current.Raw119[96]);
        else Check.True(current.Attributes.Locked && (current.Attributes.UnlockAt is not null) == (opcode == 268));
    }

    private static Task WornSortMarker(bool socket, bool worn)
    {
        if (socket)
        {
            var stone = RuneEquipmentTests.Stone(worn ? (ushort)320 : (ushort)80);
            var actor = InventoryOwner(Guid.NewGuid(), new([stone]));
            LocalCharacter Apply() => LocalInventorySortRules.PlanClient110SpecialBagSortLock(
                actor, Inventory(actor), new(46, stone.Slot, true));
            if (worn) Check.Throws<InvalidDataException>(() => Apply());
            else Check.Equal((byte)1, Apply().Gameplay.SpecialAssets.Items.Single().Core153[96]);
        }
        else
        {
            var actor = InventoryOwner(Guid.NewGuid());
            var jade = Jade(worn ? (ushort)200 : (ushort)3);
            LocalAssetsSnapshot Apply() => LocalInventorySortRules.PlanClient110BagSortLock(
                Inventory(actor, jade), new(47, jade.Slot, true));
            if (worn) Check.Throws<InvalidDataException>(() => Apply());
            else Check.Equal((byte)1, Apply().Items.Single().Raw119[96]);
        }
        return Task.CompletedTask;
    }

    private static Task CancelAtDeadline(bool due)
    {
        var actor = InventoryOwner(Guid.NewGuid());
        var item = StackableAsset(StackableTemplate(70540), 0, 65, 1, true, 1800000060L);
        var before = Inventory(actor, item);
        LocalItemAsset Cancel() => LocalItemLockRules.PlanOrdinary(actor, before,
            new(0, 65, LocalItemLockOperation.CancelUnlock, due ? 1800000060 : 1800000059)).Next.Items.Single();
        if (due)
        {
            Check.Throws<InvalidDataException>(() => Cancel());
            Check.False(LocalItemLockRules.PlanExpire(actor, before, 1800000060).Assets.Items.Single().Attributes.Locked);
        }
        else Check.True(Cancel().Attributes is { Locked: true, UnlockAt: null });
        return Task.CompletedTask;
    }

    private static async Task DiscardIdentity(bool drop, bool stale, bool changed, bool retry = false)
    {
        var store = new InventoryStore();
        var templates = new InventoryDiscardTests.Items();
        var commerce = new LocalCommerceExecutor(store, CommerceTests.FixtureCatalog(), templates, new SeedOnlyExecutor());
        await using var session = new GameSession(8, commerce);
        var actor = InventoryOwner(session.Id);
        var stack = StackableAsset(templates.Get(10)!, 0, 65, 4);
        var current = changed ? stack with { InstanceId = Guid.NewGuid() } : stack;
        store.Current = Inventory(actor, current);
        await session.SubmitAsync(new SeedOnlyCommand([actor, Inventory(actor, stack)]));
        var frames = new List<WirePacket>();
        var ctx = InventoryRoute(session, frames);
        byte[] body = drop ? [0, 0, 0, 0, 0, 65, 0, 1, 0, 0, 0]
            : [14, 0, 0, 0, 16, 0, 26, 8, 8, 1, 16, 65, 24, 10, 32, 1, 32, 0, 0];
        ushort opcode = drop ? (ushort)47 : (ushort)18;
        if (retry)
        {
            await InventoryRequest(ctx, opcode, body);
            Check.Equal(1, store.Commits);
            frames.Clear();
        }
        var outcome = await InventoryRequest(ctx with { NativeRequestIsNew = !stale }, opcode, body);
        bool accepted = retry || !stale && !changed;
        Check.Equal(accepted ? 1 : 0, store.Commits);
        Check.True(LocalItemRules.Same(current with { Count = accepted ? 3u : 4u }, store.Current.Items.Single()), outcome.Detail ?? outcome.Outcome);
        Check.Equal(accepted ? (byte)1 : (byte)0, frames.Single(x => x.Opcode == opcode).Body[0]);
    }

    private static async Task SocketReplay(bool stale, bool retry = false)
    {
        var store = new InventoryStore();
        await using var session = new GameSession(8, new LocalSpecialAssetsExecutor(store, new SeedOnlyExecutor()));
        var stone = RuneEquipmentTests.Stone(320);
        var worn = RuneEquipmentTests.Item() with { Location = 3, Slot = 34 };
        var actor = InventoryOwner(session.Id, new([worn, stone]));
        store.Current = Inventory(actor);
        await session.SubmitAsync(new SeedOnlyCommand([actor, store.Current]));
        var frames = new List<WirePacket>();
        var ctx = InventoryRoute(session, frames);
        if (retry)
        {
            await InventoryRequest(ctx, 1652, [64, 1]);
            Check.Equal(1, store.Commits);
            frames.Clear();
        }
        await InventoryRequest(ctx with { NativeRequestIsNew = !stale }, 1652, [64, 1]);
        bool reject = stale && !retry;
        Check.Equal(reject ? 0 : 1, store.Commits);
        var row = session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.SpecialAssets.Items.Single(x => x.InstanceId == stone.InstanceId);
        Check.Equal(reject ? (ushort)320 : (ushort)80, row.Slot);
        Check.Bytes(reject ? [0, 0, 0] : [1, 64, 1], frames.Single(x => x.Opcode == 1652).Body);
    }
}
