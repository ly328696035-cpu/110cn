using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class TownRouteCatalogTests
{
    private static Task AlfheimEntrance()
    {
        static LocalTownRoutes Catalog(bool client110 = true, string road = "500 310 80 20 41 3",
            string lane = "504 250 70 70", ushort quest = 3223, bool duplicate = false)
        {
            var f = new CatalogFixture();
            string link = road + "\n" + Quests("quest condition", 3223);
            f.Add(39, 0, "market", Ordinary(link + (duplicate ? link : ""), "20 30 80 25 38 1")
                + "[virtual movable area]\n20 100 1000 180\n" + lane + "\n"
                + Quests("quest condition", quest) + "[/virtual movable area]\n");
            f.Add(41, 3, "north", Ordinary("272 25 80 30 39 0"),
                Permission("[need level]\n29\n" + Quests("need quest", 3226)));
            var catalog = LocalTownRoutes.ParseCatalog(f.Towns, f.Maps, isClient110: client110);
            catalog.RelaxedClient110QuestGates = true;
            return catalog;
        }
        var actor = Character(30) with { Town = 39, Area = 0 };
        var edge = Point(39, 0, 525, 279);
        var door = Point(39, 0, 525, 319);
        var landing = Point(41, 3, 312, 90);
        var routes = Catalog();
        Check.Equal(landing, routes.ResolveClient110AlfheimEntrance(actor, edge)!);
        Check.Equal(landing, routes.ResolveClient110AlfheimEntrance(actor, door)!);
        foreach (var invalid in new[] { Catalog(false), Catalog(duplicate: true), Catalog(quest: 3192),
            Catalog(road: "500 310 80 20 41 0"), Catalog(road: "500 310 0 0 41 3"),
            Catalog(lane: "504 250 70 40"), Catalog(lane: "604 250 70 70") })
            Check.True(invalid.ResolveClient110AlfheimEntrance(actor, edge) is null);
        routes.RelaxedClient110QuestGates = false;
        Check.True(routes.ResolveClient110AlfheimEntrance(actor, edge) is null);
        return Task.CompletedTask;
    }

    private static Task AlfheimEntranceResources(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        ILocalTownRoutes routes = new Client110NightmareTownRoutes(new LocalFateTownRoutes(towns, new LocalFateCatalog(provider)), true);
        var actor = Character(30, 3156, 3160) with { Town = 39, Area = 0, X = 1263, Y = 455 };
        var edge = LocalTownRules.Point(actor);
        var landing = Point(41, 3, 312, 90);
        foreach (var role in new[] { actor, Character(37, 3156, 3160, 6352) with { Town = 39, Area = 0 } })
        {
            foreach (var valid in new[] { edge, Point(39, 0, 1225, 454), Point(39, 0, 1317, 456),
                Point(39, 0, 1223, 483), Point(39, 0, 1322, 501) })
                Check.Equal(landing, routes.ResolveClient110AlfheimEntrance(role, valid)!);
            foreach (var away in new[] { edge with { X = 1224 }, edge with { X = 1318 }, edge with { Y = 453 },
                edge with { Y = 457 }, edge with { Y = 482 }, edge with { Y = 502 }, Point(39, 0, 1222, 483),
                Point(39, 0, 1323, 501), edge with { Direction = 8 }, edge with { Town = 40 }, edge with { Area = 1 } })
                Check.True(routes.ResolveClient110AlfheimEntrance(role, away) is null);
        }
        foreach (var wrong in new[] { actor with { Level = 29 }, actor with { Level = 38 }, actor with { Area = 1 },
            actor with { Town = 40 }, Character(30, 3156, 3223) with { Town = 39, Area = 0 } })
            Check.True(routes.ResolveClient110AlfheimEntrance(wrong, edge) is null);
        foreach (ushort quest in new ushort[] { 3223, 3226 })
        {
            var quests = actor.Gameplay.Quests;
            var active = actor with { Gameplay = actor.Gameplay with
                { Quests = quests with { Active = quests.Active.Add(quest, new("test", [1], [], null)) } } };
            Check.True(routes.ResolveClient110AlfheimEntrance(active, edge) is null);
        }
        foreach (var (from, to) in new[] { (Point(41, 3, 801, 346), Point(41, 0, 145, 162)),
            (Point(41, 0, 1065, 242), Point(41, 1, 140, 245)), (Point(41, 1, 1070, 220), Point(41, 2, 130, 220)) })
            Check.True(routes.AllowsTransition(actor with { Town = from.Town, Area = from.Area, X = from.X, Y = from.Y }, from, to));
        Check.True(routes.DungeonGate(41, 2) == 11);
        towns.RelaxedClient110QuestGates = false;
        Check.True(routes.ResolveClient110AlfheimEntrance(actor, edge) is null);
        return Task.CompletedTask;
    }
}
