using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static IEnumerable<uint> ChanceDesigns()
    {
        foreach (var (start, length) in new[] { (10315113, 13), (10319562, 6), (10319637, 1), (10319810, 134),
            (10325766, 40), (490024643, 25), (490024679, 15) })
            foreach (int id in Enumerable.Range(start, length)) yield return (uint)id;
    }

    private static LocalAssetsSnapshot ChanceInputs(LocalAccountSnapshot account, LocalAssetsSnapshot assets,
        LocalPvfItemTemplates items, LocalClient110RecipeDefinition recipe, DateTimeOffset now, bool spareRefund)
    {
        var grants = recipe.Materials.Select(m => LocalGiftBoxRules.Grant(items.Get(m.TemplateId)!,
            m.Count + (spareRefund && recipe.FailureMaterial?.TemplateId == m.TemplateId ? 1u : 0u), now))
            .Append(LocalGiftBoxRules.Grant(items.Get(recipe.TemplateId)!, 1, now)).ToImmutableArray();
        return LocalAssetMutations.PlanChange(account, assets, [], grants, new(Gold: recipe.Chance!.GoldCost), preferQuickSlots: false);
    }

    private static Task ChanceRecipeResources(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var now = DateTimeOffset.UtcNow;
        var account = ReadyAccount();
        int tested = 0;
        foreach (uint id in ChanceDesigns())
        {
            try
            {
                var recipe = catalog.ReadRecipe(id);
                var rule = recipe.Chance!;
                bool remodel = id is >= 10315113 and <= 10315125;
                bool fee = id == 10319637 || id is >= 10319810 and <= 10319943;
                bool ozma = id is >= 10325766 and <= 10325790 or >= 490024643 and <= 490024667;
                int rate = id switch { >= 490024643 => 4000, >= 10325766 => 3000, _ => 1000 };
                Check.Equal(rate, rule.SuccessRate);
                Check.Equal(fee ? 300000L : 0L, rule.GoldCost);
                Check.Equal(rate == 1000, recipe.Product.InitialSealed);
                Check.Equal(ozma, rule.OzmaVariant != 0);
                Check.Equal(ozma, recipe.Product.OzmaFilmVariants is not null);
                Check.Equal(remodel, !rule.RemodelWeights.IsDefaultOrEmpty);
                if (remodel)
                    Check.True(rule.RemodelWeights.SequenceEqual([150u, 400u, 400u, 30u, 15u, 5u]));
                uint refund = rate == 1000 ? (remodel ? 10315126u : 0u) : ozma ? 490021192u : 10316031u;
                uint count = rate == 4000 ? 50u : rate == 3000 ? 80u : remodel ? 100u : 0u;
                Check.Equal(refund, rule.FailureMaterial?.TemplateId ?? 0);
                Check.Equal(count, rule.FailureCount);
                (uint, uint)[] required = fee ? [(3167,150),(3262,50)]
                    : remodel ? [(10312876,50),(10315126,400),(3167,104),(3262,48),(10000224,1)]
                    : rate == 1000 ? [(10312876,95),(3167,150),(3262,50)]
                    : [(10312876,200),(refund,50),(3167,300)];
                Check.True(recipe.Materials.SequenceEqual(required));

                var seed = ChanceInputs(account, MakeAssets(account, 0), items, recipe, now, false);
                var before = LocalItemRules.WithItems(seed, LocalItemRules.All(seed).Select(row => row with { InstanceId = Guid.NewGuid() }));
                var source = LocalItemRules.All(before).Single(row => row.Template.TemplateId == id);
                var cmd = new LocalClient110RecipeCommand(1, source.Slot, 1, source, recipe, 73);
                LocalAssetsSnapshot Plan(LocalClient110RecipeCommand c, LocalAssetsSnapshot? assets = null)
                    => LocalClient110RecipeEnchantExecutor.PlanRecipe(account, assets ?? before, c, now).Assets;
                Check.Throws<InvalidDataException>(() => Plan(cmd));
                var win = cmd with { Draw = rate - 1, RemodelDraw = remodel ? 999 : null };
                var won = Plan(win);
                var result = LocalItemRules.All(won).Single();
                Check.Equal(recipe.Product.TemplateId, result.Template.TemplateId);
                Check.Equal(0L, won.Gold);
                Check.Equal(rule.OzmaVariant, result.Raw119[114]);
                Check.Equal((byte)(rate == 1000 ? 1 : 0), result.Raw119[13]);
                Check.Equal((byte)(remodel ? 5 : 0), result.Attributes.Reinforcement);
                Check.Equal(result.Attributes.Reinforcement, result.Raw119[10]);
                if (remodel)
                {
                    Check.Throws<InvalidDataException>(() => Plan(win with { RemodelDraw = null }));
                    Check.Throws<InvalidDataException>(() => Plan(win with { RemodelDraw = 1000 }));
                    int lower = 0;
                    for (byte stage = 0; stage <= 5; stage++)
                    {
                        int upper = lower + (int)rule.RemodelWeights[stage];
                        foreach (int value in new[] { lower, upper - 1 })
                            Check.Equal(stage, LocalItemRules.All(Plan(win with { RemodelDraw = value })).Single().Raw119[10]);
                        lower = upper;
                    }
                }

                var fail = cmd with { Draw = rate };
                var lost = Plan(fail);
                Check.Equal(0L, lost.Gold);
                var returns = LocalItemRules.All(lost);
                Check.Equal(count == 0 ? 0 : 1, returns.Length);
                if (count != 0)
                {
                    Check.Equal(refund, returns.Single().Template.TemplateId);
                    Check.Equal(count, returns.Single().Count);
                }
                Check.Throws<InvalidDataException>(() => Plan(fail with { Draw = 10000 }));
                Check.Throws<InvalidDataException>(() => Plan(fail with { RemodelDraw = 0 }));
                Check.Throws<InvalidDataException>(() => Plan(win with { Count = 2 }));
                if (fee)
                {
                    var shortGold = before with { Gold = 299999 };
                    Check.Throws<InvalidDataException>(() => Plan(fail, shortGold));
                    Check.Throws<InvalidDataException>(() => Plan(win, shortGold));
                }
                tested++;
            }
            catch (Exception e) { throw new InvalidOperationException($"C25 {id}: {e.Message}", e); }
        }
        Check.Equal(234, tested);
        return Task.CompletedTask;
    }

    private static async Task ChanceRecipeStorage(string pvf, string profile, uint id, bool win)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var recipe = catalog.ReadRecipe(id);
        var rule = recipe.Chance!;
        int outcome = win ? recipe.SuccessRate - 1 : recipe.SuccessRate;
        int? remodel = win && rule.RemodelTotal > 0 ? rule.RemodelTotal - 1 : null;
        int draws = 0;
        var owner = new WorkshopOwner
        {
            RecipeDraw = upper =>
            {
                if (draws++ == 0) { Check.Equal(10000, upper); return outcome; }
                Check.Equal(rule.RemodelTotal, upper);
                return remodel ?? throw new InvalidOperationException("Unexpected remodel roll");
            }
        };
        await using var session = new GameSession(8, owner);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        owner.Fixture = f;
        var now = DateTimeOffset.UtcNow;
        long baseline = f.Assets.Gold;
        var seed = ChanceInputs(f.Account, f.Assets, items, recipe, now, true);
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets,
            f.Account.Selected! with { Level = 110 }, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        await f.Reconnect(session.Id);
        var map = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == id);
        var command = new LocalClient110RecipeCommand(21, map.Slot, 1, map, recipe, 957)
            { Draw = outcome, RemodelDraw = remodel };
        var plan = LocalClient110RecipeEnchantExecutor.PlanRecipe(f.Account, f.Assets, command, now);
        var proof = new LocalClient110WorkshopPlan(command, plan.Assets, now, null);
        using (await f.AssetsStore.PrepareClient110WorkshopAsync(f.Account, f.Assets, proof, default)) { }
        Check.True(LocalItemRules.SameAssets(f.Assets, await f.AssetsStore.ReadAssetsAsync(f.Account, default)));
        Check.Equal(baseline + rule.GoldCost, f.Assets.Gold);
        Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(f.Account, f.Assets,
            proof with { Assets = plan.Assets with { Gold = plan.Assets.Gold + 1 } }));
        if (remodel is not null)
            Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(f.Account, f.Assets,
                proof with { Request = command with { RemodelDraw = 0 } }));

        await session.SubmitAsync(new ObserveFrameCommand("WorkshopBootstrap"));
        var handler = Client110RecipeEnchantModule.Routes(catalog).Single(p => p.Key.Opcode == 25).Value;
        var sequence = new NativeRequestSequence();
        var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 25, 21, false,
            new PacketWriter(11).U32(map.Slot).U8(0).U16(1).U32(0).Bytes(), []);
        async Task<List<WirePacket>> Send()
        {
            var frames = new List<WirePacket>();
            var context = new RouteContext(session, (raw, _) =>
            {
                frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true, NativeRequestPosition = sequence.Observe(21), NativeRequestIsNew = sequence.IsNew };
            await handler.HandleAsync(packet, context, default);
            f.Sync(session);
            return frames;
        }
        var frames = await Send();
        Check.True(frames.Select(p => p.Opcode).SequenceEqual(new ushort[] { 25, 13 }), $"C25 {id} frames {string.Join(',', frames.Select(p => p.Opcode))}");
        var ack = frames[0].Body;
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
        Check.Equal(win ? (byte)1 : (byte)0, ack[offset]);
        uint outputId = win ? recipe.Product.TemplateId : rule.FailureMaterial?.TemplateId ?? 0;
        Check.Equal(outputId == 0 ? (byte)0 : (byte)1, ack[offset + 1]);
        if (outputId != 0)
        {
            var product = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == outputId);
            Check.Equal((byte)0, ack[offset + 2]);
            Check.Bytes(Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(product)), ack[(offset + 3)..]);
        }
        else Check.Equal(offset + 2, ack.Length);
        Check.Bytes(Client110FestivalItemsModule.OrdinaryBagPacket188(f.Assets), frames[1].Body);
        var revision = f.Assets.Revision;
        Check.Bytes([0, 4, 0], (await Send()).Single().Body);
        Check.Equal(remodel is null ? 1 : 2, draws);
        Check.Equal(revision, f.Assets.Revision);
        var saved = LocalItemRules.All(f.Assets).OrderBy(row => row.Slot).ToArray();
        await f.Reconnect(Guid.NewGuid());
        var reloaded = LocalItemRules.All(f.Assets).OrderBy(row => row.Slot).ToArray();
        Check.Equal(saved.Length, reloaded.Length);
        for (int n = 0; n < saved.Length; n++) Check.True(LocalItemRules.Same(saved[n], reloaded[n]));
        Check.Equal(baseline, f.Assets.Gold);
        Check.True(!reloaded.Any(row => row.Template.TemplateId == id));
        foreach (var input in recipe.Materials)
        {
            uint left = input.TemplateId == rule.FailureMaterial?.TemplateId ? 1u + (win ? 0u : rule.FailureCount) : 0;
            Check.Equal(left, reloaded.SingleOrDefault(row => row.Template.TemplateId == input.TemplateId)?.Count ?? 0);
        }
        var equipment = reloaded.SingleOrDefault(row => row.Template.TemplateId == recipe.Product.TemplateId);
        if (!win) Check.True(equipment is null);
        else
        {
            Check.Equal(rule.OzmaVariant, equipment!.Raw119[114]);
            Check.Equal(remodel is null ? (byte)0 : (byte)5, equipment.Attributes.Reinforcement);
            Check.Equal(equipment.Attributes.Reinforcement, equipment.Raw119[10]);
            Check.Equal(recipe.Product.InitialSealed ? (byte)1 : (byte)0, equipment.Attributes.Binding);
        }
    }
}
