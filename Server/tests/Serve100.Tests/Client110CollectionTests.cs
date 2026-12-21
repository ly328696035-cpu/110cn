using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Rules = Serve100.Game.Client110MonsterCollectionRules;

namespace Serve100.Tests;

internal static partial class Client110CollectionTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN B734 区域指定的奖励表缺失时不借用其他奖励", () => RewardTable(true));
        yield return ("110CN B734 未指定奖励编号沿用区域表", () => RewardTable(false));
        yield return ("110CN B733 升星复核旧库存碎片的当前归属", () => Upgrade(true));
        yield return ("110CN B733 本怪物足量碎片正常升星", () => Upgrade(false));
        yield return ("110CN B732 掉落和道具不向缺失的怪物条目记账", () => Grant(true));
        yield return ("110CN B732 正常掉落按容量记录溢出", () => Grant(false));
        yield return ("110CN B731 区域星数按不同怪物计入", () => Stars(true));
        yield return ("110CN B731 不同怪物各自计星", () => Stars(false));
        yield return ("110CN B730 精炼表含未知结果时保留其概率边界", () => Booster(true));
        yield return ("110CN B730 完整奖池保留失败权重", () => Booster(false));
        yield return ("110CN B729 精炼奖池未载入时禁止默认成功", () => RefineWeights(true));
        yield return ("110CN B729 有效失败权重按比例返还", () => RefineWeights(false));
        yield return ("110CN B728 精炼命中缺失的高阶碎片时不降档交付", () => RefineTarget(true));
        yield return ("110CN B728 普通精炼命中已定义的二阶碎片", () => RefineTarget(false));
        yield return ("110CN B727 精炼前预留全部可能产出的容量", () => RefineCapacity(true));
        yield return ("110CN B727 两次精炼完整到账", () => RefineCapacity(false));
        yield return ("110CN B726 批量分解不再扣全额却只给部分碎片", () => Decompose(true));
        yield return ("110CN B726 两份分解恰好装满", () => Decompose(false));
    }

    private const int Limit = Client110MonsterCollectionCatalog.MaxPieceQuantity;

    private static Client110MonsterCollectionCatalog Catalog()
    {
        var one = new Client110MonsterDefinition(1, 1, 0, [new(0, 1, 10), new(1, 2, 10), new(2, 0, 0)], [], []);
        var basic = new Client110MonsterPieceDefinition(1, 1, 1, [10329653], 10330664, 31, 32, 33, 34, 50, 2, 0, 0, [new(1, 100)]);
        var higher = basic with { No = 2, Grade = 2, DecomposeCost = 1, DecomposeReturnRate = 100 };
        return Client110MonsterCollectionCatalog.Empty with
        {
            Monsters = ImmutableDictionary<int, Client110MonsterDefinition>.Empty.Add(1, one),
            Pieces = new[] { basic, higher }.ToImmutableDictionary(p => p.No),
            PiecesByCollection = ImmutableDictionary<int, ImmutableArray<Client110MonsterPieceDefinition>>.Empty.Add(1, [basic, higher]),
            StackableToPieceNo = ImmutableDictionary<uint, int>.Empty.Add(10329653, 1)
        };
    }

    private static Client110MonsterCollectionState Stock(int low, int high, int grade = 0)
        => new() { Monsters = ImmutableSortedDictionary<int, Client110MonsterCollectionProgress>.Empty.Add(1,
            new(grade, ImmutableSortedDictionary<int, int>.Empty.Add(1, low).Add(2, high))) };

    private static Task Decompose(bool shortByOne)
    {
        var state = Stock(Limit - (shortByOne ? 1 : 2), 2);
        if (shortByOne)
            Check.Throws<LocalMonsterCollectionRefusal>(() => Rules.ApplyConversion(Catalog(), state, 2, 1, 2, 2));
        else
        {
            var result = Rules.ApplyConversion(Catalog(), state, 2, 1, 2, 2);
            Check.Equal(0, result.Next.GetMonster(1).Pieces[2]);
            Check.Equal(Limit, result.Next.GetMonster(1).Pieces[1]);
            Check.Equal(2, result.Deltas.Single().DeltaCount);
        }
        return Task.CompletedTask;
    }

    private static Task RefineCapacity(bool full)
    {
        int draws = 0;
        var state = Stock(4, Limit - (full ? 1 : 2));
        if (full)
        {
            Check.Throws<LocalMonsterCollectionRefusal>(() => Rules.ApplyConversion(Catalog(), state, 1, 1, 1, 2, _ => draws++));
            Check.Equal(0, draws);
        }
        else
        {
            var result = Rules.ApplyConversion(Catalog(), state, 1, 1, 1, 2, _ => draws++);
            Check.Equal(2, draws);
            Check.Equal(Limit, result.Next.GetMonster(1).Pieces[2]);
            Check.Equal(2, result.Deltas.Single().DeltaCount);
        }
        return Task.CompletedTask;
    }

    private static Task RefineTarget(bool missing)
    {
        var catalog = Catalog();
        var source = catalog.Pieces[1] with { RefineWeights = [new(2, 80), new(1, 20)] };
        catalog = catalog with { Pieces = catalog.Pieces.SetItem(1, source) };
        if (missing)
            Check.Throws<LocalMonsterCollectionRefusal>(() => Rules.ApplyConversion(catalog, Stock(2, 0), 1, 1, 1, 1, _ => 0));
        else
            Check.Equal(2, Rules.ApplyConversion(catalog, Stock(2, 0), 1, 1, 1, 1, _ => 90).Deltas.Single().PieceNo);
        return Task.CompletedTask;
    }

    private static Task RefineWeights(bool unavailable)
    {
        var catalog = Catalog();
        var source = catalog.Pieces[1] with { RefineWeights = unavailable ? [] : [new(0, 100)] };
        catalog = catalog with { Pieces = catalog.Pieces.SetItem(1, source) };
        if (unavailable)
            Check.Throws<LocalMonsterCollectionRefusal>(() => Rules.ApplyConversion(catalog, Stock(2, 0), 1, 1, 1, 1));
        else
            Check.Equal(1, Rules.ApplyConversion(catalog, Stock(2, 0), 1, 1, 1, 1).ReturnedCount);
        return Task.CompletedTask;
    }

    private static Task Booster(bool unknown)
    {
        const string pieces = """
            [piece][no] 1 [grades] 1 [collection no] 1
            [refine][reward item index] 10 11 12 13 14
            [cost] 2 [/refine][/piece]
            """;
        var catalog = Client110MonsterCollectionResources.Parse("", pieces, "", "", "",
            _ => $"[booster info][etc] 1 12 10 1 {(unknown ? 99 : 11)} 90 1 [/etc][/booster info]");
        var weights = catalog.Pieces[1].RefineWeights;
        if (unknown)
            Check.True(weights.IsEmpty);
        else
        {
            Check.Equal(100, weights.Sum(row => row.Weight));
            Check.Equal(0, Rules.RollRefineDelta(catalog.Pieces[1], _ => 50));
        }
        return Task.CompletedTask;
    }

    private static Task Stars(bool repeated)
    {
        var group = new Client110MonsterGroupDefinition(1, 1, repeated ? [1, 1] : [1, 2], [new(1, 2, 10333179, 4)]);
        var catalog = Catalog() with { Groups = ImmutableDictionary<int, Client110MonsterGroupDefinition>.Empty.Add(1, group) };
        var state = Stock(0, 0, 1);
        state = state with { Monsters = state.Monsters.Add(2, state.GetMonster(1)) };
        if (repeated)
            Check.Throws<LocalMonsterCollectionRefusal>(() => Rules.ApplyGroupReward(catalog, state, 1, 1));
        else
            Check.Equal(4u, Rules.ApplyGroupReward(catalog, state, 1, 1).Step.Count);
        return Task.CompletedTask;
    }

    private static Task Grant(bool orphan)
    {
        var catalog = Catalog();
        if (orphan)
            Check.Throws<LocalMonsterCollectionRefusal>(() =>
                Rules.ApplyGrantPiece(catalog with { Monsters = catalog.Monsters.Clear() }, Stock(0, 0), 1, 1));
        else
        {
            var grant = Rules.ApplyGrantPiece(catalog, Stock(Limit - 1, 0), 1, 3);
            Check.Equal(1, grant.Added);
            Check.Equal(2, grant.Overflow);
        }
        return Task.CompletedTask;
    }

    private static Task Upgrade(bool moved)
    {
        var catalog = Catalog();
        var state = Stock(10, 0);
        if (moved)
        {
            var other = catalog.Pieces[1] with { CollectionNo = 2 };
            Check.Throws<LocalMonsterCollectionRefusal>(() =>
                Rules.ApplyUpgrade(catalog with { Pieces = catalog.Pieces.SetItem(1, other) }, state, 1));
        }
        else
        {
            var progress = Rules.ApplyUpgrade(catalog, state, 1).GetMonster(1);
            Check.Equal(1, progress.Grade);
            Check.Equal(0, progress.Pieces[1]);
        }
        return Task.CompletedTask;
    }

    private static Task RewardTable(bool missing)
    {
        string group = $"[group][no] 1 [collection no] 1 [/collection no] {(missing ? "[reward no] 20" : "")} [/group]";
        var catalog = Client110MonsterCollectionResources.Parse("", "", group,
            "[reward][group no] 1 [values] 2 10333179 4 [/values][/reward]", "");
        if (missing)
            Check.True(catalog.Groups[1].Rewards.IsEmpty);
        else
            Check.Equal(10333179u, catalog.Groups[1].Rewards.Single().ItemId);
        return Task.CompletedTask;
    }
}
