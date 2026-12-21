using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static partial class Client110CollectionTests
{
    public static IEnumerable<(string, Func<Task>)> DatabaseCases()
    {
        yield return ("110CN B750 碎片道具在预写后到期时不发布", () => PieceCommit(true));
        yield return ("110CN B750 未过期的碎片入账可提交", () => PieceCommit(false));
        yield return ("110CN B749 碎片道具按存储时钟与实际格位判定可用性", () => PieceDeadline(true));
        yield return ("110CN B749 有效道具扣一份并记入碎片", () => PieceDeadline(false));
        yield return ("110CN B748 怪物图鉴写入绑定角色与账号资产版本", () => PieceRevision(true));
        yield return ("110CN B748 同版本碎片预写可撤销", () => PieceRevision(false));
        yield return ("110CN B747 区域奖满包转信时保留原封装", () => RegionMail(true));
        yield return ("110CN B747 未封装区域奖正常转信", () => RegionMail(false));
        yield return ("110CN B746 区域奖励模板缺失时不写已领取记录", () => RegionReward(true));
        yield return ("110CN B746 升星后领取区域奖励", () => RegionReward(false));
        yield return ("110CN B745 转寄数量超过一堆时按模板上限拆分附件", () => MailStacks(true));
        yield return ("110CN B745 一堆可装下时只生成一份附件", () => MailStacks(false));
        yield return ("110CN B744 提交前材料到期时回滚登记", () => RegisterCommit(true));
        yield return ("110CN B744 提交时仍有效的登记一次提交", () => RegisterCommit(false));
        yield return ("110CN B743 满包转邮件保留图鉴奖励的完整属性", () => AdventureMail(true));
        yield return ("110CN B743 普通无期限奖励可转寄", () => AdventureMail(false));
        yield return ("110CN B742 登记材料按事务时钟和开放格复核", () => RegisterDeadline(true));
        yield return ("110CN B742 到期前一秒能登记", () => RegisterDeadline(false));
        yield return ("110CN B741 登记前确认账号仓库和角色版本", () => RegisterRevision(true));
        yield return ("110CN B741 当前版本可准备并回滚登记", () => RegisterRevision(false));
        yield return ("110CN B740 组奖励缺件时保留登记材料和资格", () => CompleteRewards(true));
        yield return ("110CN B740 两件组奖励完整到账", () => CompleteRewards(false));
        yield return ("110CN B739 武器也能登记到装备图鉴", () => RegisterEquipment(true));
        yield return ("110CN B739 普通装备登记和扣除保持一致", () => RegisterEquipment(false));
    }

    private static LocalItemTemplate Material(uint id)
        => new(id, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 10000, 0, 1, ushort.MaxValue, new('A', 64));

    private sealed class CollectionClock : TimeProvider
    {
        internal long Now = 1900000000;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }

    private sealed record Fixture(MySqlStateStore Store, LocalAccountSnapshot Account, LocalAssetsSnapshot Assets,
        LocalItemAsset Item, CollectionClock Clock)
    {
        public ValueTask<IPreparedCommandEffect> Register(LocalAccountSnapshot? expected = null)
            => Store.PrepareAdventureCollectionRegisterAsync(expected ?? Account,
                new(Item.Template.Kind == LocalItemKind.Stackable ? 0 : 1, Item.Location, Item.Slot), default);

        public async Task VerifySource()
        {
            var read = await Store.ReadAssetsAsync(Account, default);
            Check.True(LocalItemRules.SameAssets(Assets, read));
            var state = await Store.ReadAdventureCollectionAsync(Account, default);
            Check.True(state.EquipItems.IsEmpty && state.CardItems.IsEmpty && state.CardGroups.IsEmpty && state.EquipGroups.IsEmpty);
        }
    }

    private static async Task WithSource(LocalItemTemplate source, Func<Fixture, Task> verify,
        ImmutableArray<Client110AdventureCollectionReward> rewards = default, Func<uint, LocalItemTemplate?>? templates = null)
    {
        await using var db = await MySqlTestDatabase.CreateAsync();
        await using var lease = await MySqlLocalEntryTests.Activate(db);
        var clock = new CollectionClock();
        var store = new MySqlStateStore(lease, clock);
        var account = await MySqlLocalEntryTests.Roster(store, Guid.NewGuid());
        var hero = new LocalEntryTests.SyntheticTemplates().Get(0)! with
        {
            Gameplay = LocalGameplayProfile.Empty with
            {
                Initialized = true, Progression = LocalProgressionState.Empty with { Hp = 1000 }
            }
        };
        using (var create = await store.PrepareCreateAsync(account, "BookTest", hero, 1, default))
        { create.Commit(); account = create.Proposed; }
        using (var select = await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters.Single() }, false, default))
        { select.Commit(); account = select.Proposed; }
        var before = await store.ReadAssetsAsync(account, default);
        var grant = LocalGiftBoxRules.Grant(source, source.Kind == LocalItemKind.Stackable ? 2u : 1u, clock.GetUtcNow());
        var proposed = LocalAssetMutations.PlanChange(account, before, [], [grant], new());
        using (var seed = await store.PrepareGameplayChangeAsync(account, before, account.Selected!, proposed, default))
        { seed.Commit(); account = seed.ProposedAccount; before = seed.ProposedAssets; }
        var item = LocalItemRules.All(before).Single(x => x.Template.TemplateId == source.TemplateId);
        var group = new Client110AdventureCollectionGroup(1, 1, [source.TemplateId], rewards.IsDefault ? [] : rewards);
        bool card = source.Kind == LocalItemKind.Stackable;
        var section = Client110AdventureCollectionSection.Empty(card ? 0 : 1);
        section = section with { Groups = section.Groups.Add(1, group), ItemToGroups = section.ItemToGroups.Add(source.TemplateId, [1]) };
        var catalog = Client110AdventureCollectionCatalog.Empty;
        store.InitializeClient110AdventureCollection(card ? catalog with { Cards = section } : catalog with { Equips = section }, templates);
        await verify(new(store, account, before, item, clock));
    }

    private static Task RegisterEquipment(bool weapon)
        => WithSource(new LocalItemTemplate(weapon ? 30291u : 100050891u,
            weapon ? LocalItemKind.Weapon : LocalItemKind.Equipment, 9, 64, weapon ? (ushort)12 : (ushort)21,
            1, 35, 1, ushort.MaxValue, new('A', 64)) { WornSlotIsNative = !weapon }, async f =>
        {
            using var write = await f.Register();
            var result = (Client110AdventureCollectionOutcome)write.Success.Outcome!;
            Check.True(write.Commit() is null);
            var after = await f.Store.ReadAssetsAsync(result.Account!, default);
            Check.True(!LocalItemRules.All(after).Any(x => x.InstanceId == f.Item.InstanceId));
            var state = await f.Store.ReadAdventureCollectionAsync(result.Account!, default);
            Check.True(state.EquipItems.SetEquals([f.Item.Template.TemplateId]) && state.EquipGroups.SetEquals([1u]));
        });

    private static Task CompleteRewards(bool missing)
        => WithSource(Material(3601), async f =>
        {
            if (missing)
            {
                await Check.ThrowsAsync<LocalAdventureCollectionRefusal>(async () => { using var write = await f.Register(); });
                await f.VerifySource();
                return;
            }
            using var ok = await f.Register();
            var result = (Client110AdventureCollectionOutcome)ok.Success.Outcome!;
            Check.True(ok.Commit() is null);
            var after = await f.Store.ReadAssetsAsync(result.Account!, default);
            Check.Equal(2u, after.Items.Single(x => x.Template.TemplateId == 10333179).Count);
            Check.Equal(1u, after.Items.Single(x => x.Template.TemplateId == 10332371).Count);
            Check.Equal(1u, after.Items.Single(x => x.InstanceId == f.Item.InstanceId).Count);
        }, [new(10333179, 2), new(10332371, 1)], id => missing && id == 10332371 ? null : Material(id));

    private static LocalAccountSnapshot PreviousRevision(LocalAccountSnapshot account)
    {
        var old = account.Selected! with { Revision = account.Selected!.Revision - 1 };
        return account with { Selected = old, Characters = [old] };
    }

    private static Task RegisterRevision(bool stale)
        => WithSource(Material(3601), async f =>
        {
            if (stale)
            {
                await Check.ThrowsAsync<LocalAdventureCollectionRefusal>(async () =>
                {
                    using var write = await f.Register(PreviousRevision(f.Account));
                });
            }
            else
            {
                using var write = await f.Register();
                Check.True(write.Success.Outcome is Client110AdventureCollectionOutcome { RegisteredItemId: 3601 });
            }
            await f.VerifySource();
        });

    private static LocalItemTemplate Timed(uint id) => Material(id) with { RelativeLifetimeSeconds = 60, PvfGiftItem = true };

    private static Task RegisterDeadline(bool expired)
        => WithSource(Timed(3601), async f =>
        {
            f.Clock.Now += expired ? 60 : 59;
            if (expired)
            {
                await Check.ThrowsAsync<LocalAdventureCollectionRefusal>(async () => { using var write = await f.Register(); });
                await f.VerifySource();
            }
            else
            {
                using var write = await f.Register();
                Check.True(write.Commit() is null);
                var result = (Client110AdventureCollectionOutcome)write.Success.Outcome!;
                Check.True((await f.Store.ReadAdventureCollectionAsync(result.Account!, default)).CardItems.Contains(3601u));
            }
        });

    private static LocalItemTemplate SingleSlotReward(uint id) => Material(id) with { LastBagSlot = 121 };

    private static Task AdventureMail(bool timed)
        => WithSource(Material(3601), async f =>
        {
            using var write = await f.Register();
            var result = (Client110AdventureCollectionOutcome)write.Success.Outcome!;
            Check.True(write.Commit() is null && result.SentRewardsByMail);
            var mail = result.Account!.Selected!.Gameplay.Mailbox.Mails.Single();
            var reward = mail.Attachments.Single().Asset;
            Check.Equal(10347774u, reward.Template.TemplateId);
            Check.True(reward.InstanceId != Guid.Empty);
            Check.Equal(timed ? f.Clock.Now + 2592000 : (long?)null, reward.Attributes.ExpiresAt);
            Check.Equal(timed ? 1902592000 : 0, BitConverter.ToInt32(reward.Raw119.AsSpan(56, 4)));
        }, [new(10347774, 1)], id => SingleSlotReward(id) with { PvfGiftItem = true, RelativeLifetimeSeconds = timed ? 2592000u : 0u });

    private static Task RegisterCommit(bool expired)
        => WithSource(Timed(3601), async f =>
        {
            using (var write = await f.Register())
            {
                f.Clock.Now += expired ? 60 : 59;
                var rejected = write.Commit();
                if (expired)
                    Check.True(rejected?.Outcome is Client110AdventureCollectionOutcome { Error: 3, StateChanges.IsEmpty: true });
                else
                    Check.True(rejected is null);
            }
            if (expired) await f.VerifySource();
        });

    private static Task MailStacks(bool split)
        => WithSource(Material(3601), async f =>
        {
            using var write = await f.Register();
            var result = (Client110AdventureCollectionOutcome)write.Success.Outcome!;
            Check.True(write.Commit() is null && result.SentRewardsByMail);
            var parts = result.Account!.Selected!.Gameplay.Mailbox.Mails.Single().Attachments;
            Check.Equal(split ? 2 : 1, parts.Length);
            Check.Equal(parts.Length, parts.Select(x => x.Asset.InstanceId).Distinct().Count());
            Check.Equal(4L, parts.Sum(x => (long)x.Asset.Count));
            Check.True(parts.All(x => x.Asset.Count <= x.Asset.Template.StackLimit && x.Asset.InstanceId != Guid.Empty));
        }, [new(10333179, 4)], id => SingleSlotReward(id) with { NativeStackLimit = split ? 3u : 4u });

    private static async Task PrepareRegion(Fixture f, LocalItemTemplate? template)
    {
        var catalog = Catalog();
        var group = new Client110MonsterGroupDefinition(1, 1, [1], [new(1, 1, 10333179, 4)]);
        f.Store.InitializeClient110MonsterCollection(catalog with { Groups = catalog.Groups.Add(1, group) }, _ => template);
        using (var grant = await f.Store.PrepareMonsterPieceGrantAsync(f.Account, new(1, 10), default))
            Check.True(grant.Commit() is null);
        using (var upgrade = await f.Store.PrepareMonsterCollectionUpgradeAsync(f.Account, new(1), default))
            Check.True(upgrade.Commit() is null);
    }

    private static Task RegionReward(bool missing)
        => WithSource(Material(10329653), async f =>
        {
            await PrepareRegion(f, missing ? null : Material(10333179));
            if (missing)
            {
                await Check.ThrowsAsync<LocalMonsterCollectionRefusal>(async () =>
                {
                    using var write = await f.Store.PrepareMonsterCollectionGroupRewardAsync(f.Account, new(1, 1), default);
                });
                var state = await f.Store.ReadMonsterCollectionAsync(f.Account, default);
                Check.True(state.GetClaimedSteps(1).IsEmpty);
                Check.Equal(1, state.GetMonster(1).Grade);
                return;
            }
            using var ok = await f.Store.PrepareMonsterCollectionGroupRewardAsync(f.Account, new(1, 1), default);
            var outcome = (Client110MonsterCollectionOutcome)ok.Success.Outcome!;
            Check.True(ok.Commit() is null);
            var bag = await f.Store.ReadAssetsAsync(outcome.Account!, default);
            Check.Equal(4u, bag.Items.Single(x => x.Template.TemplateId == 10333179).Count);
            Check.True((await f.Store.ReadMonsterCollectionAsync(outcome.Account!, default)).GetClaimedSteps(1).Contains(1));
        });

    private static Task RegionMail(bool sealedReward)
        => WithSource(Material(10329653), async f =>
        {
            await PrepareRegion(f, SingleSlotReward(10333179) with { PvfGiftItem = true, InitialSealed = sealedReward });
            using var write = await f.Store.PrepareMonsterCollectionGroupRewardAsync(f.Account, new(1, 1), default);
            var outcome = (Client110MonsterCollectionOutcome)write.Success.Outcome!;
            Check.True(write.Commit() is null && outcome.SentByMail);
            var reward = outcome.Account!.Selected!.Gameplay.Mailbox.Mails.Single().Attachments.Single().Asset;
            Check.Equal(4u, reward.Count);
            Check.Equal((byte)(sealedReward ? 1 : 0), reward.Attributes.Binding);
            Check.Equal(reward.Attributes.Binding, reward.Raw119[13]);
            Check.True((await f.Store.ReadMonsterCollectionAsync(outcome.Account!, default)).GetClaimedSteps(1).Contains(1));
        });

    private static ValueTask<IPreparedCommandEffect> UsePiece(Fixture f, LocalAccountSnapshot? account = null)
        => f.Store.PrepareMonsterPieceUseItemAsync(account ?? f.Account, new(f.Item.Slot, 321), default);

    private static Task PieceRevision(bool stale)
        => WithSource(Material(10329653), async f =>
        {
            f.Store.InitializeClient110MonsterCollection(Catalog());
            if (stale)
            {
                await Check.ThrowsAsync<LocalMonsterCollectionRefusal>(async () =>
                {
                    using var write = await UsePiece(f, PreviousRevision(f.Account));
                });
                Check.True((await f.Store.ReadMonsterCollectionAsync(f.Account, default)).Monsters.IsEmpty);
            }
            else
            {
                using var write = await UsePiece(f);
                Check.True(write.Success.Outcome is Client110MonsterCollectionOutcome { UpdatedCollectionNo: 1 });
            }
            Check.True(LocalItemRules.SameAssets(f.Assets, await f.Store.ReadAssetsAsync(f.Account, default)));
        });

    private static Task PieceDeadline(bool expired)
        => WithSource(Timed(10329653), async f =>
        {
            f.Store.InitializeClient110MonsterCollection(Catalog());
            f.Clock.Now += expired ? 60 : 59;
            if (expired)
            {
                await Check.ThrowsAsync<LocalMonsterCollectionRefusal>(async () => { using var write = await UsePiece(f); });
                Check.True(LocalItemRules.SameAssets(f.Assets, await f.Store.ReadAssetsAsync(f.Account, default)));
                Check.True((await f.Store.ReadMonsterCollectionAsync(f.Account, default)).Monsters.IsEmpty);
                return;
            }
            using var ok = await UsePiece(f);
            var result = (Client110MonsterCollectionOutcome)ok.Success.Outcome!;
            Check.True(ok.Commit() is null);
            var bag = await f.Store.ReadAssetsAsync(result.Account!, default);
            Check.Equal(1u, bag.Items.Single(x => x.InstanceId == f.Item.InstanceId).Count);
            Check.Equal(1, (await f.Store.ReadMonsterCollectionAsync(result.Account!, default)).GetMonster(1).Pieces[1]);
        });

    private static Task PieceCommit(bool expired)
        => WithSource(Timed(10329653), async f =>
        {
            f.Store.InitializeClient110MonsterCollection(Catalog());
            using (var write = await UsePiece(f))
            {
                f.Clock.Now += expired ? 60 : 59;
                var refused = write.Commit();
                if (expired)
                    Check.True(refused?.Outcome is Client110MonsterCollectionOutcome { Error: 3, StateChanges.IsEmpty: true });
                else
                    Check.True(refused is null);
            }
            if (expired)
            {
                Check.True(LocalItemRules.SameAssets(f.Assets, await f.Store.ReadAssetsAsync(f.Account, default)));
                Check.True((await f.Store.ReadMonsterCollectionAsync(f.Account, default)).Monsters.IsEmpty);
            }
        });
}
