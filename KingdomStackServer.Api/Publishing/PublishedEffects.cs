using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KingdomStackServer.Api.Publishing;

// #169 effects v1 in a published world: the C# twin of Specter's `canonicalPublishedEffects` and the `worldProblems`
// rules it applies (packages/effects at editor `409247d`), checked against packages/effects/fixtures/
// published-effects-v1.json (copied byte for byte): exact canonical text and SHA-256, exact warnings, and refusal of
// every refused case. Problem wording is the reference's style but not a contract; refusing is. Every published
// number is an integer count of millionths (half away from zero, -0 as 0), so JS and C# agree with no shared library.
// Hostile input never throws: anything off-shape is a problem. Duplicate JSON keys are refused (JS would keep the last).

internal sealed record EffectsResult(bool Ok, string? Text, IReadOnlyList<string> Warnings, IReadOnlyList<string> Problems);

internal static class PublishedEffects
{
    internal static readonly string[] Triggers = ["footstep", "land", "attackSwing", "attackHit", "enemyAttack", "enemyDefeated", "playerDefeated"];
    private static readonly HashSet<string> EnemyTriggers = ["attackHit", "enemyAttack", "enemyDefeated"];

    /// <summary>The frozen built-in presets (id, trigger), as listed in the fixture; assignments may name them without a cue.</summary>
    internal static readonly (string Id, string Trigger)[] Presets =
    [
        ("dustTrail01", "footstep"), ("landingImpact01", "land"), ("preset.attackSwing01", "attackSwing"),
        ("preset.attackHit01", "attackHit"), ("preset.enemyDefeated01", "enemyDefeated"), ("preset.playerDefeated01", "playerDefeated"),
    ];

    internal const int MaxWorldCues = 256, MaxCuesPerAssignment = 8, MaxScenes = 128, MaxEnemyOverridesPerScene = 512;
    internal const int MaxCount = 64, MinRateMs = 16, MaxLifeMs = 5000, MaxWeapons = 8, MaxNameLength = 80;
    internal const double MaxSize = 1, MaxSpeed = 64, MaxGravity = 200, MaxOffset = 4, MaxShakeMs = 2000, MaxShakeAmplitude = 1;
    private static readonly Regex IdPattern = new("^[A-Za-z0-9._-]{1,80}\\z");
    private static readonly Regex ColorPattern = new("^#[0-9a-fA-F]{6}\\z");
    private static readonly string[] Shapes = ["circle", "square", "diamond"], StepModes = ["alternate", "left", "right", "both"];

    // ---- JS-like access over JsonNode ----

    private static bool IsRecord(JsonNode? n) => n is JsonObject;
    private static JsonNode? Own(JsonNode? record, string key) => record is JsonObject o && o.TryGetPropertyValue(key, out var v) ? v : null;
    private static bool HasOwn(JsonNode? record, string key) => record is JsonObject o && o.ContainsKey(key);
    private static IEnumerable<string> Keys(JsonNode? record) => record is JsonObject o ? o.Select(p => p.Key) : [];
    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    private static bool IsString(JsonNode? n) => Str(n) != null;
    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;
    private static double Num(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return double.NaN;
        try { return v.GetValue<double>(); } catch (Exception e) when (e is FormatException or OverflowException or InvalidOperationException) { return double.PositiveInfinity; }
    }
    private static bool ValidId(JsonNode? n) => Str(n) is { } s && IdPattern.IsMatch(s);
    private static string Slice(string s, int n) => s.Length > n ? s[..n] : s;
    private static int Ordinal(string a, string b) => string.CompareOrdinal(a, b);

    // ---- validateCue ----

