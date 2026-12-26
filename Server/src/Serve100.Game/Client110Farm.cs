using System.Collections.Immutable;

namespace Serve100.Game;

public sealed record Client110FarmCommand(byte Action, uint FieldId, uint SeedId) : SessionCommand;
public sealed record Client110FarmCrop(uint FieldId, uint SeedId, uint ReadyAt);
public sealed record Client110FarmResult(Client110DungeonAndLifeState Next, LocalAssetsSnapshot Assets, LocalCharacter Character);
public sealed record Client110FarmCatalogSnapshot(
    IReadOnlyDictionary<uint, Client110FarmSeed> Seeds,
    IReadOnlyDictionary<uint, LocalItemTemplate> Items,
    IReadOnlyDictionary<uint, (uint Faster, uint MorePoints)> Fountain,
    IReadOnlyDictionary<uint, uint> FieldLevels,
    LocalItemTemplate TutorialBag);

public interface IClient110FarmStore
{
    ValueTask<(IPreparedLocalAssetsWrite Write, Client110FarmResult Result)?> PrepareFarmAsync(
        LocalAccountSnapshot account, LocalAssetsSnapshot assets, SessionCommand command,
        Client110FarmCatalogSnapshot catalog, long now, CancellationToken token);
}

public static class Client110FarmRules
{
    // Native fields have unique building IDs. N2089's three-byte plot records
    // are not seed records. N2090 carries the full template and absolute deadline.
    public static bool IsField(uint id) => id is >= 20 and <= 39;
    private static int Day(long now) => checked((int)((now + 2 * 3600) / 86400)); // 06:00 China Standard Time

    private static (uint Faster, uint MorePoints) Effects(Client110DungeonAndLifeState state, Client110FarmCatalogSnapshot catalog)
    {
        if (state.Buildings.IsDefaultOrEmpty) return default;
        var fountains = state.Buildings.Where(b => b.BuildingId == 5 && b.IsStored == 0).Take(2).ToArray();
        return fountains.Length == 1 ? catalog.Fountain.GetValueOrDefault(fountains[0].Level) : default;
    }

    public static uint AvailablePoints(Client110DungeonAndLifeState state, Client110FarmCatalogSnapshot catalog, long now)
    {
        if (state.FarmDay >= Day(now) || state.FarmDay == 0 && state.PlayPoint != 0)
            return state.PlayPoint;
        return 60 + Effects(state, catalog).MorePoints;
    }

    public const uint TutorialNpc = 400001302;
    public const byte SeedStep = 53;
    public const byte PreviousStep = 40;

    public static Client110FarmResult? Plan(LocalAccountSnapshot account, LocalAssetsSnapshot assets,
        Client110DungeonAndLifeState state, SessionCommand request, Client110FarmCatalogSnapshot catalog, long now)
    {
        if (account.Phase != LocalEntryPhase.TownReady || account.Selected is not { Town: 136, Area: 0 } hero
            || !hero.Gameplay.Initialized || hero.Gameplay.Progression.Hp == 0 || now <= 0 || now > int.MaxValue
            || state.Buildings.IsDefaultOrEmpty)
            return null;
        LocalAssetsRules.Validate(assets, account);
        if (request is LocalDungeonAndLifeTutorialCommand { TutorialId: TutorialNpc, Step: SeedStep })
        {
            // The lesson ends only after placing the farm and its first field. Its ID
            // is the NPC's cumulative save step, not the script's reward number.
            if (hero.Gameplay.DungeonAndLifeTutorials?.GetValueOrDefault(TutorialNpc) != PreviousStep
                || !state.Buildings.Any(b => b.BuildingId == 2 && b.IsStored == 0)
                || state.Buildings.Count(b => b.BuildingId == 20 && b.IsStored == 0) != 1)
                return null;
            var profile = LocalClientPreferences.MarkDungeonAndLifeTutorial(hero.Gameplay, TutorialNpc, SeedStep);
            var updated = state.TutorialSeedGranted ? assets : TryGrant(account, assets, catalog.TutorialBag, 1, now);
            return updated is null ? null : new(state with { TutorialSeedGranted = true }, updated, hero with { Gameplay = profile });
        }
        if (request is not Client110FarmCommand command || !IsField(command.FieldId)
            || state.Buildings.Count(x => x.BuildingId == command.FieldId && x.IsStored == 0) != 1
            || !catalog.Seeds.TryGetValue(command.SeedId, out var seed))
            return null;
        var crops = state.Crops.IsDefault ? ImmutableArray<Client110FarmCrop>.Empty : state.Crops;
        if (crops.Select(x => x.FieldId).Distinct().Count() != crops.Length) return null;
        var previous = crops.FirstOrDefault(c => c.FieldId == command.FieldId);
        uint points = AvailablePoints(state, catalog, now);
        var nextAssets = assets;
        if (command.Action == 1)
        {
            if (previous is not null || points < seed.PlayPoints
                || !catalog.FieldLevels.TryGetValue(command.FieldId, out var need)
                || !state.Buildings.Any(b => b.BuildingId == 2 && b.IsStored == 0 && b.Level >= need))
                return null;
            var template = catalog.Items[seed.SeedId];
            var source = LocalItemRules.All(assets).Where(x => x.Location == 0 && x.Template.TemplateId == seed.SeedId
                && LocalItemRules.SameBoxSourceTemplate(x.Template, template)
                && LocalItemQuickSlots.OpenInventory(x, assets) && LocalItemRules.OrdinaryUsable(x)
                && !x.Attributes.Locked && !LocalFixedExpirationPolicy.IsExpired(x, now))
                .OrderBy(x => x.Slot).FirstOrDefault();
            if (source is null || hero.Level < template.MinimumLevel || !LocalItemRules.PermitsJob(template.UsableJobs, hero.Job))
                return null;
            uint reduction = (uint)MathF.Ceiling(Effects(state, catalog).Faster * .01f * seed.Seconds);
            long ready = now + seed.Seconds - reduction;
            if (ready <= now || ready > int.MaxValue) return null;
            nextAssets = LocalAssetMutations.PlanChange(account, assets, [new(source.InstanceId, 1, source)], [], new());
            points -= seed.PlayPoints;
            crops = crops.Add(new(command.FieldId, seed.SeedId, (uint)ready));
        }
        else
        {
            if (previous is null || previous.SeedId != seed.SeedId || previous.ReadyAt == 0) return null;
            if (command.Action == 3 && now >= previous.ReadyAt)
            {
                nextAssets = TryGrant(account, assets, catalog.Items[seed.ProductId], seed.Yield, now);
                if (nextAssets is null) return null;
            }
            else if (command.Action != 2 || now >= previous.ReadyAt) return null;
            crops = crops.Remove(previous);
        }
        return new(state with { FarmDay = Day(now), PlayPoint = points, Crops = crops }, nextAssets, hero);
    }

