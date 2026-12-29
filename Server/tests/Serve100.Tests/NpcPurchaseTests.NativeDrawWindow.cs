using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private enum DrawWindow
    {
        SewDefinition, SewBefore, SewSuppressed, SewCancel, SewRestored,
        RelicCancel, RelicBefore, JarCancel, JarBefore, DanjinCancel, DanjinBefore
    }

    private sealed class WindowLottery(LocalLotteryDefinition jar) : ILocalLotteryCatalog
    {
        public LocalLotteryDefinition? FindLottery(uint id) => id == jar.Gift.Template.TemplateId ? jar : null;
    }

    private static async Task NativeDrawWindow(string path, string profile, DrawWindow mode)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var sewing = mode is DrawWindow.SewDefinition or DrawWindow.SewBefore or DrawWindow.SewSuppressed
            or DrawWindow.SewCancel or DrawWindow.SewRestored;
        var relic = mode is DrawWindow.RelicBefore or DrawWindow.RelicCancel;
        var danjin = mode is DrawWindow.DanjinBefore or DrawWindow.DanjinCancel;
        var cancel = mode is DrawWindow.SewCancel or DrawWindow.RelicCancel or DrawWindow.JarCancel or DrawWindow.DanjinCancel;
        var seam = new OneSewingReward(new Client110SewingMachineCatalog(provider));
        var machines = seam.FindSewingMachine(490712829)!;
        if (mode == DrawWindow.SewDefinition)
        {
            Check.True(machines.Source.ResourceExpiration == 1_684_965_600,
                $"C208 sewing machine source lost its fixed date. Loaded {machines.Source.ResourceExpiration}");
            Check.Equal(machines.Source.ResourceExpiration, machines.Key.ResourceExpiration);
            return;
        }
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Position(38, 0, 100, 100);
        await f.Save(f.Account.Selected! with { Level = 110 });
        var end = DateTimeOffset.FromUnixTimeSeconds(1_684_965_600);
        LocalItemTemplate source;
        LocalItemTemplate? key = null;
        uint reward;
        uint keys = 0;
        var now = end.AddSeconds(-2);
        ICommandExecutor executor;
        Func<ushort, ushort, SessionCommand> request;
        if (sewing)
        {
            source = machines.Source;
            key = machines.Key;
            keys = machines.KeyCount;
            reward = machines.Groups.Single().Entries.Single().ItemId;
            if (mode == DrawWindow.SewRestored)
            {
                // This inventory was created with fixed deadlines disabled. Reload the strict catalog on use.
                source = source with { ResourceExpiration = null };
                key = key with { ResourceExpiration = null };
            }
            executor = new LocalSewingMachineExecutor(f.AssetsStore, seam, f.Executor(), () => now);
            request = (s, k) => new LocalSewingMachineOpenCommand(23, s, source.TemplateId, k, key.TemplateId);
        }
        else if (relic)
        {
            var catalog = new LocalPvfRandomBoxCatalog(provider);
            Check.Equal(1, catalog.Prepare([490018195]));
            var def = catalog.FindRandomBox(490018195)!;
            source = def.Source;
            key = def.Key;
            keys = 1;
            reward = def.Reward.TemplateId;
            end = DateTimeOffset.FromUnixTimeSeconds(source.ResourceExpiration!.Value);
            executor = new LocalRandomBoxExecutor(f.AssetsStore, catalog, f.Executor(), () => now, activities: [def.UsableEvent]);
            request = (s, k) => new LocalRandomBoxOpenCommand(23, s, source.TemplateId, k, key.TemplateId, 1);
        }
        else if (danjin)
        {
            var jars = new LocalPvfAncientHeroLuckyBoxCatalog(provider);
            Check.Equal(1, jars.Prepare([490711015]));
            source = jars.FindLuckyBox(490711015)!.Source;
            reward = 490711264;
            end = DateTimeOffset.FromUnixTimeSeconds(source.ResourceExpiration!.Value);
            executor = new LocalAncientHeroLuckyBoxExecutor(f.AssetsStore, jars, new LocalAncientHeroLuckyBoxTests.Towns(),
                f.Executor(), () => now, _ => 0);
            request = (s, _) => new LocalAncientHeroLuckyBoxOpenCommand(23, 0, s, source.TemplateId, 0);
        }
        else
        {
            // The live 110CN archive contains retired dates in the sea jar's pool.
            // Prepare the original pool under host settings, then time only the test source.
            LocalLotteryDefinition? loaded = null;
            await Client110ExpiryTestScope.Run(true, () =>
            {
                loaded = new LocalPvfLotteryCatalog(provider).FindLottery(7254);
                return Task.CompletedTask;
            });
            var jar = loaded ?? throw new InvalidDataException("Expected the complete live sea jar pool");
            source = jar.Gift.Template with { ResourceExpiration = end.ToUnixTimeSeconds() };
            reward = 63006;
            var timed = new WindowLottery(jar with { Gift = jar.Gift with { Template = source } });
            executor = new LocalLotteryExecutor(f.AssetsStore, timed, f.Executor(), () => now, _ => 54618);
            request = (s, _) => new LocalLotteryOpenCommand(23, s);
        }
        now = end.AddSeconds(-2);
        var grant = LocalGiftBoxRules.Grant(source, 1, now);
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            key is null ? [grant] : [grant, LocalGiftBoxRules.Grant(key, keys, now)], new());
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        string before = await f.ReadFactsAsync();
        var prior = f.Assets;
        if (mode == DrawWindow.SewSuppressed)
        {
            LocalFixedExpirationPolicy.DisableFixedExpirations = true;
            LocalFixedExpirationPolicy.DisableAllItemExpirations = true;
            seam = new OneSewingReward(new Client110SewingMachineCatalog(provider));
            executor = new LocalSewingMachineExecutor(f.AssetsStore, seam, f.Executor(), () => now);
            now = end.AddDays(1);
        }
        if (mode == DrawWindow.SewRestored) now = end;
        ushort Slot(uint id) => f.Assets.Items.Single(i => i.Template.TemplateId == id).Slot;
        var command = request(Slot(source.TemplateId), key is null ? (ushort)0 : Slot(key.TemplateId));
        var context = f.Context();
        context = context with { Snapshot = context.Snapshot with
            { Modules = context.Snapshot.Modules!.SetItem(typeof(LocalChannelState), new LocalChannelState(LocalChannelKind.Town)) } };
        var effect = await executor.ExecuteAsync(command, context, default);
        using (var write = effect.Prepared)
        {
            if (mode == DrawWindow.SewRestored)
            {
                Check.True(write is null && effect.Outcome is LocalSewingMachineOutcome { Result: LocalRandomBoxStatus.Rejected }
                    && seam.Rolls == 0, $"C208 undated stock must stop at the catalog deadline. Rolls {seam.Rolls}");
            }
            else
            {
                Check.True(write is not null, $"C{(sewing ? 208 : relic ? 1122 : danjin ? 2039 : 27)} {mode} rejected at valid admission");
                if (mode != DrawWindow.SewSuppressed) now = end.AddSeconds(cancel ? 0 : -1);
                var failure = write!.Commit();
                if (cancel)
                    Check.True(failure?.Outcome?.Status == "PersistenceFailure", $"{mode} deadline committed: {failure is null}");
                else
                    Check.True(failure is null, $"{mode} failed before deadline");
            }
        }
        bool unspent = cancel || mode == DrawWindow.SewRestored;
        if (unspent) Check.Equal(before, await f.ReadFactsAsync());
        await f.Reconnect(Guid.NewGuid());
        if (unspent)
        {
            foreach (var item in prior.Items)
                Check.True(LocalItemRules.Same(item, f.Assets.Items.Single(i => i.InstanceId == item.InstanceId)));
            Check.Equal(prior.Premium, f.Assets.Premium);
            Check.Equal(prior.TreasureGauge, f.Assets.TreasureGauge);
        }
        else
        {
            Check.True(!f.Assets.Items.Any(i => i.Template.TemplateId == source.TemplateId || i.Template.TemplateId == key?.TemplateId));
            if (sewing || relic || danjin)
                Check.Equal(danjin ? 2u : 1u, f.Assets.Items.Single(i => i.Template.TemplateId == reward).Count);
            else
                Check.True(f.Account.Selected!.Gameplay.SpecialAssets.Items.Single(i => i.Template.TemplateId == reward).Pet?.NativeSerial > 0);
        }
    }
}
