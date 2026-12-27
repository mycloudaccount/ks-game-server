using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

// #166 Story Screens in a published world: the C# twin of Patches' `buildPublishedStoryScreens` and `cutawayWorldOf`
// (editor `68021ea`), checked against schemas/published-story-screens/golden-v1.json for exact canonical text and
// exact problems in order. The input is the world as `cutawayWorldOf` reads the save; the server reads the same thing
// from the saved document (`WorldOf`). After the shared rules, the server adds the checks only it can make against
// the built revision (`RevisionProblems`): markers that the published scene doesn't have.

internal sealed record BuiltStoryScreens(StoryScreens? Screens, IReadOnlyDictionary<string, IReadOnlyList<MilestoneFlag>> Milestones, IReadOnlyList<string> Problems);

internal static class StoryScreensBuilder
{
    internal const int MaxScreens = 24, MaxAttachments = 256, MaxTitle = 80, MaxBlurb = 280;
    private static readonly Regex Id = new("^[A-Za-z0-9._-]{1,80}\\z");
    private static readonly Regex ScreenId = new("^cutaway-[A-Za-z0-9_-]{1,64}\\z");
    private static readonly string[] KindOrder = ["arrival", "exit", "milestone", "start"];

    // ---- reading untrusted JSON exactly (strings keep lone surrogates, so they can be refused by name) ----

    private static JsonElement? Prop(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) ? value : null;