    private static LocalAssetsSnapshot? TryGrant(LocalAccountSnapshot account, LocalAssetsSnapshot assets,
        LocalItemTemplate template, uint count, long now)
    {
        var reward = LocalGiftBoxRules.Grant(template, count, DateTimeOffset.FromUnixTimeSeconds(now));
        try { return LocalAssetMutations.PlanGrant(account, assets, [reward]); }
        catch (InvalidDataException ex) when (ex.Message == LocalAssetMutations.DestinationFullReason) { return null; }
    }
}

public sealed record Client110FarmOutcome(string Status, LocalAccountSnapshot? Account = null, LocalAssetsSnapshot? Assets = null,
    Client110DungeonAndLifeState? Farm = null) : IModuleOutcome
{
    public ImmutableArray<IModuleState> StateChanges => Account is not null && Assets is not null ? [Account, Assets] : [];
}

public sealed class Client110FarmExecutor(IClient110FarmStore store, Client110FarmCatalogSnapshot catalog,
    ICommandExecutor inner, TimeProvider clock) : ICommandExecutor
{
    public async ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
    {
        bool lesson = command is LocalDungeonAndLifeTutorialCommand
            { TutorialId: Client110FarmRules.TutorialNpc, Step: Client110FarmRules.SeedStep };
        if (!lesson && command is not Client110FarmCommand) return await inner.ExecuteAsync(command, context, token);
        var account = context.Snapshot.Get<LocalAccountSnapshot>() ?? LocalAccountSnapshot.Empty(context.SessionId);
        var assets = context.Snapshot.Get<LocalAssetsSnapshot>();
        CommandEffect Reject(string reason) => new("Client110Farm", lesson
            ? new LocalGameplayOutcome(reason == "LeaseLost" ? LocalGameplayStatus.LeaseLost : LocalGameplayStatus.Rejected,
                account, assets, Reason: reason)
            : new Client110FarmOutcome(reason));
        if (!LocalEntryRules.Owns(account, context.SessionId)) return Reject("LeaseLost");
        if (lesson && account.Selected?.Gameplay.DungeonAndLifeTutorials?.GetValueOrDefault(Client110FarmRules.TutorialNpc)
            >= Client110FarmRules.SeedStep)
            return new("Client110Farm", new LocalGameplayOutcome(LocalGameplayStatus.Unchanged, account, assets));
        if (assets is null || LocalChannelTownScene.RequiresScene(context)
            || !LocalAssetsRules.CanMove(account, context.Snapshot.Get<LocalDungeonState>(), context.Snapshot.Get<LocalTownRecovery>()))
            return Reject("Unavailable");
        try
        {
            var prepared = await store.PrepareFarmAsync(account, assets, command, catalog, clock.GetUtcNow().ToUnixTimeSeconds(), token);
            if (prepared is not { } farm) return Reject("Rejected");
            var write = farm.Write;
            try
            {
                LocalPreparedGameplayProof.Validate(write, account, assets, farm.Result.Character, farm.Result.Assets);
                var success = new CommandEffect("Client110Farm", lesson
                    ? new LocalGameplayOutcome(LocalGameplayStatus.ClientPreferenceSaved, write.ProposedAccount, write.ProposedAssets, Apply: true)
                    : new Client110FarmOutcome("Committed", write.ProposedAccount, write.ProposedAssets, farm.Result.Next));
                return new("Client110Farm", Prepared: new LocalDungeonPreparedEffect(write, success, Reject("RolledBack")));
            }
            catch { write.Dispose(); throw; }
        }
        catch (LocalEntryLeaseException) { return Reject("LeaseLost"); }
        catch (LocalEntryPersistenceException ex) { return Reject(ex.Phase); }
    }
}
