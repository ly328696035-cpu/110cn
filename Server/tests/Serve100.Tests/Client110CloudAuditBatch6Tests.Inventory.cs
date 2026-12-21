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
}
