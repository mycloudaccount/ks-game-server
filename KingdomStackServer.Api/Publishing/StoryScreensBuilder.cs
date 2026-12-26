using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KingdomStack.World;

namespace KingdomStackServer.Api.Publishing;

// #166 Story Screens in a published world, built by the server with the rules Patches confirmed on #153 (her #174
// `9c44597`/`a279bbf`): only used screens (the opening and attached ones) are published, without the creator-only
// name; `play` is always written; the image is exactly the pinned variant for that use; triggers are stable ids
// (start/scene, arrival, exit, milestone by flag id), never positions; the final milestone is stable, attached and
// unique; an exit's screen needs a destination; a used screen needs a title, text or image. Every problem is listed.

internal sealed record BuiltStoryScreens(StoryScreens? Screens, IReadOnlyDictionary<int, IReadOnlyList<MilestoneFlag>> Milestones, IReadOnlyList<string> Problems);

internal static class StoryScreensBuilder
{
    internal const int MaxScreens = 24, MaxAttachments = 256, MaxTitle = 80, MaxBlurb = 280;
    private static readonly Regex ScreenId = new("^cutaway-[A-Za-z0-9_-]{1,64}\\z");
    private static readonly Regex FlagId = new("^[A-Za-z0-9._-]{1,80}\\z");