    /// <summary>A JSON string's value with every escape decoded and nothing replaced (unlike GetString for lone surrogates).</summary>
    internal static string? Str(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.String } e) return null;
        var raw = e.GetRawText();
        var b = new StringBuilder(raw.Length);
        for (var i = 1; i < raw.Length - 1; i++)
        {
            var c = raw[i];
            if (c != '\\') { b.Append(c); continue; }
            var n = raw[++i];
            switch (n)
            {
                case 'n': b.Append('\n'); break;
                case 't': b.Append('\t'); break;
                case 'r': b.Append('\r'); break;
                case 'b': b.Append('\b'); break;
                case 'f': b.Append('\f'); break;
                case 'u': b.Append((char)Convert.ToInt32(raw.Substring(i + 1, 4), 16)); i += 4; break;
                default: b.Append(n); break;
            }
        }
        return b.ToString();
    }

    private static string? S(JsonElement? element, string name) => Str(Prop(element, name));

    private static IEnumerable<JsonElement> Items(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    // ---- the save as `cutawayWorldOf` reads it ----

    /// <summary>The Story Screens world (`cutawayWorldOf`) of a saved canonical document, as JSON.</summary>
    internal static JsonElement WorldOf(JsonElement save)
    {
        var world = new JsonObject();
        var game = Prop(save, "game");
        if (Prop(game, "cutaways") is { } cutaways) world["cutaways"] = JsonNode.Parse(cutaways.GetRawText());
        if (Prop(game, "opening") is { } opening) world["opening"] = JsonNode.Parse(opening.GetRawText());
        var scenes = new JsonArray();
        foreach (var scene in Items(Prop(save, "scenes")))
        {
            var document = Prop(scene, "document");
            var generation = Prop(Prop(scene, "scene"), "generation");
            var output = new JsonObject { ["id"] = Prop(document, "id") is { } sid ? JsonNode.Parse(sid.GetRawText()) : null, ["name"] = Prop(document, "name") is { } n ? JsonNode.Parse(n.GetRawText()) : null };
            JsonNode? Copy(JsonElement? e) => e is { } v ? JsonNode.Parse(v.GetRawText()) : null;
            if (Prop(Prop(generation, "start"), "cutaway") is { ValueKind: not JsonValueKind.Null } startCutaway) output["start"] = new JsonObject { ["cutaway"] = Copy(startCutaway) };
            if (Items(Prop(generation, "arrivals")).Any())
                output["arrivals"] = new JsonArray(Items(Prop(generation, "arrivals")).Select(a =>
                {
                    var o = new JsonObject { ["id"] = Copy(Prop(a, "id")), ["name"] = Copy(Prop(a, "name")) };
                    if (Prop(a, "cutaway") is { ValueKind: not JsonValueKind.Null } c) o["cutaway"] = Copy(c);
                    return (JsonNode)o;
                }).ToArray());
            if (Items(Prop(generation, "exits")).Any())
                output["exits"] = new JsonArray(Items(Prop(generation, "exits")).Select(x =>
                {
                    var o = new JsonObject { ["id"] = Copy(Prop(x, "id")), ["hasDestination"] = Prop(x, "to") is not null };
                    if (Prop(x, "cutaway") is { ValueKind: not JsonValueKind.Null } c) o["cutaway"] = Copy(c);
                    return (JsonNode)o;
                }).ToArray());
            if (Items(Prop(generation, "checkpoints")).Any())
                output["milestones"] = new JsonArray(Items(Prop(generation, "checkpoints")).Select(f =>
                {
                    var o = new JsonObject();
                    if (S(f, "id") is { Length: > 0 }) o["id"] = Copy(Prop(f, "id"));
                    o["x"] = Copy(Prop(f, "x"));
                    if (Prop(f, "completes") is { ValueKind: JsonValueKind.True }) o["completes"] = true;
                    if (Prop(f, "cutaway") is { ValueKind: not JsonValueKind.Null } c) o["cutaway"] = Copy(c);
                    return (JsonNode)o;
                }).ToArray());
            scenes.Add(output);
        }
        world["scenes"] = scenes;
        return JsonSerializer.SerializeToElement(world);
    }

    // ---- the shared rules (`buildPublishedStoryScreens`) ----

    private static string? TextProblem(string text, bool allowNewline)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is >= '\ud800' and <= '\udbff')
            {
                if (i + 1 >= text.Length || text[i + 1] is not (>= '\udc00' and <= '\udfff')) return "has a broken character";
                i++;
                continue;
            }
            if (c is >= '\udc00' and <= '\udfff') return "has a broken character";
            if (c == '\n' && allowNewline) continue;
            if (c < 0x20 || c == 0x7f) return "has a control character";
        }
        return null;
    }

    private static string Fixed2(double value)
    {
        var clamped = double.IsFinite(value) ? Math.Min(1, Math.Max(0, value)) : 0.5;
        var k = (long)Math.Floor(clamped * 100 + 0.5);
        return $"{k / 100}.{k % 100:00}";
    }

    /// <summary>`variantKey(contentHash, canonicalFraming(image))` at 1600×900.</summary>
    private static string VariantKey(string contentHash, JsonElement image)
    {
        var fit = S(image, "fit") ?? "cover";
        if (fit == "contain") return $"v1:{contentHash}:contain:centred:1600x900";
        var focus = Prop(image, "focus");
        double Axis(string name) => Prop(focus, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : double.NaN;
        return $"v1:{contentHash}:{fit}:{Fixed2(Axis("x"))},{Fixed2(Axis("y"))}:1600x900";
    }

    private sealed record Item(StoryTrigger? Trigger, string Where, JsonElement Attachment, bool Reachable);

    /// <summary>The published fields, or every problem in the reference's order (then the result is empty).</summary>
    internal static BuiltStoryScreens Build(JsonElement world, JsonNode? payload)
    {
        var problems = new List<string>();
        var library = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var definition in Items(Prop(world, "cutaways")))
        {
            var id = S(definition, "id") ?? "undefined";
            if (library.ContainsKey(id)) problems.Add($"screen {id}: listed twice");
            else library[id] = definition;
        }
        if (library.Count > MaxScreens) problems.Add($"more than {MaxScreens} screens");

        var items = new List<Item>();
        if (Prop(world, "opening") is { ValueKind: JsonValueKind.Object } opening0) items.Add(new Item(null, "the opening", opening0, true));
        var milestones = new Dictionary<string, IReadOnlyList<MilestoneFlag>>(StringComparer.Ordinal);
        var finals = 0;
        foreach (var scene in Items(Prop(world, "scenes")))
        {
            var sceneId = S(scene, "id") ?? "undefined";
            if (!Id.IsMatch(sceneId)) problems.Add($"scene {sceneId}: bad id");
            if (Prop(Prop(scene, "start"), "cutaway") is { ValueKind: JsonValueKind.Object } start)
                items.Add(new Item(new StoryTrigger("start", sceneId, null), $"the start of {sceneId}", start, true));
            foreach (var arrival in Items(Prop(scene, "arrivals")))
                if (Prop(arrival, "cutaway") is { ValueKind: JsonValueKind.Object } a)
                {
                    var id = S(arrival, "id") ?? "undefined";
                    items.Add(new Item(new StoryTrigger("arrival", sceneId, id), $"arrival {sceneId}/{id}", a, true));
                }
            foreach (var exit in Items(Prop(scene, "exits")))
                if (Prop(exit, "cutaway") is { ValueKind: JsonValueKind.Object } x)
                {
                    var id = S(exit, "id") ?? "undefined";
                    items.Add(new Item(new StoryTrigger("exit", sceneId, id), $"exit {sceneId}/{id}", x, Prop(exit, "hasDestination") is not { ValueKind: JsonValueKind.False }));
                }
            var flags = new List<MilestoneFlag>();
            foreach (var flag in Items(Prop(scene, "milestones")))
            {
                var id = S(flag, "id");
                var cutaway = Prop(flag, "cutaway") is { ValueKind: JsonValueKind.Object } fc ? fc : (JsonElement?)null;
                var completes = Prop(flag, "completes") is { ValueKind: JsonValueKind.True };
                var x = Prop(flag, "x") is { ValueKind: JsonValueKind.Number } xn ? xn.GetDouble() : double.NaN;
                var xText = Prop(flag, "x") is { } xr ? xr.GetRawText() : "undefined";
                if (string.IsNullOrEmpty(id))
                {
                    if (cutaway != null || completes) problems.Add($"milestone {sceneId}@{xText}: has a screen or completes but no id");
                    continue;
                }
                if (!double.IsFinite(x) || Math.Floor(x) != x) problems.Add($"milestone {sceneId}/{id}: bad column");
                if (completes)
                {
                    finals++;
                    if (cutaway == null) problems.Add($"milestone {sceneId}/{id}: completes but shows no screen");
                }
                flags.Add(new MilestoneFlag(id, double.IsFinite(x) ? (int)x : 0, completes ? true : null));
                if (cutaway is { } c) items.Add(new Item(new StoryTrigger("milestone", sceneId, id), $"milestone {sceneId}/{id}", c, true));
            }
            if (flags.Count > 0)
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var f in flags)
                    if (!ids.Add(f.Id)) problems.Add($"milestone {sceneId}/{f.Id}: id used twice");
                milestones[sceneId] = flags.OrderBy(f => f.X).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
            }
        }
        if (finals > 1) problems.Add($"more than one final milestone ({finals})");

        var attachments = new List<StoryAttachment>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        StoryOpening? opening = null;
        foreach (var item in items)
        {
            var playElement = Prop(item.Attachment, "play");
            var play = playElement is null ? "once" : Str(playElement) ?? playElement.Value.GetRawText();
            if (play is not ("once" or "every")) problems.Add($"{item.Where}: play must be once or every");
            if (item.Trigger is { Kind: not "start" } t && !Id.IsMatch(t.Id ?? "undefined")) problems.Add($"{item.Where}: bad id");
            var screen = S(item.Attachment, "cutaway") ?? "undefined";
            if (!library.ContainsKey(screen)) { problems.Add($"{item.Where}: screen {screen} doesn't exist"); continue; }
            if (!item.Reachable) { problems.Add($"{item.Where}: the exit leads nowhere, so its screen can never show"); continue; }
            used.Add(screen);
            if (item.Trigger is { } trigger) attachments.Add(new StoryAttachment(trigger, screen, play));
            else opening = new StoryOpening(screen, play);
        }
        if (attachments.Count > MaxAttachments) problems.Add($"more than {MaxAttachments} attachments");
        static (int, string, string) Key(StoryTrigger t) => (Array.IndexOf(KindOrder, t.Kind), t.Scene, t.Kind == "start" ? "" : t.Id ?? "");
        attachments = attachments.OrderBy(a => Key(a.Trigger).Item1).ThenBy(a => Key(a.Trigger).Item2, StringComparer.Ordinal)
            .ThenBy(a => Key(a.Trigger).Item3, StringComparer.Ordinal).ToList();
        for (var i = 1; i < attachments.Count; i++)
        {
            var (ka, sa, ia) = Key(attachments[i - 1].Trigger);
            var (kb, sb, ib) = Key(attachments[i].Trigger);
            if (ka == kb && sa == sb && ia == ib) problems.Add($"{attachments[i].Trigger.Kind} {sb}{(ib.Length > 0 ? "/" + ib : "")}: two attachments on one trigger");
        }

        var images = PublishedAssets.ReadImages(payload?["images"]).GroupBy(i => $"{i.Library}\u0000{i.Id}").ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var sounds = PublishedAssets.ReadSounds(payload?["sounds"]).GroupBy(s => s.Id ?? "").ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var screens = new List<StoryScreen>();
        foreach (var id in used.Order(StringComparer.Ordinal))
        {
            var d = library[id];
            var label = $"screen {id}";
            if (!ScreenId.IsMatch(id)) problems.Add($"{label}: bad id");
            var title = S(d, "title") ?? "";
            var blurb = S(d, "blurb") ?? "";
            if (title.Length > MaxTitle) problems.Add($"{label}: title longer than {MaxTitle}");
            if (blurb.Length > MaxBlurb) problems.Add($"{label}: text longer than {MaxBlurb}");
            if (TextProblem(title, false) is { } tp) problems.Add($"{label}: title {tp}");
            if (TextProblem(blurb, true) is { } bp) problems.Add($"{label}: text {bp}");
            StoryImage? image = null;
            var imageRef = Prop(d, "image") is { ValueKind: JsonValueKind.Object } ir ? ir : (JsonElement?)null;
            if (imageRef is { } r)
            {
                var libraryName = S(r, "library") == "creator" ? "creator" : "curated";
                var imageId = S(r, "id") ?? "undefined";
                if (!images.TryGetValue($"{libraryName}\u0000{imageId}", out var source)) problems.Add($"{label}: image {libraryName}:{imageId} isn't in this revision's assets");
                else
                {
                    var expected = VariantKey(source.ContentHash!, r);
                    if (!source.Variants.Any(v => v.Key == expected)) problems.Add($"{label}: image {libraryName}:{imageId} has no rendition {expected}");
                    else image = new StoryImage(libraryName, imageId, expected);
                }
            }
            string? music = null, cue = null;
            foreach (var (field, role) in new[] { ("music", "story-screen-music"), ("cue", "story-screen-cue") })
            {
                if (Prop(d, field) is not { ValueKind: JsonValueKind.Object } reference) continue;
                var soundId = S(reference, "id") ?? "undefined";
                if (!sounds.TryGetValue(soundId, out var sound)) problems.Add($"{label}: {field} {soundId} isn't in this revision's assets");
                else if (!sound.Roles.Contains(role)) problems.Add($"{label}: {field} {soundId} isn't listed as {role}");
                else if (field == "music") music = soundId;
                else cue = soundId;
            }
            if (Prop(d, "transition") is { } transition && Str(transition) != "fade") problems.Add($"{label}: transition must be fade");
            var publishedTitle = title.Trim().Length > 0 ? title : null;
            var publishedBlurb = blurb.Trim().Length > 0 ? blurb : null;
            if (publishedTitle is null && publishedBlurb is null && imageRef is null) problems.Add($"{label}: has no title, text or image");
            screens.Add(new StoryScreen(id, publishedTitle, publishedBlurb, image, music, cue, "fade"));
        }
        if (problems.Count > 0) return new BuiltStoryScreens(null, new Dictionary<string, IReadOnlyList<MilestoneFlag>>(), problems);
        var result = attachments.Count > 0 || opening != null ? new StoryScreens(screens, opening, attachments) : null;
        return new BuiltStoryScreens(result, milestones, []);
    }

    /// <summary>
    /// What only the server can check, against the built revision: every attached arrival, exit and milestone exists in
    /// the published scene, and an exit with a screen still has a destination after scene links are resolved.
    /// </summary>
    internal static IReadOnlyList<string> RevisionProblems(BuiltStoryScreens built, WorldDefinition world)
    {
        var problems = new List<string>();
        var scenes = world.Scenes.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var attachment in built.Screens?.Attachments ?? [])
        {
            var t = attachment.Trigger;
            if (!scenes.TryGetValue(t.Scene, out var scene)) { problems.Add($"{t.Kind} {t.Scene}: the scene is not in this revision"); continue; }
            var exists = t.Kind switch
            {
                "start" => true,
                "arrival" => scene.Arrivals?.Any(a => a.Id == t.Id) == true,
                "exit" => scene.Exits?.Any(e => e.Id == t.Id && e.To != null) == true,
                "milestone" => built.Milestones.TryGetValue(t.Scene, out var flags) && flags.Any(f => f.Id == t.Id && scene.Checkpoints?.Any(c => c.X == f.X) == true),
                _ => false,
            };
            if (!exists) problems.Add($"{t.Kind} {t.Scene}/{t.Id}: not in this revision's scene");
        }
        return problems;
    }

    /// <summary>The world with its Story Screens and each scene's milestones set (unchanged when there are none).</summary>
    internal static WorldDefinition Apply(WorldDefinition world, BuiltStoryScreens built)
    {
        if (built.Screens is null && built.Milestones.Count == 0) return world;
        var scenes = world.Scenes.Select(scene => built.Milestones.TryGetValue(scene.Id, out var flags) ? scene with { Milestones = flags } : scene).ToList();
        return world with { Scenes = scenes, StoryScreens = built.Screens };
    }
}
