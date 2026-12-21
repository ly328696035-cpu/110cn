using Serve100.Game;

namespace Serve100.Tests;

internal static partial class LocalGmWeiyangMailTests
{
    private sealed class OddItems(LocalSystemMailDraft draft) : ILocalItemTemplates
    {
        public LocalItemTemplate? Get(uint id) => draft.Attachments.FirstOrDefault(x => x.Template.TemplateId == id)?.Template;
    }

    private static async Task SeedJade(LocalGmGameTests.Fixture f)
    {
        var draft = WeiyangMailTests.TwoOddDraft();
        var commerce = new LocalCommerceExecutor(f.AssetsStore, CommerceTests.FixtureCatalog(equipment: true),
            new OddItems(draft), new FoundationExecutor());
        async Task Run(LocalCommerceCommand command, LocalCommerceStatus expected)
        {
            var result = (LocalCommerceOutcome)f.Apply(await commerce.ExecuteAsync(command, f.Context, default)).Outcome!;
            Check.True(result.Result == expected, result.Result + " " + result.Reason);
        }
        await Run(new LocalSystemMailCommand("inventory-odd", draft, 10), LocalCommerceStatus.MailDelivered);
        var mail = f.Account.Selected!.Gameplay.Mailbox.Mails.Single();
        await Run(new LocalMailClaimCommand(1, [.. mail.Attachments.Select(x => x.ClaimId)]), LocalCommerceStatus.MailClaimed);
        Check.Equal(2, f.Assets.Items.Length);
    }

    private static async Task ApplyInventory(LocalGmGameTests.Fixture f, SessionCommand command, LocalAssetsStatus expected)
    {
        var executor = new LocalAssetsExecutor(f.AssetsStore, new FoundationExecutor());
        var result = (LocalAssetsOutcome)f.Apply(await executor.ExecuteAsync(command, f.Context, default)).Outcome!;
        Check.True(result.Result == expected, result.Result + " " + result.Reason);
    }

    private static async Task JadePermutation(bool move)
    {
        await using var f = await LocalGmGameTests.NewMySql();
        await SeedJade(f);
        var jade = f.Assets.Items.Single(x => x.Slot == 0);
        var revision = f.Assets.Revision;
        await ApplyInventory(f, new LocalClient110PermutationSortCommand(47, 0, move ? [1, 0] : [0, 1]), LocalAssetsStatus.Sorted);
        Check.Equal(revision + (move ? 1 : 0), f.Assets.Revision);
        Check.True(LocalItemRules.Same(jade with { Slot = move ? (ushort)1 : (ushort)0 }, f.Assets.Items.Single(x => x.InstanceId == jade.InstanceId)));
        await f.ColdUnchanged(f.Assets);
    }

    private static async Task JadeSortLock(bool change)
    {
        await using var f = await LocalGmGameTests.NewMySql();
        await SeedJade(f);
        var original = f.Assets.Items.Single(x => x.Slot == 100);
        var revision = f.Assets.Revision;
        await ApplyInventory(f, new LocalClient110BagSortLockCommand(47, 100, change), LocalAssetsStatus.Projected);
        Check.Equal(revision + (change ? 1 : 0), f.Assets.Revision);
        Check.True(LocalItemRules.Same(original with { Raw119 = original.Raw119.SetItem(96, change ? (byte)1 : (byte)0) },
            f.Assets.Items.Single(x => x.InstanceId == original.InstanceId)));
        await f.ColdUnchanged(f.Assets);
        if (!change) return;
        await ApplyInventory(f, new LocalClient110BagSortLockCommand(47, 100, false), LocalAssetsStatus.Projected);
        Check.True(LocalItemRules.Same(original, f.Assets.Items.Single(x => x.InstanceId == original.InstanceId)));
        await f.ColdUnchanged(f.Assets);
    }

    private static async Task JadeSecurity(bool change)
    {
        await using var f = await LocalGmGameTests.NewMySql();
        await SeedJade(f);
        var original = f.Assets.Items.Single(x => x.Slot == 0);
        long revision = f.Assets.Revision;
        if (change) await ApplyInventory(f, new LocalClient110ItemLockCommand(47, 0, LocalItemLockOperation.Lock, 1800000000),
            LocalAssetsStatus.Projected);
        await ApplyInventory(f, new LocalClient110ItemLockCommand(47, 0, LocalItemLockOperation.Unlock, 1800000000),
            change ? LocalAssetsStatus.Projected : LocalAssetsStatus.Rejected);
        Check.Equal(revision + (change ? 2 : 0), f.Assets.Revision);
        var expected = change ? original with { Attributes = original.Attributes with { Locked = true, UnlockAt = 1800000060L } } : original;
        Check.True(LocalItemRules.Same(expected, f.Assets.Items.Single(x => x.InstanceId == original.InstanceId)));
        await f.ColdUnchanged(f.Assets);
    }

    private static async Task JadeExpiration(bool expire)
    {
        await using var f = await LocalGmGameTests.NewMySql();
        await SeedJade(f);
        var original = f.Assets.Items.Single(x => x.Slot == 0);
        if (expire)
        {
            // Seed an already pending unlock independently of the commands under test.
            await LocalGmGameTests.ExecuteMySql(f, """
                UPDATE local_item_assets
                SET attributes_json=json_set(CONVERT(attributes_json USING utf8mb4),
                    '$.Locked', CAST('true' AS JSON), '$.UnlockAt', 1800000060)
                WHERE location=47 AND slot=0
                """);
            f.Assets = await f.ReadColdAssets(f.Account);
            Check.Equal(1800000060L, f.Assets.Items.Single(x => x.Slot == 0).Attributes.UnlockAt);
        }
        var revision = f.Assets.Revision;
        await ApplyInventory(f, new LocalClient110ItemLockExpireCommand(1800000060L), LocalAssetsStatus.Projected);
        Check.Equal(revision + (expire ? 1 : 0), f.Assets.Revision);
        Check.True(LocalItemRules.Same(original, f.Assets.Items.Single(x => x.Slot == 0)));
        await f.ColdUnchanged(f.Assets);
    }
}
