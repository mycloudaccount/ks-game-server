using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KingdomStack.World;

/// <summary>
/// The exact canonical text of published Story Screens and milestones: the C# twin of Patches'
/// `canonicalPublishedText` (apps/studio/src/models/cutaways/published.ts at editor `68021ea`). No whitespace; keys in
/// the written order; optional keys left out; strings as UTF-8 with only \" \\ and \n escaped (the builder refuses
/// every other control character and lone surrogates, so no other escape can arise).
/// </summary>
public static class StoryScreensText
{
    public static string Of(StoryScreens value)
    {
        var b = new StringBuilder();
        b.Append("{\"screens\":[").AppendJoin(',', value.Screens.Select(Screen)).Append(']');
        if (value.Opening is { } opening) b.Append(",\"opening\":{\"screen\":").Append(Str(opening.Screen)).Append(",\"play\":").Append(Str(opening.Play)).Append('}');
        b.Append(",\"attachments\":[").AppendJoin(',', value.Attachments.Select(a =>
            $"{{\"trigger\":{Trigger(a.Trigger)},\"screen\":{Str(a.Screen)},\"play\":{Str(a.Play)}}}")).Append("]}");
        return b.ToString();
    }

    public static string Of(IReadOnlyList<MilestoneFlag> flags) =>
        "[" + string.Join(",", flags.Select(m => $"{{\"id\":{Str(m.Id)},\"x\":{m.X}{(m.Completes == true ? ",\"completes\":true" : "")}}}")) + "]";

    private static string Screen(StoryScreen s)
    {
        var parts = new List<string> { $"\"id\":{Str(s.Id)}" };
        if (s.Title != null) parts.Add($"\"title\":{Str(s.Title)}");
        if (s.Blurb != null) parts.Add($"\"blurb\":{Str(s.Blurb)}");
        if (s.Image is { } i) parts.Add($"\"image\":{{\"library\":{Str(i.Library)},\"id\":{Str(i.Id)},\"variant\":{Str(i.Variant)}}}");
        if (s.Music != null) parts.Add($"\"music\":{Str(s.Music)}");
        if (s.Cue != null) parts.Add($"\"cue\":{Str(s.Cue)}");
        parts.Add($"\"transition\":{Str(s.Transition)}");
        return "{" + string.Join(",", parts) + "}";
    }

    private static string Trigger(StoryTrigger t) =>
        $"{{\"kind\":{Str(t.Kind)},\"scene\":{Str(t.Scene)}{(t.Kind == "start" ? "" : $",\"id\":{Str(t.Id ?? "")}")}}}";

    /// <summary>A JSON string with only the escapes this format allows.</summary>
    public static string Str(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";
}

/// <summary>Writes StoryScreens as its canonical text (so the version hash covers exactly those bytes) and reads it back.</summary>
public sealed class StoryScreensJson : JsonConverter<StoryScreens>
{
    public override void Write(Utf8JsonWriter writer, StoryScreens value, JsonSerializerOptions options) =>
        writer.WriteRawValue(StoryScreensText.Of(value), skipInputValidation: false);

    public override StoryScreens Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var screens = root.GetProperty("screens").EnumerateArray().Select(s => new StoryScreen(S(s, "id")!, S(s, "title"), S(s, "blurb"),
            s.TryGetProperty("image", out var i) ? new StoryImage(S(i, "library")!, S(i, "id")!, S(i, "variant")!) : null,
            S(s, "music"), S(s, "cue"), S(s, "transition")!)).ToList();
        var opening = root.TryGetProperty("opening", out var o) ? new StoryOpening(S(o, "screen")!, S(o, "play")!) : null;
        var attachments = root.GetProperty("attachments").EnumerateArray().Select(a =>
        {
            var t = a.GetProperty("trigger");
            return new StoryAttachment(new StoryTrigger(S(t, "kind")!, S(t, "scene")!, S(t, "id")), S(a, "screen")!, S(a, "play")!);
        }).ToList();
        return new StoryScreens(screens, opening, attachments);
    }
}

/// <summary>Writes effects v1 as its canonical text and reads the stored text back unchanged.</summary>
public sealed class PublishedEffectsJson : JsonConverter<PublishedEffectsText>
{
    public override void Write(Utf8JsonWriter writer, PublishedEffectsText value, JsonSerializerOptions options) =>
        writer.WriteRawValue(value.Text, skipInputValidation: false);

    public override PublishedEffectsText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return new PublishedEffectsText(document.RootElement.GetRawText());
    }
}

/// <summary>Writes a scene's milestones as their canonical text and reads them back.</summary>
public sealed class MilestonesJson : JsonConverter<IReadOnlyList<MilestoneFlag>>
{
    public override void Write(Utf8JsonWriter writer, IReadOnlyList<MilestoneFlag> value, JsonSerializerOptions options) =>
        writer.WriteRawValue(StoryScreensText.Of(value), skipInputValidation: false);

    public override IReadOnlyList<MilestoneFlag> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        return document.RootElement.EnumerateArray().Select(m => new MilestoneFlag(m.GetProperty("id").GetString()!, m.GetProperty("x").GetInt32(),
            m.TryGetProperty("completes", out var c) && c.ValueKind == JsonValueKind.True ? true : null)).ToList();
    }
}
