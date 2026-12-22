using System.Text.Json;
using System.Text.Json.Serialization;

namespace KingdomStack.World;

/// <summary>
/// A scene's generation settings from Studio (Phase 4a): the scene document's scene.generation
/// (ks-game-editor schemas/content/scene.schema.json). Every value is checked before publishing, so a
/// bad save gives the creator a clear message instead of a broken world.
/// </summary>
public sealed partial record SceneGenerationSettings(
    int Seed,
    string Biome,
    IntendedArea? IntendedArea,
    IReadOnlyList<StampRule> Rules,
    IReadOnlyList<ErasedCell>? Erased = null,
    IReadOnlyList<SuppressedStamp>? Suppressed = null,
    IReadOnlyList<LibraryStamp>? Stamps = null,
    PlayerStart? Start = null,
    IReadOnlyList<DecorationRule>? Decorations = null,
    IReadOnlyList<PlayerStart>? Checkpoints = null,
    IReadOnlyList<ArrivalPoint>? Arrivals = null,
    IReadOnlyList<SceneExit>? Exits = null,
    string? PlacementVersion = null)
{
    public const int MaxSeed = 0x3fffffff;
    public const int MaxCheckpoints = 32;
    public const int MaxArrivals = 16;
    public const int MaxExits = 16;
    public const int MaxLinkNameLength = 40;
    [System.Text.RegularExpressions.GeneratedRegex("^arrival-[A-Za-z0-9_-]{1,64}$")]
    private static partial System.Text.RegularExpressions.Regex ArrivalId();
    [System.Text.RegularExpressions.GeneratedRegex("^exit-[A-Za-z0-9_-]{1,64}$")]
    private static partial System.Text.RegularExpressions.Regex ExitId();
    public const int MaxRules = 20;
    public const int MaxAbsX = 640_000;
    public const int MaxSpacing = 10_000;
    public const int MinRepeat = 16;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// The stack stamps the rules use (Phase 4d), so the caller can load them from the creator's library
    /// before parsing. Unreadable settings give an empty list; <see cref="Parse"/> reports the problem.
    /// </summary>
    public static IReadOnlyList<string> StackStampIds(JsonElement element)
    {
        try
        {
            return (element.Deserialize<Input>(Json)?.Rules ?? [])
                .Select(rule => rule.Stamp)
                .Where(LibraryStamps.IsStackStampId)
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .Take(MaxRules)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Parses and checks the settings. Throws <see cref="PublishException"/> naming the scene. Rules for
    /// stack stamps need the stamp in <paramref name="stackStamps"/>.
    /// </summary>
    public static SceneGenerationSettings Parse(JsonElement element, string sceneName, IReadOnlyDictionary<string, StackStampSource>? stackStamps = null)
    {
        Input? input;
        try
        {
            input = element.Deserialize<Input>(Json);
        }
        catch (JsonException)
        {
            throw new PublishException($"Scene \"{sceneName}\" has generation settings that can't be read.");
        }
        if (input is null)
        {
            throw new PublishException($"Scene \"{sceneName}\" has empty generation settings.");
        }

        void Fail(string message) => throw new PublishException($"Scene \"{sceneName}\": {message}");

        if (input.PlacementVersion is not (null or PlacementPlan.Version))
            Fail("unknown placement version. Choose a supported scene version.");
        bool upgraded = input.PlacementVersion == PlacementPlan.Version;
        if (input.Seed is not { } seed || seed < 0 || seed > MaxSeed)
        {
            Fail($"the seed must be a whole number from 0 to {MaxSeed}.");
        }
        var biome = input.Biome ?? "forest";
        if (biome != "forest")
        {
            Fail($"the {biome} biome isn't available yet.");
        }

        IntendedArea? area = null;
        if (input.IntendedArea is { } a)
        {
            if (a.EndX <= a.StartX)
            {
                Fail("the intended area must end to the right of where it starts.");
            }
            if (a.FadeWidth < 1)
            {
                Fail("the fog distance must be at least 1 tile.");
            }
            if (Math.Abs((long)a.StartX) > MaxAbsX || Math.Abs((long)a.EndX) > MaxAbsX || a.FadeWidth > MaxAbsX)
            {
                Fail($"the intended area must stay within {MaxAbsX:N0} tiles of the start.");
            }
            area = new IntendedArea(a.StartX, a.EndX, a.FadeWidth);
        }

        var rules = new List<StampRule>();
        var library = new List<LibraryStamp>();
        var inputRules = input.Rules ?? [];
        if (inputRules.Count > MaxRules)
        {
            Fail($"a scene can have at most {MaxRules} stamp rules.");
        }
        foreach (var rule in inputRules)
        {
            if (rule.Fit is not { } fit || !Enum.IsDefined(fit))
            {
                Fail($"{rule.Stamp} needs a fit (Gap, FlatBackground or FlatMain).");
            }
            var stampId = TestStamps.All.FirstOrDefault(candidate => candidate.Id == rule.Stamp)?.Id;
            if (stampId is null && LibraryStamps.IsStackStampId(rule.Stamp))
            {
                // Phase 4d: a stack stamp from the creator's library, on the rule's layer.
                if (stackStamps is null || !stackStamps.TryGetValue(rule.Stamp!, out var source))
                {
                    Fail($"the stack stamp \"{rule.Stamp}\" isn't in your library. Remove its rule or pick another stamp.");
                }
                var layer = rule.Layer ?? LibraryStamps.DefaultLayer(fit);
                if (!SceneEdits.IsLayer(layer))
                {
                    Fail($"the stack stamp \"{source!.Name}\" names an unknown layer \"{layer}\".");
                }
                var existing = library.FirstOrDefault(stamp => stamp.Id == rule.Stamp);
                if (existing == null)
                    library.Add(LibraryStamps.FromStackStamp(source!, layer, sceneName));
                else if (!upgraded)
                    Fail($"the stack stamp \"{source!.Name}\" has more than one rule.");
                else if (existing.Layer != layer)
                    Fail($"rules for \"{source!.Name}\" must agree on the stamp layer.");
                stampId = rule.Stamp;
            }
            if (stampId is null)
            {
                Fail($"the stamp \"{rule.Stamp}\" can't be generated yet.");
            }
            if (rule.Chance is not (>= 0 and <= 1))
            {
                Fail($"{rule.Stamp}: the chance must be between 0 and 1.");
            }
            if (rule.SameStampSpacing is not (>= 0 and <= MaxSpacing) || rule.AnyStampSpacing is not (>= 0 and <= MaxSpacing))
            {
                Fail($"{rule.Stamp}: spacing must be between 0 and {MaxSpacing:N0} tiles.");
            }
            var edgeMin = rule.EdgeMin ?? 0;
            var edgeMax = rule.EdgeMax ?? 1;
            if (edgeMin is < 0 or > 1 || edgeMax is < 0 or > 1 || edgeMin > edgeMax)
            {
                Fail($"{rule.Stamp}: the edge range must be within 0 to 1, smallest first.");
            }
            var repeat = rule.RepeatPastEdge ?? 0;
            if (repeat != 0 && (repeat < MinRepeat || repeat > MaxAbsX))
            {
                Fail($"{rule.Stamp}: it can return every {MinRepeat} to {MaxAbsX:N0} tiles, or 0 for never.");
            }
            var required = rule.Required ?? false;
            if (required && area is null)
            {
                Fail($"{rule.Stamp} is required, so the scene needs an intended area.");
            }
            if (!upgraded && (rule.GuaranteedRepeatsPerSide != null || rule.ContinueNaturally != null))
                Fail("choose the planned scene version before configuring guaranteed repeats.");
            if (upgraded)
            {
                if (required && rule.GuaranteedRepeatsPerSide is not >= 0)
                    Fail($"{rule.Stamp}: choose a nonnegative repeat count per side, including zero for center only.");
                if (!required && (rule.GuaranteedRepeatsPerSide != null || rule.ContinueNaturally == true))
                    Fail($"{rule.Stamp}: only required rules have guaranteed or continuing returns.");
                if (repeat == 0 && (rule.GuaranteedRepeatsPerSide > 0 || rule.ContinueNaturally == true))
                    Fail($"{rule.Stamp}: choose an interval for repeat placements.");
            }
            rules.Add(new StampRule(
                stampId!,
                [biome],
                rule.Fit!.Value,
                rule.SameStampSpacing!.Value,
                rule.AnyStampSpacing!.Value,
                rule.Chance!.Value,
                edgeMin,
                edgeMax,
                required,
                repeat,
                rule.GuaranteedRepeatsPerSide,
                rule.ContinueNaturally ?? false));
        }

        // Phase 4c: cells erased with Erase Generated, and generated stamps removed.
        var erased = new List<ErasedCell>();
        foreach (var (layer, cells) in input.Erased ?? [])
        {
            if (!SceneEdits.IsLayer(layer))
            {
                Fail($"erased tiles name an unknown layer \"{layer}\".");
            }
            foreach (var cell in cells ?? [])
            {
                if (cell is not { Length: 2 } || cell[1] is < 0 or >= ChunkLayout.Height || Math.Abs((long)cell[0]) > MaxAbsX)
                {
                    Fail("an erased tile is outside the world.");
                }
                erased.Add(new ErasedCell(layer, cell![0], cell[1]));
            }
        }
        if (erased.Count > SceneEdits.MaxErased)
        {
            Fail($"at most {SceneEdits.MaxErased:N0} generated tiles can be erased.");
        }
        var suppressed = new List<SuppressedStamp>();
        foreach (var stamp in input.Suppressed ?? [])
        {
            if (string.IsNullOrWhiteSpace(stamp.Stamp) || stamp.Stamp.Length > 100 || stamp.X is not { } x || Math.Abs((long)x) > MaxAbsX)
            {
                Fail("a removed stamp needs a stamp ID and an x position inside the world.");
            }
            suppressed.Add(new SuppressedStamp(stamp.Stamp!, stamp.X!.Value));
        }
        if (suppressed.Count > SceneEdits.MaxSuppressed)
        {
            Fail($"at most {SceneEdits.MaxSuppressed:N0} generated stamps can be removed.");
        }

        PlayerStart? start = null;
        if (input.Start is { } s)
        {
            if (s.X is not { } startX || Math.Abs((long)startX) > MaxAbsX)
            {
                Fail($"the player start needs a column within {MaxAbsX:N0} tiles of the middle.");
            }
            if (s.Y is { } startY && startY is < 0 or >= ChunkLayout.Height)
            {
                Fail($"the player start must be inside the world (rows 0 to -{ChunkLayout.Height - 1} in Studio).");
            }
            start = new PlayerStart(s.X!.Value, s.Y);
        }

        // Milestone flags: where defeated players come back once they've reached one. One per column.
        List<PlayerStart>? checkpoints = null;
        if (input.Checkpoints is { Count: > 0 } inputCheckpoints)
        {
            if (inputCheckpoints.Count > MaxCheckpoints)
            {
                Fail($"a scene can have at most {MaxCheckpoints} milestone flags.");
            }
            var columns = new HashSet<int>();
            checkpoints = [];
            foreach (var c in inputCheckpoints)
            {
                if (c.X is not { } checkpointX || Math.Abs((long)checkpointX) > MaxAbsX)
                {
                    Fail($"a milestone flag needs a column within {MaxAbsX:N0} tiles of the middle.");
                }
                if (c.Y is { } checkpointY && checkpointY is < 0 or >= ChunkLayout.Height)
                {
                    Fail($"milestone flags must be inside the world (rows 0 to -{ChunkLayout.Height - 1} in Studio).");
                }
                if (columns.Add(c.X!.Value))
                {
                    checkpoints.Add(new PlayerStart(c.X!.Value, c.Y));
                }
            }
            checkpoints.Sort((a, b) => a.X.CompareTo(b.X));
        }
        // Decorations: absent means the defaults; an empty list turns them off.
        List<DecorationRule>? decorations = null;
        if (input.Decorations is { } inputDecorations)
        {
            if (inputDecorations.Count > MaxRules)
            {
                Fail($"a scene can have at most {MaxRules} decoration rules.");
            }
            decorations = [];
            foreach (var d in inputDecorations)
            {
                if (d.Decoration is not { } id || !BuiltInDecorations.Ids.Contains(id))
                {
                    Fail($"the decoration \"{d.Decoration}\" isn't available yet.");
                }
                var chance = d.Chance ?? 0.5;
                var spacing = d.Spacing ?? 4;
                var zMin = d.ZMin ?? 9;
                var zMax = d.ZMax ?? zMin;
                var scaleMin = d.ScaleMin ?? 1;
                var scaleMax = d.ScaleMax ?? scaleMin;
                if (chance is < 0 or > 1 || spacing is < 1 or > 1000)
                {
                    Fail($"{id}: the chance must be 0 to 1 and the spacing 1 to 1,000 tiles.");
                }
                if (zMin is < -30 or > 20 || zMax is < -30 or > 20 || zMin > zMax)
                {
                    Fail($"{id}: the distance must be from -30 to 20 tiles, nearest first.");
                }
                if (scaleMin is < 0.1 or > 5 || scaleMax is < 0.1 or > 5 || scaleMin > scaleMax)
                {
                    Fail($"{id}: the size must be from 0.1 to 5, smallest first.");
                }
                if (d.ClusterMax is { } clusterMax && clusterMax is < 1 or > 8)
                {
                    Fail($"{id}: clusters can be 1 to 8 tiles.");
                }
                decorations.Add(new DecorationRule(id!, chance, spacing, zMin, zMax, scaleMin, scaleMax,
                    d.OnGround == true ? true : null, d.OnGround == true ? d.ClusterMax ?? 1 : null));
            }
        }

        // Scene links (#92): named arrival points, and exit thresholds that lead to another scene's
        // arrival point. References are IDs (scene IDs and arrival IDs), never names, so renames are safe.
        // Whether a link's target exists is checked across scenes when publishing (a warning, not an error).
        List<ArrivalPoint>? arrivals = null;
        if (input.Arrivals is { Count: > 0 } inputArrivals)
        {
            if (inputArrivals.Count > MaxArrivals)
            {
                Fail($"a scene can have at most {MaxArrivals} arrival points.");
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            arrivals = [];
            foreach (var arrival in inputArrivals)
            {
                if (arrival.Id is not { } arrivalId || !ArrivalId().IsMatch(arrivalId) || !ids.Add(arrivalId))
                {
                    Fail("each arrival point needs its own ID (arrival-...).");
                }
                var arrivalName = arrival.Name?.Trim();
                if (string.IsNullOrEmpty(arrivalName) || arrivalName.Length > MaxLinkNameLength)
                {
                    Fail($"each arrival point needs a name of 1 to {MaxLinkNameLength} characters.");
                }
                if (arrival.X is not { } arrivalX || Math.Abs((long)arrivalX) > MaxAbsX)
                {
                    Fail($"an arrival point needs a column within {MaxAbsX:N0} tiles of the middle.");
                }
                if (arrival.Y is { } arrivalY && arrivalY is < 0 or >= ChunkLayout.Height)
                {
                    Fail($"arrival points must be inside the world (rows 0 to -{ChunkLayout.Height - 1} in Studio).");
                }
                arrivals.Add(new ArrivalPoint(arrival.Id!, arrivalName!, arrival.X!.Value, arrival.Y));
            }
        }
        List<SceneExit>? exits = null;
        if (input.Exits is { Count: > 0 } inputExits)
        {
            if (inputExits.Count > MaxExits)
            {
                Fail($"a scene can have at most {MaxExits} exits.");
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var columns = new HashSet<int>();
            exits = [];
            foreach (var e in inputExits)
            {
                if (e.Id is not { } exitId || !ExitId().IsMatch(exitId) || !ids.Add(exitId))
                {
                    Fail("each exit needs its own ID (exit-...).");
                }
                if (e.X is not { } exitX || Math.Abs((long)exitX) > MaxAbsX)
                {
                    Fail($"an exit needs a column within {MaxAbsX:N0} tiles of the middle.");
                }
                if (!columns.Add(e.X!.Value))
                {
                    Fail($"two exits are in column {e.X}; a scene has at most one per column.");
                }
                SceneLink? to = null;
                if (e.To is { } link)
                {
                    if (link.Scene is not { } targetScene || !SceneIds.IsValid(targetScene) || link.Arrival is not { } targetArrival || !ArrivalId().IsMatch(targetArrival))
                    {
                        Fail("an exit's destination needs a scene ID and an arrival point ID.");
                    }
                    to = new SceneLink(link.Scene!, link.Arrival!);
                }
                exits.Add(new SceneExit(e.Id!, e.X!.Value, to));
            }
            exits.Sort((left, right) => left.X.CompareTo(right.X));
        }

        return new SceneGenerationSettings(input.Seed!.Value, biome, area, rules, erased, suppressed, library.Count == 0 ? null : library, start, decorations, checkpoints, arrivals, exits, input.PlacementVersion);
    }

    private sealed record Input(
        int? Seed,
        string? Biome,
        AreaInput? IntendedArea,
        List<RuleInput>? Rules,
        Dictionary<string, List<int[]>?>? Erased,
        List<SuppressedInput>? Suppressed,
        StartInput? Start,
        List<DecorationInput>? Decorations,
        List<StartInput>? Checkpoints = null,
        List<ArrivalInput>? Arrivals = null,
        List<ExitInput>? Exits = null,
        string? PlacementVersion = null);

    private sealed record ArrivalInput(string? Id, string? Name, int? X, int? Y);

    private sealed record ExitInput(string? Id, int? X, LinkInput? To);

    private sealed record LinkInput(string? Scene, string? Arrival);

    private sealed record DecorationInput(string? Decoration, double? Chance, int? Spacing, double? ZMin, double? ZMax, double? ScaleMin, double? ScaleMax, bool? OnGround, int? ClusterMax);

    private sealed record StartInput(int? X, int? Y);

    private sealed record SuppressedInput(string? Stamp, int? X);

    private sealed record AreaInput(int StartX, int EndX, int FadeWidth);

    private sealed record RuleInput(
        string? Stamp,
        StampFit? Fit,
        int? SameStampSpacing,
        int? AnyStampSpacing,
        double? Chance,
        double? EdgeMin,
        double? EdgeMax,
        bool? Required,
        int? RepeatPastEdge,
        string? Layer,
        int? GuaranteedRepeatsPerSide,
        bool? ContinueNaturally);
}