    private static List<string> ValidateCue(JsonNode cue)
    {
        var problems = new List<string>();
        var trigger = Str(Own(cue, "trigger"));
        if (Num(Own(cue, "schemaVersion")) != 1) problems.Add("schemaVersion must be 1");
        if (!ValidId(Own(cue, "id"))) problems.Add("id must be 1-80 of A-Z a-z 0-9 . _ -");
        if (Str(Own(cue, "name")) is not { } name || name.Trim().Length == 0) problems.Add("name is required");
        else if (name.Length > MaxNameLength) problems.Add($"name must be at most {MaxNameLength} characters");
        if (trigger is null || !Triggers.Contains(trigger)) problems.Add($"trigger must be one of {string.Join(", ", Triggers)}");
        bool Truthy(JsonNode? n) => n is not null && !(n is JsonValue v && (v.GetValueKind() is JsonValueKind.False or JsonValueKind.Null || (v.GetValueKind() == JsonValueKind.Number && Num(v) == 0) || (Str(v) == "")));
        var visual = Own(cue, "visual"); var sound = Own(cue, "sound"); var shake = Own(cue, "shake"); var when = Own(cue, "when");
        if (!Truthy(visual) && !Truthy(sound) && !Truthy(shake)) problems.Add("needs at least one of visual, sound or shake");
        void Finite(string where, JsonNode? v, double lo, double hi)
        {
            if (!IsNumber(v) || !double.IsFinite(Num(v))) problems.Add($"{where} must be a number");
            else if (Num(v) < lo || Num(v) > hi) problems.Add($"{where} must be within {lo}..{hi}");
        }
        void Range(string where, JsonNode? r, double lo, double hi)
        {
            if (r is not JsonArray a || a.Count != 2) { problems.Add($"{where} must be [min, max]"); return; }
            Finite($"{where}[0]", a[0], lo, hi);
            Finite($"{where}[1]", a[1], lo, hi);
            if (IsNumber(a[0]) && IsNumber(a[1]) && Num(a[0]) > Num(a[1])) problems.Add($"{where}: min is above max");
        }
        void Vec(string where, JsonNode? v)
        {
            if (v is not JsonObject) { problems.Add($"{where} must be {{x, y}}"); return; }
            Finite($"{where}.x", Own(v, "x"), -MaxOffset, MaxOffset);
            Finite($"{where}.y", Own(v, "y"), -MaxOffset, MaxOffset);
        }
        if (Truthy(visual))
        {
            var kind = Str(Own(visual, "kind"));
            if (kind is not ("trail" or "burst")) problems.Add("visual.kind must be \"trail\" or \"burst\"");
            if (Str(Own(visual, "shape")) is not { } shape || !Shapes.Contains(shape)) problems.Add("visual.shape must be one of circle, square, diamond");
            if (Own(visual, "colors") is not JsonArray colors || colors.Count != 2 || !colors.All(c => Str(c) is { } s && ColorPattern.IsMatch(s))) problems.Add("visual.colors must be two #rrggbb colours");
            Finite("visual.count", Own(visual, "count"), 1, MaxCount);
            Range("visual.size", Own(visual, "size"), 0, MaxSize);
            Range("visual.lifeMs", Own(visual, "lifeMs"), 1, MaxLifeMs);
            if (kind == "trail")
            {
                if (trigger != "footstep") problems.Add("a trail visual is for footstep cues");
                Finite("visual.rateMs", Own(visual, "rateMs"), MinRateMs, 10000);
                Range("visual.endSize", Own(visual, "endSize"), 0, MaxSize);
                if (Str(Own(visual, "stepMode")) is not { } step || !StepModes.Contains(step)) problems.Add("visual.stepMode must be one of alternate, left, right, both");
                Vec("visual.leftOffset", Own(visual, "leftOffset"));
                Vec("visual.rightOffset", Own(visual, "rightOffset"));
                Vec("visual.offset", Own(visual, "offset"));
            }
            if (kind == "burst")
            {
                if (trigger == "footstep") problems.Add("a footstep cue's visual must be a trail");
                Range("visual.speed", Own(visual, "speed"), 0, MaxSpeed);
                Finite("visual.spreadDeg", Own(visual, "spreadDeg"), 0, 360);
                if (Str(Own(visual, "aim")) is not ("up" or "forward")) problems.Add("visual.aim must be \"up\" or \"forward\"");
                Finite("visual.gravity", Own(visual, "gravity"), 0, MaxGravity);
                Vec("visual.offset", Own(visual, "offset"));
            }
        }
        if (Truthy(sound))
        {
            if (!ValidId(Own(sound, "soundId"))) problems.Add("sound.soundId must be a sound library ID");
            Finite("sound.volume", Own(sound, "volume"), 0, 1);
        }
        if (Truthy(shake))
        {
            Finite("shake.durationMs", Own(shake, "durationMs"), 1, MaxShakeMs);
            Finite("shake.amplitude", Own(shake, "amplitude"), 0, MaxShakeAmplitude);
        }
        if (Truthy(when))
        {
            bool Defined(string key) => HasOwn(when, key) || (when is not JsonObject && false);
            if (Defined("touchingTile") && !IsString(Own(when, "touchingTile"))) problems.Add("when.touchingTile must be a tile ID");
            if (Defined("landingOnTile") && !IsString(Own(when, "landingOnTile"))) problems.Add("when.landingOnTile must be a tile ID");
            if (Defined("touchingTile") && trigger != "footstep") problems.Add("when.touchingTile is for footstep cues");
            if (Defined("landingOnTile") && trigger != "land") problems.Add("when.landingOnTile is for land cues");
            if (Defined("contactTolerance")) Finite("when.contactTolerance", Own(when, "contactTolerance"), 0, 1);
            if (Defined("weapons"))
            {
                if (trigger is not ("attackSwing" or "attackHit")) problems.Add("when.weapons is for attackSwing and attackHit cues");
                if (Own(when, "weapons") is not JsonArray weapons || weapons.Count == 0 || !weapons.All(w => ValidId(w))) problems.Add("when.weapons must be a non-empty list of weapon kinds");
                else if (weapons.Count > MaxWeapons || weapons.Select(w => Str(w)).Distinct().Count() != weapons.Count) problems.Add($"when.weapons must list at most {MaxWeapons} different weapon kinds");
            }
        }
        return problems;
    }

