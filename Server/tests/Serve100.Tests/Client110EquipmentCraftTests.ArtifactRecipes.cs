using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static LocalAssetsSnapshot ArtifactInputs(LocalAccountSnapshot account, LocalAssetsSnapshot assets,
        LocalPvfItemTemplates items, LocalClient110RecipeDefinition recipe, DateTimeOffset now, uint copies = 1)
    {
        var grants = recipe.Materials.Select(m => LocalGiftBoxRules.Grant(items.Get(m.TemplateId)!, m.Count * copies, now))
            .Append(LocalGiftBoxRules.Grant(items.Get(recipe.TemplateId)!, copies, now)).ToImmutableArray();
        return LocalAssetMutations.PlanChange(account, assets, [], grants, new(), preferQuickSlots: false);
    }

    private static Task ArtifactRecipeResources(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var account = ReadyAccount();
        var now = DateTimeOffset.UtcNow;
        // Explicit output order matters. In particular 100960225 is a red artifact despite its number.
        (uint First, ushort Color, uint Cost, uint[] Products)[] groups =
        [
            (10343729, 27, 500, [100950227]),
            (10343730, 27, 1500, [100950236]),
            (10344011, 27, 500, [100950228, 100950229, 100950230, 100950231, 100950232, 100950233,
                100950234, 100950226, 100950235, 100950244, 100950245, 100950246]),
            (10344023, 28, 500, [100960227, 100960228, 100960229, 100960230, 100960231, 100960232,
                100960233, 100960234, 100960243, 100960244, 100960245]),
            (10344034, 29, 500, [100970224, 100970225, 100970226]),
            (10344039, 27, 1500, [100950237, 100950238, 100950239, 100960225, 100950247]),
            (10344044, 28, 1500, [100960235, 100960236, 100960237, 100960238, 100960246]),
            (490031184, 29, 500, [400970030, 400970031, 400970032]),
            (490031187, 29, 1500, [400970033])
        ];
        var tested = new HashSet<uint>();
        foreach (var group in groups)
        for (int index = 0; index < group.Products.Length; index++)
        {
            uint id = group.First + (uint)index;
            var recipe = catalog.ReadRecipe(id);
            var artifact = recipe.PetArtifact ?? throw new InvalidDataException($"Missing artifact for C25 {id}");
            Check.True(artifact is { Kind: LocalSpecialItemKind.PetArtifact, InitialSealed: true }, $"C25 artifact {id}");
            Check.Equal(group.Products[index], artifact.TemplateId);
            Check.True(tested.Add(artifact.TemplateId));
            Check.Equal(group.Color, artifact.WornSlot);
            Check.Equal(1u, recipe.ProductCount);
            Check.True(recipe.Materials.SequenceEqual([(10343719u, group.Cost), (10327283u, group.Cost)]));
            var seed = ArtifactInputs(account, MakeAssets(account, 0), items, recipe, now);
            var before = LocalItemRules.WithItems(seed, LocalItemRules.All(seed).Select(x => x with { InstanceId = Guid.NewGuid() }));
            var source = LocalItemRules.All(before).Single(row => row.Template.TemplateId == id);
            var command = new LocalClient110RecipeCommand(1, source.Slot, 1, source, recipe, 73);
            foreach (var ingredient in recipe.Materials)
            {
                var missing = LocalItemRules.WithItems(before, LocalItemRules.All(before).Select(row =>
                    row.Template.TemplateId == ingredient.TemplateId ? row with { Count = row.Count - 1 } : row));
                Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(account, missing, command, now));
            }
            var plan = LocalClient110RecipeEnchantExecutor.PlanRecipe(account, before, command, now);
            var proof = new LocalClient110WorkshopPlan(command, plan.Assets, now, null) { Special = plan.Special };
            LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before, proof);
            LocalAssetsRules.ValidateGameplayPlan(account, before, proof.ApplyTo(account.Selected!), plan.Assets);
            Check.True(LocalItemRules.All(plan.Assets).IsEmpty);
            Check.Equal(0L, plan.Assets.Gold);
            var created = plan.Special!.Items.Single();
            Check.Equal(artifact, created.Template);
            Check.Equal((byte)7, created.Location);
            Check.Equal((ushort)160, created.Slot);
            Check.Equal((byte)group.Color, created.Artifact!.Color);
            Check.Equal(73u, created.Attributes.QualitySeed);
            Check.Equal(artifact.MaximumDurability, created.Attributes.Durability);
            Check.Equal((byte)1, created.Attributes.Binding);
            Check.Equal((byte)1, created.Core153[13]);
            Check.True(created.InstanceId == Guid.Empty && created.Artifact!.DetailId == Guid.Empty);
            Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before,
                proof with { Special = null }));
        }
        Check.Equal(42, tested.Count);

        var batch = catalog.ReadRecipe(10343729);
        var supplied = ArtifactInputs(account, MakeAssets(account, 0), items, batch, now, 2);
        var inputs = LocalItemRules.WithItems(supplied, LocalItemRules.All(supplied).Select(row => row with { InstanceId = Guid.NewGuid() }));
        var map = LocalItemRules.All(inputs).Single(row => row.Template.TemplateId == batch.TemplateId);
        var pair = new LocalClient110RecipeCommand(2, map.Slot, 2, map, batch, 98) { ExtraQualities = [99u] };
        var gift = LocalGiftSpecialRewards.Artifact(batch.PetArtifact!, now, 97);
        LocalAccountSnapshot Filled(int occupied)
        {
            var character = account.Selected!;
            var filled = LocalSpecialAssetsRules.PlanGrant(character.Gameplay, Enumerable.Repeat(gift, occupied).ToImmutableArray())
                .MaterializeSpecialAssets(Guid.NewGuid, () => throw new InvalidOperationException("Artifact allocated a pet serial"));
            var selected = character with { Gameplay = filled };
            return account with { Selected = selected, Characters = [selected] };
        }
        var full = Filled(56);
        Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(full, inputs,
            pair with { Count = 1, ExtraQualities = [] }, now));
        var shortOne = Filled(55);
        Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(shortOne, inputs, pair, now));
        Check.Equal(55, shortOne.Selected!.Gameplay.SpecialAssets.Items.Length);
        Check.Equal(2u, LocalItemRules.All(inputs).Single(row => row.Template.TemplateId == map.Template.TemplateId).Count);
        var exact = Filled(54);
        var two = LocalClient110RecipeEnchantExecutor.PlanRecipe(exact, inputs, pair, now);
        var additions = two.Special!.Items.Where(row => row.InstanceId == Guid.Empty).OrderBy(row => row.Slot).ToArray();
        Check.True(additions.Select(row => row.Slot).SequenceEqual(new ushort[] { 214, 215 }));
        Check.True(additions.Select(row => row.Attributes.QualitySeed).SequenceEqual([98u, 99u]));
        Check.True(LocalItemRules.All(two.Assets).IsEmpty);
        return Task.CompletedTask;
    }

    private static async Task ArtifactRecipeStorage(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var recipe = catalog.ReadRecipe(10344042);
        var now = DateTimeOffset.UtcNow;
        var owner = new WorkshopOwner();
        await using var session = new GameSession(8, owner);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        owner.Fixture = f;
        var seed = ArtifactInputs(f.Account, f.Assets, items, recipe, now);
        // An identical artifact already in slot 160 belongs in the snapshot, never in ACK25's output list.
        var selected = f.Account.Selected!;
        var gameplay = LocalSpecialAssetsRules.PlanGrant(selected.Gameplay,
            [LocalGiftSpecialRewards.Artifact(recipe.PetArtifact!, now, 37)]);
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets,
            selected with { Level = 110, Gameplay = gameplay }, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        await f.Reconnect(session.Id);
        var original = f.Account.Selected!.Gameplay.SpecialAssets.Items.Single();
        var design = LocalItemRules.All(f.Assets).Single(row => row.Template.TemplateId == recipe.TemplateId);
        var command = new LocalClient110RecipeCommand(21, design.Slot, 1, design, recipe, 965);
        var plan = LocalClient110RecipeEnchantExecutor.PlanRecipe(f.Account, f.Assets, command, now);
        var proof = new LocalClient110WorkshopPlan(command, plan.Assets, now, null) { Special = plan.Special };
        var initial = await f.ReadFactsAsync();
        using (await f.AssetsStore.PrepareClient110WorkshopAsync(f.Account, f.Assets, proof, default)) { }
        Check.Equal(initial, await f.ReadFactsAsync());
        Check.True(LocalItemRules.SameAssets(f.Assets, await f.AssetsStore.ReadAssetsAsync(f.Account, default)));
        Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(f.Account, f.Assets,
            proof with { Special = f.Account.Selected!.Gameplay.SpecialAssets }));

        await session.SubmitAsync(new ObserveFrameCommand("WorkshopBootstrap"));
        var handler = Client110RecipeEnchantModule.Routes(catalog).Single(p => p.Key.Opcode == 25).Value;
        var sequence = new NativeRequestSequence();
        var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 25, 21, false,
            new PacketWriter(11).U32(design.Slot).U8(0).U16(1).U32(0).Bytes(), []);
        async Task<List<WirePacket>> Send()
        {
            var replies = new List<WirePacket>();
            var context = new RouteContext(session, (raw, _) =>
            {
                replies.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true, NativeRequestPosition = sequence.Observe(21), NativeRequestIsNew = sequence.IsNew };
            await handler.HandleAsync(packet, context, default);
            f.Sync(session);
            return replies;
        }
        var frames = await Send();
        Check.True(frames.Select(p => p.Opcode).SequenceEqual(new ushort[] { 25, 13, 13 }));
        var saved = f.Account.Selected!.Gameplay.SpecialAssets;
        LocalSpecialAssetsRules.Validate(saved);
        Check.Equal(2, saved.Items.Length);
        Check.True(LocalSpecialAssetsRules.Same(original, saved.Items.Single(row => row.Slot == 160)));
        var product = saved.Items.Single(row => row.Slot == 161);
        Check.Equal(100960225u, product.Template.TemplateId);
        Check.Equal((byte)27, product.Artifact!.Color);
        Check.Equal((byte)1, product.Attributes.Binding);
        var ack = frames[0].Body;
        Check.Equal(4 + 7 * plan.Debits.Length + 189, ack.Length);
        Check.Equal((byte)1, ack[0]);
        Check.Equal(plan.Debits.Length, (int)ack[1]);
        int offset = 2;
        foreach (var debit in plan.Debits)
        {
            Check.Equal((byte)0, ack[offset]);
            Check.Equal(debit.Expected!.Slot, BinaryPrimitives.ReadUInt16LittleEndian(ack.AsSpan(offset + 1)));
            Check.Equal(debit.Count, BinaryPrimitives.ReadUInt32LittleEndian(ack.AsSpan(offset + 3)));
            offset += 7;
        }
        Check.Bytes([1, 1, 7], ack.AsSpan(offset, 3).ToArray());
        var row188 = Client110MallGiftPackets.SpecialItemRow188(LocalSpecialAssetsModule.ItemView(product));
        Check.Bytes(row188, ack[(offset + 3)..]);
        Check.Bytes(Client110FestivalItemsModule.OrdinaryBagPacket188(f.Assets), frames[1].Body);
        Check.Bytes(Client110FestivalItemsModule.PetBagPacket188(f.Account.Selected!, f.Assets), frames[2].Body);
        Check.Bytes([7, 2, 0], frames[2].Body[..3]);
        Check.Bytes(row188, frames[2].Body[(3 + 188)..]);
        var revision = f.Assets.Revision;
        Check.Bytes([0, 4, 0], (await Send()).Single().Body);
        Check.Equal(revision, f.Assets.Revision);
        await f.Reconnect(Guid.NewGuid());
        var cold = await f.ColdMySqlStoreAsync();
        var assets = await cold.ReadAssetsAsync(f.Account, default);
        Check.True(LocalSpecialAssetsRules.SameState(saved, f.Account.Selected!.Gameplay.SpecialAssets));
        Check.Equal(seed.Gold, assets.Gold);
        Check.False(LocalItemRules.All(assets).Any(row => row.Template.TemplateId is 10344042 or 10343719 or 10327283 or 100960225));
        Check.Bytes(frames[2].Body, Client110FestivalItemsModule.PetBagPacket188(f.Account.Selected!, assets));
    }
}
