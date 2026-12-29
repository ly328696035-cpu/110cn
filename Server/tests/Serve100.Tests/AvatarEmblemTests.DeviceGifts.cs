using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class AvatarEmblemTests
{
    private static async Task CheckDeviceInventory(string path, string profile, bool suppressed)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalEmblemSocketCatalog(provider);
        var items = new LocalPvfItemTemplates(provider);
        var target = new Client110GrowthCatalog(provider, items).PrepareEquipmentTemplate(100230670)!;
        var (owner, empty) = AvatarServiceTestSeed.Empty();
        var actor = owner.Selected! with { Level = 110, Job = 0 };
        var account = owner with { Selected = actor, Characters = [actor] };
        uint[] devices = [
            2749124, 490013850, 490015868, 490019044, 490021847, 490022744, 490023589, 490024480,
            490025125, 490025458, 490025478, 490026251, 490026500, 490026879, 490027225, 490027348,
            490027642, 490027814, 490028323, 490028604, 490028773, 490028940, 490029083, 490029539,
            490029620, 490029742, 490031175, 490031945, 490033368, 490033449, 490707204, 490708907,
            490708923, 490709680, 490709798, 490710928, 490711792, 490712478, 490713697
        ];
        Check.True(!catalog.IsEquipmentSocketDevice(items.Get(490713482)!));
        Check.True(!catalog.IsEquipmentSocketDevice(items.Get(2749124)! with { ResourceHash = Hash }));
        var dated = new LocalPvfItemTemplates(provider);
        var undated = new LocalPvfItemTemplates(provider);
        var missing = new List<uint>();
        foreach (var id in devices)
        {
            var template = items.Get(id)!;
            if (!catalog.IsEquipmentSocketDevice(template)) missing.Add(id);
        }
        if (suppressed)
            Check.True(missing.Count == 0, $"C908 rejected {missing.Count} declared devices including {string.Join(',', missing.Take(4))}");

        foreach (var id in devices)
        {
            var allowed = actor with { Job = id == 490708923 ? (byte)9 : (byte)0 };
            var buyer = account with { Selected = allowed, Characters = [allowed] };
            var current = items.Get(id)!;
            foreach (bool storedOff in new[] { false, true })
            {
                LocalAssetsSnapshot before = empty;
                long end = current.ResourceExpiration ?? 1_800_000_000;
                await Client110ExpiryTestScope.Run(storedOff, () =>
                {
                    var previous = (storedOff ? undated : dated).Get(id)!;
                    var first = DateTimeOffset.FromUnixTimeSeconds((previous.ResourceExpiration ?? end) - 180);
                    var seeded = LocalAssetMutations.PlanGrant(buyer, empty,
                        LocalGiftBoxRules.Grant(target, 1, first, 12345), LocalGiftBoxRules.Grant(previous, 2, first));
                    before = LocalItemRules.WithItems(seeded, LocalItemRules.All(seeded).Select(i => i with { InstanceId = Guid.NewGuid() }));
                    return Task.CompletedTask;
                });
                var tool = before.Items.Single(i => i.Template.TemplateId == id);
                var gear = before.Items.Single(i => i.Template.TemplateId == target.TemplateId);
                var command = new LocalEquipmentSocketCommand(2, gear.Slot, target.TemplateId, tool.Slot);
                LocalEquipmentSocketPlan Apply(LocalAccountSnapshot who, long instant) =>
                    LocalEquipmentSocketRules.Plan(who, before, command, catalog, instant);
                if (id == 490708923)
                    Check.Throws<InvalidDataException>(() => Apply(account, end - 1));
                if (current.ResourceExpiration is not null)
                    Check.Throws<InvalidDataException>(() => Apply(buyer, end));
                var plan = Apply(buyer, current.ResourceExpiration is null ? end + 1 : end - 1);
                LocalEquipmentSocketRules.ValidatePlan(buyer, before, plan);
                Check.True(LocalItemRules.Same(tool with { Count = 1 }, plan.Assets.Items.Single(i => i.InstanceId == tool.InstanceId)));
                Check.Equal((byte)2, plan.Assets.Items.Single(i => i.InstanceId == gear.InstanceId).Raw119[60]);
            }
        }
    }

    private static async Task NativeEquipmentGift(string path, string profile, uint packageId)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalCommerceCatalog(provider);
        var items = new LocalPvfItemTemplates(provider);
        catalog.PrepareGiftBoxes([packageId], items);
        var gift = catalog.FindGiftBox(packageId)!;
        bool upgrade = gift.RequestOpcode == 510;
        const uint equipment = 100230670, commonDevice = 2749124, emblem = 2500032;
        uint product = packageId switch
        {
            490028324 => 490028323,
            490029741 => 490029742,
            490713514 => 490713482,
            490709439 => 490706394,
            _ => throw new ArgumentOutOfRangeException(nameof(packageId))
        };
        var now = DateTimeOffset.FromUnixTimeSeconds((gift.Template.ResourceExpiration ?? 1_800_000_000) - 1);
        var target = new Client110GrowthCatalog(provider, items).PrepareEquipmentTemplate(equipment)!;
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        var grants = new List<LocalAssetGrant>
        {
            LocalGiftBoxRules.Grant(gift.Template, 1, now), LocalGiftBoxRules.Grant(target, 1, now, 12345)
        };
        if (upgrade)
        {
            grants.Add(LocalGiftBoxRules.Grant(items.Get(emblem)!, 2, now));
            grants.Add(LocalGiftBoxRules.Grant(items.Get(commonDevice)!, 1, now));
        }
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [.. grants], new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        long Clock() => now.ToUnixTimeSeconds();
        var sockets = new LocalEmblemSocketCatalog(provider);
        var upgradeCatalog = new LocalEmblemUpgradeCatalog(provider, sockets);
        ICommandExecutor executor = new LocalCommerceExecutor(f.AssetsStore, catalog, items, f.Executor(), clock: () => now);
        executor = new LocalEquipmentSocketExecutor(f.AssetsStore, sockets, executor, Clock);
        executor = new LocalEquipmentEmblemExecutor(f.AssetsStore, sockets, executor, Clock);
        executor = new LocalEmblemUpgradeExecutor(f.AssetsStore, upgradeCatalog, executor, Clock);
        await using var session = new GameSession(12, new SocketOwner(f, executor));
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new ObserveFrameCommand("EnterSocketTown"));
        var handlers = Client110FestivalItemsModule.BuildCommandHandlers(
            Client110FestivalCatalog.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "Data", "110CN")),
            null, () => now, commerce: catalog);
        var sequence = new NativeRequestSequence();
        LocalItemAsset Item(uint id) => LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == id);
        var original = Item(equipment);
        var source = Item(packageId);
        var body = upgrade ? new PacketWriter(3).U16(source.Slot).U8(0).Bytes()
            : new PacketWriter(6).U16(source.Slot).U32(1).Bytes();
        var opening = upgrade ? handlers[510] : Client110MallGiftModule.Routes([], catalog, clock: () => now).Single(x => x.Key.Opcode == 160).Value;
        var opened = await SendNative(f, session, sequence, opening, gift.RequestOpcode, 20, body);
        Check.True(opened.Result.Outcome.EndsWith("PackageOpened", StringComparison.Ordinal), opened.Result.Detail ?? opened.Result.Outcome);
        var acquired = Item(product);
        Check.Equal(upgrade ? 1u : 8u, acquired.Count);
        var device = upgrade ? Item(commonDevice) : acquired;
        async Task ExpiresDuringWrite(SessionCommand command)
        {
            var originalFacts = await f.ReadFactsAsync();
            var planned = await executor.ExecuteAsync(command, f.Context(), default);
            using var prepare = planned.Prepared;
            Check.True(prepare is not null, $"Expected a valid {product} transaction one second before expiry. Got {planned.Outcome?.Status}");
            now = now.AddSeconds(1);
            var failure = prepare!.Commit();
            Check.Equal("PersistenceFailure", failure?.Outcome?.Status ?? "Committed");
            Check.Equal(originalFacts, await f.ReadFactsAsync());
            now = now.AddSeconds(-1);
        }
        if (!upgrade && acquired.Attributes.ExpiresAt is not null)
            await ExpiresDuringWrite(new LocalEquipmentSocketCommand(21, original.Slot, equipment, device.Slot));
        var drill = new PacketWriter(8).U16(original.Slot).U32(equipment).U16(device.Slot).Bytes();
        var drilled = await SendNative(f, session, sequence, handlers[908], 908, 21, drill);
        Check.True(drilled.Result.Outcome == "Client110EquipmentSocketUsed",
            $"C908 after {packageId} gave {device.Template.TemplateId}. {drilled.Result.Outcome} {drilled.Result.Detail}");
        Check.Equal((byte)2, Item(equipment).Raw119[60]);
        if (upgrade)
        {
            var embed = new PacketWriter(15).U16(original.Slot).U32(equipment).U8(1).U16(Item(emblem).Slot).U32(emblem).U8(0).U8(1).Bytes();
            var embedded = await SendNative(f, session, sequence, handlers[907], 907, 22, embed);
            Check.Equal("Client110EquipmentEmblemUsed", embedded.Result.Outcome);
            var promotion = Client110ConsumablesModule.BuildCommandHandlers()[1788];
            var command = new LocalEmblemUpgradeCommand(23, original.Slot, 0, Item(emblem).Slot, acquired.Slot);
            var altered = LocalItemRules.WithItems(f.Assets, LocalItemRules.All(f.Assets)
                .Select(i => i.InstanceId == acquired.InstanceId ? i with { Attributes = i.Attributes with { Locked = true } } : i));
            Check.Throws<InvalidDataException>(() => LocalEmblemUpgradeRules.Plan(f.Account, altered, command, upgradeCatalog, Clock()));
            var mismatched = LocalItemRules.WithItems(f.Assets, LocalItemRules.All(f.Assets)
                .Select(i => i.Template.TemplateId == emblem ? i with { Template = items.Get(2500034)! } : i));
            Check.Throws<InvalidDataException>(() => LocalEmblemUpgradeRules.Plan(f.Account, mismatched, command, upgradeCatalog, Clock()));
            if (product == 490713482)
            {
                var stale = LocalItemRules.WithItems(f.Assets, LocalItemRules.All(f.Assets)
                    .Select(i => i.InstanceId == acquired.InstanceId ? i with { Template = i.Template with { ResourceHash = Hash } } : i));
                Check.Throws<InvalidDataException>(() => LocalEmblemUpgradeRules.Plan(f.Account, stale, command, upgradeCatalog, Clock()));
            }
            if (acquired.Attributes.ExpiresAt is not null) await ExpiresDuringWrite(command);
            var request = new PacketWriter(29).Raw(new byte[13]).I32(original.Slot).I32(0).I32(Item(emblem).Slot).I32(acquired.Slot).Bytes();
            var upgraded = await SendNative(f, session, sequence, promotion, 1788, 23, request);
            Check.True(upgraded.Result.Outcome == "Client110EmblemUpgradeUsed",
                $"C1788 after {packageId} gave {product}. {upgraded.Result.Outcome} {upgraded.Result.Detail}");
            Check.Bytes(LocalEmblemUpgradePackets.Accepted((short)original.Slot), upgraded.Ack);
            Check.True(LocalItemRules.All(f.Assets).All(i => i.Template.TemplateId != product && i.Template.TemplateId != emblem));
            Check.Equal(packageId == 490713514 ? 2u : 3u, Item(packageId == 490713514 ? 490713523u : 490709394u).Count);
        }
        else
            Check.True(LocalItemRules.Same(acquired with { Count = 7 }, Item(product)));
        var saved = f.Assets;
        await f.Reconnect(Guid.NewGuid());
        Check.True(LocalEmblemRules.SameExceptEquipmentSockets(original, Item(equipment)));
        Check.Equal(upgrade ? 490706338 : -1, BinaryPrimitives.ReadInt32LittleEndian(Item(equipment).Raw119.AsSpan(61, 4)));
        Check.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(Item(equipment).Raw119.AsSpan(65, 4)));
        Check.True(LocalItemRules.All(f.Assets).All(i => i.InstanceId != source.InstanceId));
        foreach (var row in LocalItemRules.All(saved))
            Check.True(LocalItemRules.Same(row, LocalItemRules.All(f.Assets).Single(i => i.InstanceId == row.InstanceId)));
    }
}