    // ---- validateBindings ----

    private static void ValidateMap(List<string> problems, string where, JsonNode? map, bool present, IReadOnlyDictionary<string, string> library)
    {
        if (!present) return;
        if (map is not JsonObject o) { problems.Add($"{where}: not an object"); return; }
        foreach (var (trigger, ids) in o)
        {
            if (!Triggers.Contains(trigger)) { problems.Add($"{where}: unknown trigger \"{trigger}\""); continue; }
            if (ids is not JsonArray list) { problems.Add($"{where}.{trigger}: not a list"); continue; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list)
            {
                if (Str(item) is not { } id) { problems.Add($"{where}.{trigger}: cue IDs must be strings"); continue; }
                if (!seen.Add(id)) problems.Add($"{where}.{trigger}: \"{id}\" listed twice");
                if (!library.TryGetValue(id, out var cueTrigger)) problems.Add($"{where}.{trigger}: unknown cue \"{id}\"");
                else if (cueTrigger != trigger) problems.Add($"{where}.{trigger}: cue \"{id}\" is for {cueTrigger}");
            }
            if (where.StartsWith("enemies.", StringComparison.Ordinal) && !EnemyTriggers.Contains(trigger))
                problems.Add($"{where}.{trigger}: an enemy override can only set attackHit, enemyAttack or enemyDefeated");
        }
    }

    // ---- worldProblems ----

    private static IReadOnlyList<string>? PlacedIn(IReadOnlyDictionary<string, IReadOnlyList<string>>? layout, string sceneId) =>
        layout != null && layout.TryGetValue(sceneId, out var placed) ? placed : null;

