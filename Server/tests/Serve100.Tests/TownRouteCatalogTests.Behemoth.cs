using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class TownRouteCatalogTests
{
    private static Task BehemothEntrance()
    {
        static LocalTownRoutes Catalog(string links, bool client110 = true, int gate = 4)
        {
            var f = new CatalogFixture();
            f.Add(40, 1, "port", Ordinary(links), Permission("[need level]\n15\n" + Quests("need quest", 3156)));
            f.Add(40, 4, "behemoth", Ordinary("2 205 90 220 40 1"),
                Permission("[need level]\n21\n" + Quests("need quest", 3195)), "`[dungeon gate]` " + gate);
            var catalog = LocalTownRoutes.ParseCatalog(f.Towns, f.Maps, isClient110: client110);
            catalog.RelaxedClient110QuestGates = true;
            return catalog;
        }
        // 与实际资源不同的矩形，确认按本阶段地图读取入口。
        const string source = "700 100 60 120 40 4";
        var character = Character(26, 3156, 3160) with { Town = 40, Area = 1 };
        var approach = new LocalTownPoint(40, 1, 730, 128, 5);
        var destination = new LocalTownPoint(40, 4, 130, 315, 5);
        var routes = Catalog(source);
        Check.Equal(destination, routes.ResolveClient110BehemothEntrance(character, approach)!);
        Check.True(routes.ResolveClient110BehemothEntrance(character, approach with { X = 2022, Y = 342 }) is null);
        Check.True(Catalog(source, false).ResolveClient110BehemothEntrance(character, approach) is null);
        Check.True(Catalog(source, gate: 185).ResolveClient110BehemothEntrance(character, approach) is null);
        Check.True(Catalog("700 100 0 0 40 4").ResolveClient110BehemothEntrance(character, approach) is null);
        Check.True(Catalog(source + "\n710 100 60 120 40 4").ResolveClient110BehemothEntrance(character, approach) is null);
        Check.True(Catalog("700 100 60 120 40 3").ResolveClient110BehemothEntrance(character, approach) is null);
        routes.RelaxedClient110QuestGates = false;
        Check.True(routes.ResolveClient110BehemothEntrance(character, approach) is null);
        return Task.CompletedTask;
    }

    private static Task BehemothEntranceResources(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        ILocalTownRoutes routes = new Client110NightmareTownRoutes(new LocalFateTownRoutes(towns, new LocalFateCatalog(provider)), true);
        var actor = Character(26, 3156, 3160) with { Town = 40, Area = 1, X = 2022, Y = 342 };
        var point = LocalTownRules.Point(actor);
        var target = new LocalTownPoint(40, 4, 130, 315, 5);
        Check.True(routes.DungeonGate(40, 4) == 4 && routes.AllowsTransition(actor, point, target));
        foreach (byte level in new byte[] { 25, 26, 27, 28, 29 })
            Check.Equal(target, routes.ResolveClient110BehemothEntrance(actor with { Level = level }, point)!);
        foreach (var wrong in new[] { actor with { Level = 24 }, actor with { Level = 30 }, actor with { Area = 7 },
            actor with { Town = 38 }, Character(26, 3156, 3160, 3195) with { Town = 40, Area = 1 } })
            Check.True(routes.ResolveClient110BehemothEntrance(wrong, point) is null);
        foreach (var away in new[] { point with { X = 1935 }, point with { X = 2027 }, point with { Y = 166 },
            point with { Y = 368 }, point with { Area = 4 }, point with { Town = 38 }, point with { Direction = 8 } })
            Check.True(routes.ResolveClient110BehemothEntrance(actor, away) is null);
        var quests = actor.Gameplay.Quests;
        var active = actor with { Gameplay = actor.Gameplay with
            { Quests = quests with { Active = quests.Active.Add(3195, new("test", [1], [], null)) } } };
        Check.True(routes.ResolveClient110BehemothEntrance(active, point) is null);
        Check.True(routes.ResolveClient110BehemothEntrance(actor, target) is null);
        towns.RelaxedClient110QuestGates = false;
        Check.True(routes.ResolveClient110BehemothEntrance(actor, point) is null);
        return Task.CompletedTask;
    }
}
