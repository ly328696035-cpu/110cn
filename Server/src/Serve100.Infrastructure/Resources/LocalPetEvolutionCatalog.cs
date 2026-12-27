using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed class LocalPetEvolutionCatalog : ILocalPetEvolutionCatalog
{
    private readonly CommerceResourceTexts _resources;
    private readonly object _gate = new();
    private readonly Dictionary<uint, LocalPetEvolutionDefinition?> _sources = [];
    private readonly Dictionary<uint, LocalPetEvolutionTarget> _targets = [];
    private readonly Dictionary<uint, LocalItemTemplate> _equipTemplates = [];
    private readonly Dictionary<uint, LocalTitleImprintDefinition> _imprints = [];
    private ImmutableDictionary<uint, ImmutableDictionary<byte, ushort>>? _avatarCases;

    public LocalPetEvolutionCatalog(PvfResourceProvider provider) => _resources = new(provider);
    internal LocalPetEvolutionCatalog(CommerceResourceTexts resources) => _resources = resources;

    public LocalPetEvolutionDefinition? GetEvolution(uint id) { lock (_gate) return _sources.GetValueOrDefault(id); }
    public LocalPetEvolutionTarget? GetTarget(uint id) { lock (_gate) return _targets.GetValueOrDefault(id); }
    public LocalTitleImprintDefinition? GetTitleImprint(uint ticketId)
    {
        lock (_gate) return _imprints.GetValueOrDefault(ticketId);
    }

    // C338 names a specific title and voucher. C507/C874 cannot carry this contract.
    public LocalTitleImprintDefinition PrepareTitleImprint(uint ticketId)
    {
        if (!_resources.BudgetPolicy.IsClient110)
            throw new InvalidDataException("Title conversion requires 110CN");
        lock (_gate)
        {
            if (_imprints.TryGetValue(ticketId, out var cached)) return cached;
            var (input, output) = ticketId switch
            {
                490707779 => (400330320u, 400330321u),
                490707780 => (400330321u, 400330322u),
                490707781 => (400330322u, 400330323u),
                490712339 => (400330463u, 400330464u),
                490712340 => (400330465u, 400330466u),
                490714328 => (400330549u, 400330557u),
                _ => throw new InvalidDataException("Unsupported 110CN title conversion ticket")
            };
            bool adventure = ticketId is 490707779 or 490707780 or 490707781;
            bool rename = ticketId is 490712340 or 490714328;
            var script = new GiftResourceScript(_resources.Text(_resources.Resolve("stackable", ticketId)));
            // Only the B condition is a use cost. The separate need material block on
            // 490712339 belongs to the NPC shop purchase, not to this exchange.
            string[] fields = adventure
                ? ["A condition item", "/A condition item", "result item", "/result item"]
                : ["Inven Tab", "A condition item", "/A condition item", "B condition item", "result item", "/result item"];
            var block = script.Fields.SkipWhile(x => x.Name != "upgrade limit cube info").Skip(1)
                .TakeWhile(x => x.Name != "/upgrade limit cube info");
            if (script.Section("stackable type") != "`[upgrade limit cube]` 0"
                || script.Section("action type") != "`[limited cube]`"
                || script.Section("action usable place") != (adventure
                    ? "`[village]`" : "`[seria room]` `[village]` `[dont use assult]`")
                || !block.Select(x => x.Name).SequenceEqual(fields)
                || !adventure && GiftResourceScript.Integers(script.Section("Inven Tab")) is not [0, 0]
                || GiftResourceScript.Integers(script.Section("A condition item")) is not [var source, 1] || source != input
                || !adventure && GiftResourceScript.Integers(script.Section("B condition item")) is not [3037, 10]
                || GiftResourceScript.Integers(script.Section("result item")) is not [var result, 1, 100] || result != output)
                throw new InvalidDataException("Title conversion recipe differs from the verified exchange");
            var targetScript = new GiftResourceScript(_resources.Text(_resources.Resolve("equipment", output)));
            if (targetScript.Section("replace item name type") != (rename ? "`equipped set to my name`" : "")
                || targetScript.Section("attach type") != "`[trade]`"
                || GetEquipmentTemplate(ticketId) is not { Kind: LocalItemKind.Stackable, FirstBagSlot: 65 } ticket
                || GetEquipmentTemplate(input) is not { Kind: LocalItemKind.Equipment, WornSlot: 13, WornSlotIsNative: true } title
                || GetEquipmentTemplate(output) is not { } upgraded
                || (title with { TemplateId = output, ResourceHash = upgraded.ResourceHash }) != upgraded)
                throw new InvalidDataException("Title conversion output is incompatible with the selected title");
            // A gift keeps InitialSealed on its frozen template even after wear has
            // cleared the seal on the instance. Compare both exact acquisition forms.
            var path = _resources.Resolve("equipment", input);
            var gift = LocalPvfGiftItemTemplates.Parse(input, true, _resources.Text(path), _resources.Hash(path));
            if (gift != (ticketId == 490712339 ? title with { InitialSealed = true, PvfGiftItem = true } : title))
                throw new InvalidDataException("Title conversion source has an unexpected acquisition contract");
            return _imprints[ticketId] = new(ticket, title, upgraded, adventure ? null : new(3037, 10), gift, VillageOnly: adventure);
        }
    }

    public LocalItemTemplate? GetEquipmentTemplate(uint id)
    {
        lock (_gate)
        {
            if (_equipTemplates.TryGetValue(id, out var cached)) return cached;
            if (_resources.TryResolve("equipment", id) is { } eqPath)
            {
                string text = _resources.Text(eqPath);
                var parsed = LocalPvfItemTemplates.Parse(id, true, text, _resources.Hash(eqPath));
                _equipTemplates[id] = parsed;
                return parsed;
            }
            if (_resources.TryResolve("stackable", id) is { } stkPath)
            {
                string text = _resources.Text(stkPath);
                var parsed = LocalPvfGiftItemTemplates.Parse(id, false, text, _resources.Hash(stkPath));
                _equipTemplates[id] = parsed;
                return parsed;
            }
            return null;
        }
    }

    public void PrepareAny(uint sourceId, uint inputId)
    {
        if (!IsCandidate(sourceId))
            return;
        var def = GetEvolution(sourceId);
        if (def is null)
            return;
        if (def.IsEquipmentConverter)
        {
            if (sourceId == LocalPetEvolutionRules.AutumnAuraTicket)
            {
                if (!LocalPetEvolutionRules.IsAutumnAura(inputId) || !def.EquipmentInputs.Contains(inputId))
                    throw new InvalidDataException("This ticket does not list the selected aura");
                lock (_gate)
                {
                    if (!_targets.ContainsKey(inputId))
                    {
                        string path = _resources.Resolve("equipment", inputId);
                        _avatarCases ??= LocalCashAvatarCatalog.ParseAbilityCases(_resources.Text("skill/abilitydatas.dat"));
                        var avatar = LocalPvfGiftSpecialResources.Parse(inputId, _resources.Text(path), _resources.Hash(path), 4, cases: _avatarCases);
                        if (avatar.Template is not { Kind: LocalSpecialItemKind.Avatar, WornSlot: 9 })
                            throw new InvalidDataException("Autumn ticket target must be an aura avatar");
                        _targets.Add(inputId, new(avatar.Template, string.Empty));
                    }
                }
            }
            foreach (var (outId, _) in def.EquipmentOutputs)
                _ = GetEquipmentTemplate(outId);
            return;
        }
        Prepare(sourceId, inputId);
    }

    public bool IsCandidate(uint sourceId)
    {
        lock (_gate)
        {
            if (_sources.TryGetValue(sourceId, out var existing)) return existing is not null;
            string? path = _resources.OptionalIndex("stackable").GetValueOrDefault(sourceId);
            if (path is null) return false; // Unknown IDs must not exhaust the cache of valid sources.
            try
            {
                string text = _resources.Text(path);
                if (!IsPetEvolutionScript(text)) { _sources[sourceId] = null; return false; }
                var def = ParseSource(sourceId, text, _resources.Hash(path), _resources.BudgetPolicy.IsClient110);
                if (def.WeightedPet is { } pool)
                {
                    var equipment = _resources.OptionalIndex("equipment");
                    if (pool.Inputs.Any(id => !equipment.ContainsKey(id))
                        || pool.Outputs.Any(entry => !equipment.ContainsKey(entry.TemplateId))) return false;
                }
                foreach (var kv in def.Replacements)
                {
                    if (!_resources.OptionalIndex("equipment").ContainsKey(kv.Key)
                        || !_resources.OptionalIndex("equipment").ContainsKey(kv.Value))
                    {
                        _sources[sourceId] = null;
                        return false;
                    }
                }
                _sources[sourceId] = def;
                return true;
            }
            catch (InvalidDataException)
            {
                _sources[sourceId] = null;
                return false;
            }
        }
    }

    public void Prepare(uint sourceId, uint inputId)
    {
        lock (_gate)
        {
            if (!IsCandidate(sourceId) || _sources[sourceId] is not { } definition)
                throw new InvalidDataException("Pet evolution source is unavailable");
            IEnumerable<uint> required;
            if (definition.WeightedPet is { } pool && pool.Inputs.Contains(inputId))
                required = pool.Outputs.Select(entry => entry.TemplateId).Prepend(inputId);
            else if (definition.Replacements.TryGetValue(inputId, out uint outputId))
                required = [inputId, outputId];
            else throw new InvalidDataException("Pet evolution target is not listed by this item");
            // Resolve the complete pool before any draw. Missing results never redistribute weight.
            foreach (uint id in required)
            {
                if (_targets.ContainsKey(id)) continue;
                if (_targets.Count >= 32768) throw new InvalidDataException("Pet evolution target catalog exceeds its bound");
                string path = _resources.Resolve("equipment", id);
                string text = _resources.Text(path);
                var product = LocalPvfGiftSpecialResources.Parse(id, text, _resources.Hash(path));
                if (product.Template.Kind != LocalSpecialItemKind.Pet)
                    throw new InvalidDataException("Pet evolution target is not a creature");
                _targets.Add(id, new(product.Template, product.InitialPetName));
            }
        }
    }

    private static bool IsPetEvolutionScript(string text)
    {
        var script = new GiftResourceScript(text);
        var actions = script.Fields.Where(f => f.Name == "action type").Select(f => f.Value).ToArray();
        if (actions.Any(a => a.StartsWith("`[change creature]`", StringComparison.Ordinal)
            || a.StartsWith("`[change creature random]`", StringComparison.Ordinal))) return true;
        return actions.Any(a => a.StartsWith("`[item change]`", StringComparison.Ordinal))
            && script.Fields.Any(f => f.Name is "transformation input" or "transformation output");
    }

    public static LocalPetEvolutionDefinition ParseSource(uint id, string text, string hash)
        => ParseSource(id, text, hash, isClient110: false);

    internal static LocalPetEvolutionDefinition ParseSource(uint id, string text, string hash, bool isClient110)
    {
        var script = new GiftResourceScript(text);
        var actions = script.Fields.Where(f => f.Name == "action type").Select(f => f.Value).ToArray();
        var replacements = ImmutableDictionary.CreateBuilder<uint, uint>();
        bool resetLevel = false;
        if (isClient110 && id == 2683091)
        {
            const string action = "`[change creature random]`";
            if (actions is not [var entry] || !entry.StartsWith(action, StringComparison.Ordinal)
                || GiftResourceScript.Integers(entry[action.Length..].Trim()) is not [63220, 2747871, 1, 6, .. var weights]
                || weights.Length != 6 || weights.Contains(0u) || weights.Sum(w => (long)w) != 10000)
                throw new InvalidDataException("Invalid Mini Female Slayer potential pool");
            var results = weights.Select((weight, index) => (2747871u + (uint)index, weight)).ToImmutableArray();
            return PetPool([63220], results);
        }

        LocalPetEvolutionDefinition PetPool(ImmutableHashSet<uint> inputs, ImmutableArray<(uint Id, uint Weight)> outputs)
        {
            var item = LocalPvfGiftItemTemplates.Parse(id, false, text, hash);
            if (item.Kind != LocalItemKind.Stackable || item.FirstBagSlot != 65)
                throw new InvalidDataException("Pet change requires an ordinary consumable");
            return new(item, ImmutableDictionary<uint, uint>.Empty, false) { WeightedPet = new(inputs, outputs) };
        }

        if (actions.Any(a => a.StartsWith("`[change creature]`", StringComparison.Ordinal)))
        {
            string limitText = script.Section("stackable action limit indexes");
            string resultText = script.Section("stackable action result limit indexes");
            var inputs = GiftResourceScript.Integers(limitText, allowEmpty: true);
            var outputs = GiftResourceScript.Integers(resultText, allowEmpty: true);
            if (inputs.Length == 0 || outputs.Length < 2 || outputs[1] == 0)
                throw new InvalidDataException("Creature change evolution metadata is incomplete");
            uint outputId = outputs[1];
            foreach (uint inputId in inputs.Distinct())
                replacements.Add(inputId, outputId);
        }
        else if (actions.Any(a => a.StartsWith("`[item change]`", StringComparison.Ordinal)))
        {
            resetLevel = true;
            var inputFields = script.Fields.Where(f => f.Name == "transformation input").ToArray();
            var outputFields = script.Fields.Where(f => f.Name == "transformation output").ToArray();
            if (inputFields.Length == 1 && outputFields.Length == 1)
            {
                var inNums = GiftResourceScript.Integers(inputFields[0].Value);
                var outNums = GiftResourceScript.Integers(outputFields[0].Value);
                if (inNums.Length > 2)
                {
                    // Both native blocks begin with the transformation group key.
                    // Reading the key as an equipment ID misclassifies real epic
                    // converters as deterministic pet evolution.
                    if (inNums[0] == 0 || outNums.Length < 3 || outNums.Length % 2 != 1 || outNums[0] != inNums[0]
                        || inNums.Skip(1).Any(x => x == 0) || inNums.Skip(1).Distinct().Count() != inNums.Length - 1)
                        throw new InvalidDataException("Equipment transformation input/output group is malformed");
                    var eqInputs = inNums.Skip(1).ToImmutableHashSet();
                    var eqOutputs = ImmutableArray.CreateBuilder<(uint, uint)>(outNums.Length / 2);
                    var outputIds = new HashSet<uint>();
                    for (int i = 1; i < outNums.Length; i += 2)
                    {
                        if (outNums[i] == 0 || outNums[i + 1] == 0 || !outputIds.Add(outNums[i]))
                            throw new InvalidDataException("Equipment transformation output identity or weight is malformed");
                        eqOutputs.Add((outNums[i], outNums[i + 1]));
                    }
                    if (isClient110 && id is 490017539 or 490017540 or 490017546 or 490017547)
                    {
                        // Treasure Islands tickets select temporary pets, not ordinary equipment.
                        // Both the input and reward sets are explicit; the advanced pool sums to 91.
                        uint destination = id switch { 490017539 => 400990519, 490017540 => 400990520, _ => 0 };
                        if (actions is not ["`[item change]`"] || inNums[0] != 1
                            || !eqInputs.SetEquals(Enumerable.Range(400990504, 21).Select(n => (uint)n).Where(n => n != destination))
                            || eqOutputs.Any(entry => entry.Item1 is < 400990504 or > 400990524)
                            || eqOutputs.Sum(entry => (long)entry.Item2) > int.MaxValue
                            || (destination != 0 ? eqOutputs.Count != 1 || eqOutputs[0].Item1 != destination
                                : eqOutputs.Count != (id == 490017546 ? 21 : 9)))
                            throw new InvalidDataException("Invalid Treasure Islands pet pool");
                        return PetPool(eqInputs, eqOutputs.ToImmutable());
                    }
                    var convSource = LocalPvfGiftItemTemplates.Parse(id, false, text, hash);
                    if (convSource.Kind != LocalItemKind.Stackable || convSource.FirstBagSlot != 65)
                        throw new InvalidDataException("Equipment converter source must be an ordinary consumable");
                    return new(convSource, ImmutableDictionary<uint, uint>.Empty, true)
                    {
                        EquipmentInputs = eqInputs,
                        EquipmentOutputs = eqOutputs.ToImmutable(),
                        // 110CN 希洛克装备转换器、彩虹桥之力均明确允许抽回同款。
                        // 其他券即使输入、输出有交集，也不能据此推断允许同款。
                        CanRollInputTemplate = isClient110 && id is 490709184 or 490706212
                    };
                }
            }
            var inputsByKey = new Dictionary<uint, uint>();
            foreach (var field in inputFields)
            {
                var nums = GiftResourceScript.Integers(field.Value);
                if (nums.Length < 2) throw new InvalidDataException("Transformation input block is malformed");
                if (isClient110 && (nums.Length != 2 || inputsByKey.ContainsKey(nums[0])))
                    throw new InvalidDataException("Deterministic creature transformation requires one input per unique group");
                inputsByKey[nums[0]] = nums[1];
            }
            var outputsByKey = new Dictionary<uint, uint>();
            foreach (var field in outputFields)
            {
                var nums = GiftResourceScript.Integers(field.Value);
                if (nums.Length < 2) throw new InvalidDataException("Transformation output block is malformed");
                if (isClient110 && (nums.Length > 3 || nums.Length == 3 && nums[2] == 0))
                    throw new InvalidDataException("Deterministic creature transformation requires one eligible output per group");
                if (outputsByKey.ContainsKey(nums[0]))
                    throw new InvalidDataException("Random transformation output is unsupported for deterministic pet evolution");
                outputsByKey[nums[0]] = nums[1];
            }
            if (inputsByKey.Count == 0 || inputsByKey.Count != outputsByKey.Count)
                throw new InvalidDataException("Transformation input/output pairs are incomplete");
            foreach (var kv in inputsByKey)
            {
                if (!outputsByKey.TryGetValue(kv.Key, out uint outputId))
                    throw new InvalidDataException("Transformation output is missing for key " + kv.Key);
                if (isClient110 && replacements.ContainsKey(kv.Value))
                    throw new InvalidDataException("Deterministic creature transformation input is repeated across groups");
                replacements.Add(kv.Value, outputId);
            }
        }
        else
        {
            throw new InvalidDataException("Unsupported pet evolution action type");
        }

        if (replacements.Count == 0)
            throw new InvalidDataException("Pet evolution defines no replacements");
        // Some native [change creature] scripts repeat an empty [action type] marker before the parameterized one.
        string templateText = Regex.Replace(text, @"(?is)\[action type\]\s*`\[change creature\]`\s*\[/action type\]\s*", "");
        var source = LocalPvfGiftItemTemplates.Parse(id, false, templateText, hash);
        if (source.Kind != LocalItemKind.Stackable || source.FirstBagSlot != 65)
            throw new InvalidDataException("Pet evolution source must be an ordinary consumable");
        return new(source, replacements.ToImmutable(), resetLevel);
    }
}