    private static JsonElement? Prop(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? element, string name) =>
        element is { } e && Prop(e, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? Int(JsonElement? element, string name) =>
        element is { } e && Prop(e, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : null;

    /// <summary>
    /// The world's Story Screens and milestones from the save (scenes in the same order as <paramref name="world"/>'s),
    /// checked against the built world and the pinned assets payload.
    /// </summary>
    internal static BuiltStoryScreens Build(JsonElement save, WorldDefinition world, BuiltAssets assets)
    {
        var problems = new List<string>();
        var screens = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var game = Prop(save, "game");
        if (game is { } g && Prop(g, "cutaways") is { ValueKind: JsonValueKind.Array } list)
            foreach (var screen in list.EnumerateArray())
                if (Text(screen, "id") is { } id && ScreenId.IsMatch(id) && !screens.TryAdd(id, screen))
                    problems.Add($"Two story screens have the id {id}.");
        var used = new SortedSet<string>(StringComparer.Ordinal);
        string? Play(JsonElement attachment, string where)
        {
            var play = Text(attachment, "play") ?? "once";
            if (play is "once" or "every") return play;
            problems.Add($"{where}: play must be once or every.");
            return null;
        }
        string? Screen(JsonElement? attachment, string where)
        {
            if (attachment is not { ValueKind: JsonValueKind.Object } a) return null;
            if (Text(a, "cutaway") is not { } id || !screens.ContainsKey(id)) { problems.Add($"{where} shows a story screen that does not exist."); return null; }
            used.Add(id);
            return id;
        }

        StoryOpening? opening = null;
        if (game is { } gg && Prop(gg, "opening") is { ValueKind: JsonValueKind.Object } openingRef && Screen(openingRef, "The opening") is { } openingId && Play(openingRef, "The opening") is { } openingPlay)
            opening = new StoryOpening(openingId, openingPlay);

        var attachments = new List<StoryAttachment>();
        var milestones = new Dictionary<int, IReadOnlyList<MilestoneFlag>>();
        var finals = new List<string>();
        var savedScenes = Prop(save, "scenes") is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(s => Prop(s, "document") is { ValueKind: JsonValueKind.Object }).ToList() : [];
        for (var index = 0; index < savedScenes.Count && index < world.Scenes.Count; index++)
        {
            var scene = world.Scenes[index];
            var generation = Prop(savedScenes[index], "scene") is { } body ? Prop(body, "generation") : null;
            if (generation is not { } gen) continue;
            void Attach(JsonElement? marker, string kind, string? id, string where)
            {
                if (marker is not { } m || Prop(m, "cutaway") is not { ValueKind: JsonValueKind.Object } attachment) return;
                if (Screen(attachment, where) is { } screen && Play(attachment, where) is { } play)
                    attachments.Add(new StoryAttachment(new StoryTrigger(kind, scene.Id, id), screen, play));
            }
            Attach(Prop(gen, "start"), "start", null, $"The start of {scene.Id}");
            if (Prop(gen, "arrivals") is { ValueKind: JsonValueKind.Array } arrivals)
                foreach (var arrival in arrivals.EnumerateArray())
                {
                    var id = Text(arrival, "id");
                    if (Prop(arrival, "cutaway") is { ValueKind: JsonValueKind.Object } && (id is null || scene.Arrivals?.Any(a => a.Id == id) != true))
                    { problems.Add($"An arrival point in {scene.Id} shows a story screen but is not in the published scene."); continue; }
                    Attach(arrival, "arrival", id, $"The arrival point {id} in {scene.Id}");
                }
            if (Prop(gen, "exits") is { ValueKind: JsonValueKind.Array } exits)
                foreach (var exit in exits.EnumerateArray())
                {
                    var id = Text(exit, "id");
                    if (Prop(exit, "cutaway") is not { ValueKind: JsonValueKind.Object }) continue;
                    // Refused, not dropped: a screen on an exit with no destination could never play (Studio warns the same).
                    if (id is null || scene.Exits?.FirstOrDefault(e => e.Id == id) is not { To: not null })
                    { problems.Add($"The exit {id ?? "(no id)"} in {scene.Id} shows a story screen but leads nowhere."); continue; }
                    Attach(exit, "exit", id, $"The exit {id} in {scene.Id}");
                }
            var flags = new List<MilestoneFlag>();
            if (Prop(gen, "checkpoints") is { ValueKind: JsonValueKind.Array } checkpoints)
                foreach (var flag in checkpoints.EnumerateArray())
                {
                    var id = Text(flag, "id");
                    var attached = Prop(flag, "cutaway") is { ValueKind: JsonValueKind.Object };
                    var completes = Prop(flag, "completes") is { ValueKind: JsonValueKind.True };
                    if (!attached && !completes) continue;
                    if (id is null || !FlagId.IsMatch(id)) { problems.Add($"A milestone flag in {scene.Id} shows a story screen or is final but has no stable id."); continue; }
                    if (Int(flag, "x") is not { } x || scene.Checkpoints?.Any(c => c.X == x) != true) { problems.Add($"The milestone flag {id} in {scene.Id} is not in the published scene."); continue; }
                    if (completes && !attached) problems.Add($"The final milestone {id} in {scene.Id} doesn't show a story screen.");
                    if (completes) finals.Add($"{scene.Id}/{id}");
                    if (flags.Any(f => f.Id == id)) { problems.Add($"Two milestone flags in {scene.Id} have the id {id}."); continue; }
                    flags.Add(new MilestoneFlag(id, x, completes ? true : null));
                    Attach(flag, "milestone", id, $"The milestone flag {id} in {scene.Id}");
                }
            if (flags.Count > 0) milestones[index] = flags.OrderBy(f => f.X).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        }
        if (finals.Count > 1) problems.Add($"A world has at most one final milestone; this has {finals.Count} ({string.Join(", ", finals)}).");

        if (used.Count > MaxScreens) problems.Add($"A world can publish at most {MaxScreens} story screens; this uses {used.Count}.");
        if (attachments.Count > MaxAttachments) problems.Add($"A world can attach story screens at most {MaxAttachments} times; this has {attachments.Count}.");

        var payload = assets.Text is { } text ? JsonNode.Parse(text) : null;
        var variants = payload is null ? [] : PublishedAssets.ReadImages(payload["images"])
            .SelectMany(i => i.Variants.Select(v => (i.Library, i.Id, v.Key))).ToHashSet();
        var sounds = payload is null ? [] : PublishedAssets.ReadSounds(payload["sounds"])
            .SelectMany(s => s.Roles.Select(r => (s.Id, r))).ToHashSet();
        var published = new List<StoryScreen>();
        foreach (var id in used)
        {
            var screen = screens[id];
            var title = Text(screen, "title");
            var blurb = Text(screen, "blurb");
            if (title is { Length: > MaxTitle }) problems.Add($"Story screen {id}: the title is longer than {MaxTitle} characters.");
            if (blurb is { Length: > MaxBlurb }) problems.Add($"Story screen {id}: the text is longer than {MaxBlurb} characters.");
            StoryImage? image = null;
            if (Prop(screen, "image") is { ValueKind: JsonValueKind.Object } imageRef)
            {
                // The one expected key for this use, recomputed from the pinned payload: library, id and framing must match exactly.
                var library = Text(imageRef, "library") is "cutaways" ? "curated" : Text(imageRef, "library");
                var imageId = Text(imageRef, "id");
                var expected = PublishedAssetsSources.VariantFor(Text(imageRef, "fit"), Prop(imageRef, "focus"));
                var match = variants.Where(v => v.Library == library && v.Id == imageId && expected != null && v.Key.EndsWith(expected, StringComparison.Ordinal)).ToList();
                if (match.Count != 1) problems.Add($"Story screen {id}: its picture is not pinned at this framing.");
                else image = new StoryImage(library!, imageId!, match[0].Key);
            }
            var music = Text(Prop(screen, "music"), "id");
            var cue = Text(Prop(screen, "cue"), "id");
            if (music != null && !sounds.Contains((music, "story-screen-music"))) problems.Add($"Story screen {id}: its music is not pinned.");
            if (cue != null && !sounds.Contains((cue, "story-screen-cue"))) problems.Add($"Story screen {id}: its button sound is not pinned.");
            var transition = Text(screen, "transition");
            if (transition is not (null or "fade")) problems.Add($"Story screen {id}: the transition must be fade.");
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(blurb) && image is null && Prop(screen, "image") is null)
                problems.Add($"Story screen {id} is used but has no title, text or image.");
            published.Add(new StoryScreen(id, string.IsNullOrEmpty(title) ? null : title, string.IsNullOrEmpty(blurb) ? null : blurb, image, music, cue, transition));
        }
        if (problems.Count > 0) return new BuiltStoryScreens(null, new Dictionary<int, IReadOnlyList<MilestoneFlag>>(), problems.Distinct().ToList());
        var sorted = attachments.OrderBy(a => a.Trigger.Kind, StringComparer.Ordinal).ThenBy(a => a.Trigger.Scene, StringComparer.Ordinal)
            .ThenBy(a => a.Trigger.Id ?? "", StringComparer.Ordinal).ToList();
        var result = used.Count == 0 ? null : new StoryScreens(published, opening, sorted);
        return new BuiltStoryScreens(result, milestones, []);
    }

    /// <summary>The world with its Story Screens and milestones set (unchanged when there are none).</summary>
    internal static WorldDefinition Apply(WorldDefinition world, BuiltStoryScreens built)
    {
        if (built.Screens is null && built.Milestones.Count == 0) return world;
        var scenes = world.Scenes.Select((scene, index) => built.Milestones.TryGetValue(index, out var flags) ? scene with { Milestones = flags } : scene).ToList();
        return world with { Scenes = scenes, StoryScreens = built.Screens };
    }
}
