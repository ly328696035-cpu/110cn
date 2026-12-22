using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalDungeonCatalog
{
    private const string LevelAccelerationPath = "etc/levelacceleration/levelacceleration.etc";

    private sealed record LevelAccelerationDungeon(LocalDungeonDefinition Definition,
        ImmutableHashSet<int> Gates, ImmutableHashSet<byte> Levels)
    {
        public bool Eligible(int gate, LocalCharacter character) =>
            character.Client110LevelAcceleration && character.Gameplay.Initialized &&
            Gates.Contains(gate) && Levels.Contains(character.Level);
    }

    private static bool IsLevelAccelerationScript(string text) =>
        Section(text, "dungeon mode script", optional: true).Trim() == "`level acc`";

    private static ushort LevelAccelerationEntryCost(string text)
    {
        const string tag = "use fatigue only start dungeon";
        if (!ushort.TryParse(Section(text, tag).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var cost)
            || cost == 0 || Matches(text, @"^\[use fatigue only start dungeon\]").Count() != 1)
            throw new InvalidDataException("Invalid level acceleration dungeon entry cost");
        return cost;
    }

    // 9561→9562 的尾字段为 0，其余为 2。实际入场难度始终取目标副本定义。
    internal static uint ReadLevelAccelerationNextDungeon(uint source, string script)
    {
        int tags = Matches(script, @"^\[/?(?:linked dungeon|next)\]").Count();
        if (tags == 0) return 0;
        var link = Match(script,
            @"^\[linked dungeon\]\s+\[next\]\s+([0-9]+)\s+0\s+[02]\s+\[/next\]\s+\[/linked dungeon\][ \t]*\r?$");
        if (tags != 4 || !link.Success
            || !uint.TryParse(link.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var next)
            || next is 0 or > int.MaxValue || next == source)
            throw new InvalidDataException($"Invalid level acceleration dungeon link from {source}");
        return next;
    }

    // 同级可有多张图。转职、一觉和二觉的零经验专用图不在该等级表内。
    internal static ImmutableDictionary<uint, (ImmutableHashSet<byte> Levels, uint Experience)> ReadLevelAccelerationStages(string text)
    {
        if (Scalar(text, "accel version", -1) != 1 || Scalar(text, "max level limit", -1) != 110)
            throw new InvalidDataException("Unsupported 110CN level acceleration table");
        static IEnumerable<(uint Key, uint Value)> Pairs(string source, string tag)
        {
            string[] fields = Block(source, tag).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || fields.Length % 2 != 0)
                throw new InvalidDataException($"Incomplete level acceleration [{tag}] table");
            for (int i = 0; i < fields.Length; i += 2)
            {
                if (!uint.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out var key)
                    || !uint.TryParse(fields[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    throw new InvalidDataException($"Invalid level acceleration [{tag}] row");
                yield return (key, value);
            }
        }

        var rewards = new Dictionary<uint, uint>();
        foreach (var (id, xp) in Pairs(text, "dungeon clear exp"))
            if (id is 0 or > int.MaxValue || !rewards.TryAdd(id, xp))
                throw new InvalidDataException($"Invalid level acceleration experience for {id}");

        var levels = new Dictionary<uint, HashSet<byte>>();
        foreach (var (level, id) in Pairs(text, "dungeon list by level"))
        {
            if (level is 0 or >= 110 || rewards.GetValueOrDefault(id) == 0)
                throw new InvalidDataException($"Invalid level acceleration stage {level}/{id}");
            if (!levels.TryGetValue(id, out var group))
                levels.Add(id, group = []);
            if (!group.Add((byte)level))
                throw new InvalidDataException($"Duplicate level acceleration stage {level}/{id}");
        }
        return levels.ToImmutableDictionary(row => row.Key, row => (row.Value.ToImmutableHashSet(), rewards[row.Key]));
    }

    private ImmutableDictionary<uint, LevelAccelerationDungeon> PrepareLevelAcceleration(ResourceIndex worlds,
        ResourceIndex dungeons, ResourceIndex maps, ResourceIndex monsters, ResourceIndex? aics,
        LocalMonsterObjectTypes objectTypes, int budget)
    {
        string text;
        try { text = resources.ReadText(LevelAccelerationPath, budget); }
        catch (FileNotFoundException) { return ImmutableDictionary<uint, LevelAccelerationDungeon>.Empty; }
        var stages = ReadLevelAccelerationStages(text);
        aics ??= resources.ReadIndex("aicharacter", resources.BudgetPolicy.MaxListBytes);
        string configHash = resources.ReadRawSha256Cached(LevelAccelerationPath);
        var entrances = new Dictionary<uint, HashSet<int>>();
        foreach (var (gate, path) in worlds.Entries)
        {
            string world = resources.ReadText(path, budget);
            foreach (var extra in Matches(world, @"^\[extra map\]\s*`level acc`\s*(.*?)^\[/extra map\]"))
            foreach (var row in ParseSelectorBody(Block(extra.Groups[1].Value, "dungeon"), isClient110: true))
            {
                if (row.Quest != -1 || !stages.ContainsKey(row.Dungeon))
                    continue;
                if (!entrances.TryGetValue(row.Dungeon, out var gates))
                    entrances.Add(row.Dungeon, gates = []);
                gates.Add(checked((int)gate));
            }
        }

        var result = ImmutableDictionary.CreateBuilder<uint, LevelAccelerationDungeon>();
        foreach (var (id, stage) in stages)
        {
            if (!entrances.TryGetValue(id, out var gates) || !dungeons.Entries.TryGetValue(id, out var path))
                throw new InvalidDataException($"Missing level acceleration dungeon or entrance {id}");
            string script = resources.ReadText(path, budget);
            if (!IsLevelAccelerationScript(script) || !Match(script, @"^\[disable clear gold reward\]").Success
                || Matches(script, @"^\[maze info\]").Count() != 1)
                throw new InvalidDataException($"Invalid level acceleration dungeon script {id}");

            var parsed = ParseDefinition(id, script,
                map => maps.Entries.TryGetValue(map, out var mapPath) ? resources.ReadDungeonMapText(mapPath, budget)
                    : throw new InvalidDataException($"Missing level acceleration map {map}"),
                code => monsters.Entries.ContainsKey(code), mazeIndex: 0, mainline: true,
                knownAic: code => aics.Entries.ContainsKey(code),
                objectTypes: objectTypes.Lookup, optionalRank: true, isClient110: true);
            if (parsed is not { Difficulty: 2, DisableClearReward: true, EntryFatigueCost: > 0, RoomFatigueCost: 0 }
                || !parsed.QuestConnections.IsEmpty || parsed.MinimumLevel != stage.Levels.Min())
                throw new InvalidDataException($"Invalid level acceleration dungeon conditions {id}");
            LocalMainlineDungeonCatalog.RequireReachable(parsed);

            // 连战仅限同一入口的已登记活动图。觉醒专用图和跨城镇入口仍走各自流程。
            uint next = ReadLevelAccelerationNextDungeon(id, script);
            if (!entrances.TryGetValue(next, out var nextGates) || !gates.Overlaps(nextGates))
                next = 0;

            // 活动专用通关经验只授予一次。不复用普通副本翻牌、地面掉落或怪物经验。
            var definition = parsed with
            {
                Client110LevelAccelerationExperience = stage.Experience,
                Client110LevelAccelerationNextDungeon = next,
                ResourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"LevelAcceleration/v1/{parsed.ResourceHash}/{configHash}"))),
                SelectableDifficulties = [],
                DisableExperience = true,
                UsesOrdinaryRewards = false,
                UsesOrdinaryMonsterDrops = false
            };
            result.Add(id, new(definition, gates.ToImmutableHashSet(), stage.Levels));
        }
        return result.ToImmutable();
    }
}
