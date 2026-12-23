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
            Gates.Contains(gate) && (Definition.Client110AccelerationAwakening is 0 or 3
                ? Levels.Contains(character.Level)
                : Client110AccelerationAwakening.Eligible(character, Definition.Client110AccelerationAwakening));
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
        // The two advancement maps have zero clear EXP and no ordinary level row.
        // Check both the dedicated entry and the special-type table. The DGN's
        // minimum level (51 for the first awakening) takes precedence over the UI's 50.
        var awakenings = ReadAccelerationAwakenings(text);
        foreach (var (id, awakening) in awakenings)
            stages = stages.Add(id, (ImmutableHashSet.Create(awakening.Level), 0u));
        aics ??= resources.ReadIndex("aicharacter", resources.BudgetPolicy.MaxListBytes);
        string configHash = resources.ReadRawSha256Cached(LevelAccelerationPath);
        var entrances = new Dictionary<uint, HashSet<int>>();
        foreach (var (gate, path) in worlds.Entries)
        {
            string world = resources.ReadText(path, budget);
            foreach (var extra in Matches(world, @"^\[extra map\]\s*`level acc`\s*(.*?)^\[/extra map\]"))
            foreach (var row in ParseSelectorBody(Block(extra.Groups[1].Value, "dungeon"), isClient110: true))
            {
                if (row.Quest != -1 || !stages.ContainsKey(row.Dungeon)
                    || awakenings.TryGetValue(row.Dungeon, out var special) && gate != special.Gate)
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
            bool awakening = awakenings.TryGetValue(id, out var special);
            if (!IsLevelAccelerationScript(script) || !Match(script, @"^\[disable clear gold reward\]").Success
                || !awakening && Matches(script, @"^\[maze info\]").Count() != 1)
                throw new InvalidDataException($"Invalid level acceleration dungeon script {id}");

            var parsed = ParseDefinition(id, script,
                map => maps.Entries.TryGetValue(map, out var mapPath) ? resources.ReadDungeonMapText(mapPath, budget)
                    : throw new InvalidDataException($"Missing level acceleration map {map}"),
                code => monsters.Entries.ContainsKey(code), mazeIndex: 0, mainline: true,
                knownAic: code => aics.Entries.ContainsKey(code),
                objectTypes: objectTypes.Lookup, optionalRank: true, isClient110: true);
            if (parsed is not { Difficulty: 2, DisableClearReward: true, RoomFatigueCost: 0 }
                || (awakening ? parsed is not { EntryFatigueCost: 0, DisableDrops: true, DisableExperience: true,
                    MaximumPartyMembers: 1 } || Scalar(script, "enter without fatigue", 0) != 1 : parsed.EntryFatigueCost == 0)
                || !parsed.QuestConnections.IsEmpty || parsed.MinimumLevel != stage.Levels.Min())
                throw new InvalidDataException($"Invalid level acceleration dungeon conditions {id}");
            if (awakening)
                parsed = PrepareAccelerationAwakening(parsed, special.Stage, maps, monsters, objectTypes, budget);
            if (id == 100003275)
            {
                // The third awakening is also the regular, paid level-99 stage. Its PVF kind is 6.
                var kinds = Numbers(Block(text, "special dungeon info"));
                if (Numbers(Section(text, "third awakening dungeon")) is not [100003275, 99]
                    || kinds.Length % 2 != 0 || !kinds.Chunk(2).Where(pair => pair[0] == id).Select(pair => pair[1]).SequenceEqual([6L])
                    || !string.IsNullOrWhiteSpace(Block(text, "third awakening dungeon need item"))
                    || !gates.SetEquals([100]) || !stage.Levels.SetEquals([99]) || stage.Experience != 433698606
                    || parsed is not { EntryFatigueCost: 2, MaximumPartyMembers: 1, Start.MapId: 100008312 }
                    || !parsed.Rooms.Any(room => Client110AccelerationAwakening.MemoryLayer(parsed, room)))
                    throw new InvalidDataException("Unexpected level acceleration memory coffin configuration");
                parsed = parsed with { Client110AccelerationAwakening = 3 };
            }
            LocalMainlineDungeonCatalog.RequireReachable(parsed);

            // 连战仅限同一入口的已登记活动图。两张觉醒专用图还须匹配其指定的前置关卡。
            uint next = ReadLevelAccelerationNextDungeon(id, script);
            if (awakenings.TryGetValue(next, out var target) && target.Source != id)
                throw new InvalidDataException($"Unexpected awakening link from {id}");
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

    private static Dictionary<uint, (byte Stage, byte Level, int Gate, uint Source)> ReadAccelerationAwakenings(string text)
    {
        var result = new Dictionary<uint, (byte Stage, byte Level, int Gate, uint Source)>();
        long[] kinds = Numbers(Block(text, "special dungeon info", optional: true));
        long[] rewards = Numbers(Block(text, "dungeon clear exp"));
        void Register(string tag, uint id, byte stage, byte threshold, byte level, int gate, uint source)
        {
            string entry = Section(text, tag, optional: true);
            if (entry.Length == 0) return;
            if (Numbers(entry) is not [var dungeon, var unlock] || dungeon != id || unlock != threshold
                || kinds.Length % 2 != 0 || kinds.Chunk(2).Count(row => row[0] == id) != 1
                || !kinds.Chunk(2).Any(row => row[0] == id && row[1] == stage)
                || !rewards.Chunk(2).Any(row => row[0] == id && row[1] == 0)
                || Matches(text, @"^\[" + tag + @" need item\]\s*(.*?)^\[/" + tag + @" need item\]")
                    .Any(block => !string.IsNullOrWhiteSpace(block.Groups[1].Value)))
                throw new InvalidDataException($"Invalid acceleration awakening configuration for {id}");
            result.Add(id, (stage, level, gate, source));
        }
        Register("first awakening dungeon", 9582, 1, 50, 51, 7, 9563);
        Register("second awakening dungeon", 9583, 2, 75, 75, 17, 9554);
        return result;
    }

    private LocalDungeonDefinition PrepareAccelerationAwakening(LocalDungeonDefinition definition, byte stage,
        ResourceIndex maps, ResourceIndex monsters, LocalMonsterObjectTypes objectTypes, int budget)
    {
        var boss = definition.Rooms.Single(room => room.X == definition.BossX && room.Y == definition.BossY);
        definition = definition with { Client110AccelerationAwakening = stage };
        if (stage == 2)
        {
            if (boss is not { MapId: 53707, Monsters: [{ Code: 63464, Type: 3, BlocksRoom: true }] })
                throw new InvalidDataException("Unexpected second awakening boss");
            return definition;
        }

        // C16 supplies no quest hint. Maze zero is the unqualified route. The
        // native terminal is the dummy boss on the 53762 layer, not actor 505009.
        const uint layerMap = 53762;
        if (boss is not { MapId: 53727, X: 2, Y: 0, Monsters: [{ Code: 505009 }],
                CinematicLayer: { MapId: layerMap, Monsters.IsEmpty: true } layer }
            || !maps.Entries.TryGetValue(layerMap, out var path))
            throw new InvalidDataException("Unexpected first awakening terminal map");
        string layerText = resources.ReadDungeonMapText(path, budget);
        var actors = TryParseCombatLayerActors(layerText, code => monsters.Entries.ContainsKey(code),
            objectTypes.Lookup, definition.BasisLevel);
        if (actors is not [{ Code: 70226, Type: 3, Dummy: true, Level: 51 }])
            throw new InvalidDataException("Unexpected first awakening boss");
        var terminal = boss with { CinematicLayer = layer with { Monsters = [actors[0] with { BlocksRoom = true }] } };
        return definition with { Rooms = definition.Rooms.Replace(boss, terminal) };
    }
}