    internal static List<string> WorldProblems(JsonNode? world, IReadOnlyDictionary<string, IReadOnlyList<string>>? layout)
    {
        if (world is not JsonObject) return ["effects must be an object"];
        var problems = new List<string>();
        var cuesNode = Own(world, "cues");
        var cues = cuesNode is JsonArray a ? a.ToList() : [];
        if (cuesNode is not JsonArray) problems.Add("cues must be a list");
        if (cues.Count > MaxWorldCues) problems.Add($"a world can have at most {MaxWorldCues} cues");
        var presetIds = Presets.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(cues.Count, MaxWorldCues + 1); i++)
        {
            var cue = cues[i];
            if (cue is not JsonObject) { problems.Add($"cue {i}: not an object"); continue; }
            var id = Str(Own(cue, "id"));
            var label = id is null ? $"cue {i}" : Slice(id, 80);
            foreach (var p in ValidateCue(cue)) problems.Add($"{label}: {p}");
            if (id is null) continue;
            if (presetIds.Contains(id)) problems.Add($"{label}: takes a preset's ID");
            else if (seen.Contains(id)) problems.Add($"{label}: listed twice");
            seen.Add(id);
        }
        var library = Presets.ToDictionary(p => p.Id, p => p.Trigger, StringComparer.Ordinal);
        foreach (var cue in cues.OfType<JsonObject>())
            if (Str(Own(cue, "id")) is { } id && !library.ContainsKey(id)) library[id] = Str(Own(cue, "trigger")) ?? "";
        foreach (var name in new[] { "world", "player" })
            if (HasOwn(world, name) && Own(world, name) is not JsonObject) problems.Add($"{name}: not an object");
        var presets = Own(world, "presets");
        if (HasOwn(world, "presets") && (presets is not JsonObject || Own(presets, "enabled") is not JsonValue enabled || enabled.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
            problems.Add("presets: must be { enabled, map }");
        ValidateMap(problems, "world", Own(world, "world"), Own(world, "world") is JsonObject, library);
        ValidateMap(problems, "player", Own(world, "player"), Own(world, "player") is JsonObject, library);
        if (presets is JsonObject) ValidateMap(problems, "presets", Own(presets, "map"), HasOwn(presets, "map"), library);
        var scenesNode = Own(world, "scenes");
        var scenes = scenesNode as JsonObject;
        // Assignment sizes (world, player, scene defaults and enemy overrides; not the presets map).
        var maps = new List<(string Label, JsonNode? Map)> { ("world defaults", Own(world, "world")), ("player", Own(world, "player")) };
        foreach (var sceneId in Keys(scenes))
            if (Own(scenes, sceneId) is JsonObject scene)
            {
                maps.Add(($"scene {sceneId} defaults", Own(scene, "defaults")));
                if (Own(scene, "enemies") is JsonObject enemies)
                    foreach (var actorId in Keys(enemies)) maps.Add(($"scene {sceneId} enemy {actorId}", Own(enemies, actorId)));
            }
        foreach (var (label, map) in maps)
            if (map is JsonObject m)
                foreach (var trigger in Keys(m))
                    if (Own(m, trigger) is JsonArray ids && ids.Count > MaxCuesPerAssignment)
                        problems.Add($"{label}.{trigger}: at most {MaxCuesPerAssignment} cues");
        if (HasOwn(world, "scenes") && scenesNode is not JsonObject) problems.Add("scenes: not an object");
        var sceneIds = Keys(scenes).ToList();
        if (sceneIds.Count > MaxScenes) problems.Add($"at most {MaxScenes} scenes with assignments");
        foreach (var sceneId in sceneIds.Take(MaxScenes + 1))
        {
            var shown = Slice(sceneId, 80);
            var scene = Own(scenes, sceneId);
            if (!IdPattern.IsMatch(sceneId)) problems.Add($"scene ID \"{shown}\" must be 1-80 of A-Z a-z 0-9 . _ -");
            var placed = PlacedIn(layout, sceneId);
            if (layout != null && placed == null) problems.Add($"scene \"{shown}\" isn't in this world");
            if (scene is not JsonObject) { problems.Add($"scene {shown}: not an object"); continue; }
            if (HasOwn(scene, "defaults") && Own(scene, "defaults") is not JsonObject) problems.Add($"scene {shown}: defaults: not an object");
            if (HasOwn(scene, "enemies") && Own(scene, "enemies") is not JsonObject) { problems.Add($"scene {shown}: enemies: not an object"); continue; }
            var enemies = Own(scene, "enemies") as JsonObject;
            var enemyIds = Keys(enemies).ToList();
            if (enemyIds.Count > MaxEnemyOverridesPerScene) problems.Add($"scene {shown}: at most {MaxEnemyOverridesPerScene} enemy overrides");
            foreach (var actorId in enemyIds.Take(MaxEnemyOverridesPerScene + 1))
            {
                if (!IdPattern.IsMatch(actorId)) problems.Add($"scene {shown}: actor ID \"{Slice(actorId, 80)}\" must be 1-80 of A-Z a-z 0-9 . _ -");
                else if (placed != null && !placed.Contains(actorId)) problems.Add($"scene {shown}: no enemy \"{actorId}\" is placed there");
            }
            ValidateMap(problems, $"scene {shown}: scene", Own(scene, "defaults"), HasOwn(scene, "defaults"), library);
            foreach (var actorId in enemyIds) ValidateMap(problems, $"enemies.{actorId}", Own(enemies, actorId), true, library);
        }
        return problems.Distinct().ToList();
    }

    // ---- canonicalPublishedEffects ----

    private static string M(double value) => Micro(value).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static long Micro(double value)
    {
        var n = Math.Round(Math.Abs(value) * 1_000_000, MidpointRounding.AwayFromZero);
        return n == 0 ? 0 : (long)(Math.Sign(value) * n);
    }

    private static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>TriggerMap: keys in trigger order, own array values filtered to strings. Null when not a record.</summary>
    private static List<(string Trigger, List<string> Ids)>? TriggerMap(JsonNode? map)
    {
        if (map is not JsonObject) return null;
        var output = new List<(string, List<string>)>();
        foreach (var trigger in Triggers)
            if (Own(map, trigger) is JsonArray ids) output.Add((trigger, ids.Select(Str).OfType<string>().ToList()));
        return output;
    }

    private static string MapText(List<(string Trigger, List<string> Ids)> map) =>
        "{" + string.Join(",", map.Select(e => $"{Q(e.Trigger)}:[{string.Join(",", e.Ids.Select(Q))}]")) + "}";

    private static IEnumerable<JsonNode?> MapsOf(JsonNode world)
    {
        yield return Own(world, "world");
        yield return Own(world, "player");
        if (Own(world, "presets") is JsonObject presets && Own(presets, "enabled") is JsonValue e && e.GetValueKind() == JsonValueKind.True) yield return Own(presets, "map");
        foreach (var sceneId in Keys(Own(world, "scenes")))
        {
            var scene = Own(Own(world, "scenes"), sceneId);
            if (scene is not JsonObject) continue;
            yield return Own(scene, "defaults");
            if (Own(scene, "enemies") is JsonObject enemies) foreach (var actorId in Keys(enemies)) yield return Own(enemies, actorId);
        }
    }

    private static HashSet<string> Named(JsonNode world)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var map in MapsOf(world))
            if (map is JsonObject)
                foreach (var trigger in Triggers)
                    if (Own(map, trigger) is JsonArray list) foreach (var id in list) if (Str(id) is { } s) ids.Add(s);
        return ids;
    }

    /// <summary>The sound IDs of every cue some saved assignment names (for the payload's effect-cue pins).</summary>
    internal static IReadOnlyList<string> SoundsOf(JsonNode? input)
    {
        if (input is not JsonObject || WorldProblems(input, null).Count > 0) return [];
        var named = Named(input);
        return (Own(input, "cues") as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => Str(Own(c, "id")) is { } id && named.Contains(id))
            .Select(c => Str(Own(Own(c, "sound"), "soundId"))).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToList();
    }

    private static JsonObject Prune(JsonObject world, IReadOnlyDictionary<string, IReadOnlyList<string>> layout)
    {
        var scenes = new JsonObject();
        foreach (var sceneId in Keys(Own(world, "scenes")))
        {
            var scene = Own(Own(world, "scenes"), sceneId) as JsonObject;
            var placed = PlacedIn(layout, sceneId);
            if (scene is null || placed is null) continue;
            var enemies = new JsonObject();
            if (Own(scene, "enemies") is JsonObject savedEnemies)
                foreach (var actorId in Keys(savedEnemies))
                    if (placed.Contains(actorId)) enemies[actorId] = Own(savedEnemies, actorId)?.DeepClone();
            var next = new JsonObject();
            if (Own(scene, "defaults") is JsonObject defaults) next["defaults"] = defaults.DeepClone();
            if (enemies.Count > 0) next["enemies"] = enemies;
            if (next.Count > 0) scenes[sceneId] = next;
        }
        var pruned = (JsonObject)world.DeepClone();
        pruned["scenes"] = scenes;
        return pruned;
    }

    private static string CueText(JsonObject cue)
    {
        var b = new StringBuilder();
        b.Append("{\"id\":").Append(Q(Str(Own(cue, "id"))!)).Append(",\"trigger\":").Append(Q(Str(Own(cue, "trigger"))!));
        if (Own(cue, "when") is JsonObject when)
        {
            var parts = new List<string>();
            if (HasOwn(when, "touchingTile")) parts.Add($"\"touchingTile\":{Q(Str(Own(when, "touchingTile"))!)}");
            if (HasOwn(when, "landingOnTile")) parts.Add($"\"landingOnTile\":{Q(Str(Own(when, "landingOnTile"))!)}");
            if (HasOwn(when, "contactTolerance")) parts.Add($"\"contactTolerance\":{M(Num(Own(when, "contactTolerance")))}");
            if (HasOwn(when, "weapons")) parts.Add($"\"weapons\":[{string.Join(",", ((JsonArray)Own(when, "weapons")!).Select(w => Str(w)!).Order(StringComparer.Ordinal).Select(Q))}]");
            if (parts.Count > 0) b.Append(",\"when\":{").AppendJoin(',', parts).Append('}');
        }
        string Pair(string key, JsonNode? r) => $"\"{key}\":[{M(Num(r![0]))},{M(Num(r[1]))}]";
        string Vec(string key, JsonNode? v) => $"\"{key}\":{{\"x\":{M(Num(Own(v, "x")))},\"y\":{M(Num(Own(v, "y")))}}}";
        if (Own(cue, "visual") is JsonObject v)
        {
            var colors = (JsonArray)Own(v, "colors")!;
            var head = $"\"shape\":{Q(Str(Own(v, "shape"))!)},\"colors\":[{Q(Str(colors[0])!.ToLowerInvariant())},{Q(Str(colors[1])!.ToLowerInvariant())}],\"count\":{M(Num(Own(v, "count")))}";
            if (Str(Own(v, "kind")) == "trail")
                b.Append(",\"visual\":{\"kind\":\"trail\",").Append(head).Append($",\"rateMs\":{M(Num(Own(v, "rateMs")))},")
                    .Append(Pair("size", Own(v, "size"))).Append(',').Append(Pair("endSize", Own(v, "endSize"))).Append(',').Append(Pair("lifeMs", Own(v, "lifeMs")))
                    .Append($",\"stepMode\":{Q(Str(Own(v, "stepMode"))!)},").Append(Vec("leftOffset", Own(v, "leftOffset"))).Append(',')
                    .Append(Vec("rightOffset", Own(v, "rightOffset"))).Append(',').Append(Vec("offset", Own(v, "offset"))).Append('}');
            else if (Str(Own(v, "kind")) == "burst")
                b.Append(",\"visual\":{\"kind\":\"burst\",").Append(head).Append(',').Append(Pair("size", Own(v, "size"))).Append(',')
                    .Append(Pair("lifeMs", Own(v, "lifeMs"))).Append(',').Append(Pair("speed", Own(v, "speed")))
                    .Append($",\"spreadDeg\":{M(Num(Own(v, "spreadDeg")))},\"aim\":{Q(Str(Own(v, "aim"))!)},\"gravity\":{M(Num(Own(v, "gravity")))},")
                    .Append(Vec("offset", Own(v, "offset"))).Append('}');
        }
        if (Own(cue, "sound") is JsonObject s) b.Append($",\"sound\":{{\"soundId\":{Q(Str(Own(s, "soundId"))!)},\"volume\":{M(Num(Own(s, "volume")))}}}");
        if (Own(cue, "shake") is JsonObject k) b.Append($",\"shake\":{{\"durationMs\":{M(Num(Own(k, "durationMs")))},\"amplitude\":{M(Num(Own(k, "amplitude")))}}}");
        return b.Append('}').ToString();
    }

    /// <param name="input">The saved game.effects (null: none).</param>
    /// <param name="layout">The revision's scenes and the enemy keys (brick IDs) placed in each.</param>
    /// <param name="sounds">The revision's payload sounds with the effect-cue role; null: not checked (Studio-side use).</param>
    internal static EffectsResult Build(JsonNode? input, IReadOnlyDictionary<string, IReadOnlyList<string>> layout, IReadOnlySet<string>? sounds)
    {
        if (input is null) return new EffectsResult(true, null, [], []);
        var shape = WorldProblems(input, null);
        if (shape.Count > 0) return new EffectsResult(false, null, [], shape);
        var saved = (JsonObject)input;
        var warnings = new List<string>();
        foreach (var sceneId in Keys(Own(saved, "scenes")).Order(StringComparer.Ordinal))
        {
            var scene = Own(Own(saved, "scenes"), sceneId);
            var placed = PlacedIn(layout, sceneId);
            if (placed is null) { warnings.Add($"scene \"{sceneId}\" isn't in this revision; its effects are left out"); continue; }
            if (scene is JsonObject && Own(scene, "enemies") is JsonObject enemies)
                foreach (var actorId in Keys(enemies).Order(StringComparer.Ordinal))
                    if (!placed.Contains(actorId)) warnings.Add($"scene \"{sceneId}\": enemy \"{actorId}\" isn't in this revision; its effects are left out");
        }
        var world = Prune(saved, layout);
        var problems = WorldProblems(world, layout);
        var named = Named(world);
        var cues = (Own(world, "cues") as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => Str(Own(c, "id")) is { } id && named.Contains(id)).OrderBy(c => Str(Own(c, "id")), StringComparer.Ordinal).ToList();
        foreach (var cue in cues)
        {
            var id = Str(Own(cue, "id"))!;
            foreach (var key in new[] { "touchingTile", "landingOnTile" })
                if (HasOwn(Own(cue, "when"), key) && Str(Own(Own(cue, "when"), key)) is { } tile && !IdPattern.IsMatch(tile))
                    problems.Add($"{id}: tile ID \"{Slice(tile, 80)}\" must be 1-80 of A-Z a-z 0-9 . _ -");
            if (Own(cue, "sound") is JsonObject s && sounds != null && !sounds.Contains(Str(Own(s, "soundId")) ?? ""))
                problems.Add($"{id}: sound \"{Str(Own(s, "soundId"))}\" isn't one of this revision's effect sounds");
        }
        if (problems.Count > 0) return new EffectsResult(false, null, [], problems.Distinct().ToList());

        var sceneParts = new List<string>();
        foreach (var sceneId in Keys(Own(world, "scenes")).Order(StringComparer.Ordinal))
        {
            var scene = Own(Own(world, "scenes"), sceneId)!;
            var defaults = TriggerMap(Own(scene, "defaults"));
            var enemies = Keys(Own(scene, "enemies")).Order(StringComparer.Ordinal)
                .Select(id => (Id: id, Map: TriggerMap(Own(Own(scene, "enemies"), id)) ?? [])).Where(e => e.Map.Count > 0).ToList();
            var parts = new List<string> { $"\"id\":{Q(sceneId)}" };
            if (defaults is { Count: > 0 }) parts.Add($"\"defaults\":{MapText(defaults)}");
            if (enemies.Count > 0) parts.Add($"\"enemies\":[{string.Join(",", enemies.Select(e => $"{{\"id\":{Q(e.Id)},\"triggers\":{MapText(e.Map)}}}"))}]");
            if (parts.Count > 1) sceneParts.Add("{" + string.Join(",", parts) + "}");
        }
        var worldMap = TriggerMap(Own(world, "world"));
        var playerMap = TriggerMap(Own(world, "player"));
        var text = new StringBuilder("{\"v\":1,\"cues\":[").AppendJoin(',', cues.Select(CueText)).Append(']');
        if (worldMap is { Count: > 0 }) text.Append(",\"world\":").Append(MapText(worldMap));
        if (playerMap is { Count: > 0 }) text.Append(",\"player\":").Append(MapText(playerMap));
        text.Append(",\"scenes\":[").AppendJoin(',', sceneParts).Append(']');
        var presetsEnabled = false;
        if (Own(world, "presets") is JsonObject presets)
        {
            presetsEnabled = Own(presets, "enabled") is JsonValue e && e.GetValueKind() == JsonValueKind.True;
            text.Append($",\"presets\":{{\"enabled\":{(presetsEnabled ? "true" : "false")},\"map\":{MapText(TriggerMap(Own(presets, "map")) ?? [])}}}");
        }
        text.Append('}');
        var anything = worldMap is { Count: > 0 } || playerMap is { Count: > 0 } || sceneParts.Count > 0 || presetsEnabled;
        return anything ? new EffectsResult(true, text.ToString(), warnings, []) : new EffectsResult(true, null, warnings, []);
    }

    /// <summary>Parses untrusted JSON for Build; duplicate keys or invalid JSON give a refusal instead of an exception.</summary>
    internal static (JsonNode? Node, string? Problem) Parse(string json)
    {
        try { return (JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }), null); }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return (null, "effects: unreadable or duplicate keys"); }
    }
}
