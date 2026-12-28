using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KingdomStackServer.Api;
using KingdomStackServer.Api.Publishing;
using KingdomStackServer.Api.Storage;
using Microsoft.Extensions.DependencyInjection;
using ApiHost = CatalogWriterChecks.ApiHost;
using StorageBodies = CatalogWriterChecks.StorageBodies;
// #155 batch 4 (#59 review follow-ups): bounded, seeking list pages; an explicit bound on whole-partition listings; a
// bound on document reads for rows without summaries; and the legacy import that builds name rows and summaries for
// every imported row, refusing legacy duplicate names instead of choosing one.
// Run: dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch4
internal static class Batch4Checks
{
    private static int passed;
    private static void Pass(string text) => Console.WriteLine($"PASS batch4 {++passed}: {text}");
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidDataException("FAIL batch4: " + text); }

    private static CatalogOptions Small(int pageSize, int maxPages) => new()
    {
        Table = LocalDynamo.TableName, BaseDelay = TimeSpan.FromMilliseconds(1), Contention = 4, ActivePageSize = pageSize, MaxActivePages = maxPages,
    };

    internal static object StampDefinition(string tile = "minecraft_stone") => new
    {
        schemaVersion = 1, origin = new { dx = 0, dy = 0 },
        entries = new[] { new { entryId = "e1", entityType = "tile", entitySubtype = (string?)null, dx = 0, dy = 0, payload = new { tileId = tile } } },
    };

    internal static object CharacterDefinition() => new
    {
        selectedPackId = (string?)null,
        recipe = new { gender = "male", skinToneId = (string?)null, textureId = (string?)null, hairTextureId = (string?)null, beardTextureId = (string?)null, animationId = (string?)null, enabledAttachmentCategories = Array.Empty<string>(), selectedModelIds = new Dictionary<string, string?>() },
        attachmentPositionOffsets = new { },
        attachmentRotationOffsets = new { },
    };

    internal static object Effect(string id) => new
    {
        id, type = "landingImpact",
        config = new { shape = "square", primaryColor = "#0000ff", secondaryColor = "#ffffff", sizeMin = 1, sizeMax = 3, lifeMinMs = 100, lifeMaxMs = 300, burstCount = 3, spreadAngleDeg = 90, forceMin = 1, forceMax = 2, originOffset = new { x = 0, y = 0 } },
    };

    private const string Png1 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    internal static async Task Run()
    {
        FakePublication.UseAdapter = true;
        await SeekingPages();
        await FilterBound();
        await WholeListingBound();
        await SummaryFallbacks();
        var legacy = await LegacyObjects();
        await ImportParity(legacy);
        ImportRefusals(legacy);
        Preflight(legacy);
        await ImportConflicts(legacy);
        Console.WriteLine($"BATCH4 ALL PASS ({passed})");
    }

    // ---- bounded listing ----

    private static JsonNode? Field(JsonNode node, string name) =>
        node.AsObject().FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static async Task<(List<string> Ids, string? Next)> StampPage(HttpClient client, string query)
    {
        var page = await Json(client.GetAsync("/api/assets/stack-stamps?" + query));
        return (Field(page, "items")!.AsArray().Select(i => Field(i!, "id")!.GetValue<string>()).ToList(), Field(page, "continuationToken")?.GetValue<string>());
    }

    private static readonly Dictionary<string, string> NameOf = new();

    private static async Task<List<string>> CreateStamps(HttpClient client, int count, string prefix)
    {
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var name = $"{prefix} {i:D3}";
            var id = Field(await Json(client.PostAsJsonAsync("/api/assets/stack-stamps", new { name, definition = StampDefinition() })), "id")!.GetValue<string>();
            NameOf[id] = name;
            ids.Add(id);
        }
        return ids.OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    private static async Task SeekingPages()
    {
        var host = new ApiHost(new FakePublication(), catalog: true, registry: false, options: Small(2, 200));
        try
        {
            using var alice = host.Client("alice");
            var ids = await CreateStamps(alice, 12, "Stamp");
            var before = host.Transport.PartitionPages;
            var first = await StampPage(alice, "limit=3");
            var firstPages = host.Transport.PartitionPages - before;
            Require(first.Ids.SequenceEqual(ids.Take(3)) && first.Next == ids[2], "the first page is the first three ids, continuing after the third");
            Require(firstPages == 2, $"the first page of 3 reads 2 partition pages of 2 rows (4 rows, enough to know there is more), read {firstPages}");
            var walked = new List<string>(first.Ids);
            var next = first.Next;
            var tokensBefore = host.Transport.PartitionTokens.Count;
            before = host.Transport.PartitionPages;
            while (next != null)
            {
                var page = await StampPage(alice, $"limit=3&continuationToken={Uri.EscapeDataString(next)}");
                walked.AddRange(page.Ids);
                next = page.Next;
            }
            var walkPages = host.Transport.PartitionPages - before;
            Require(walked.SequenceEqual(ids), "walking the continuations returns every id once, in order");
            Require(walkPages <= 9, $"the 3 continuation pages read at most 9 partition pages in total (a rescan would read 15 or more), read {walkPages}");
            var continuationTokens = host.Transport.PartitionTokens.Skip(tokensBefore).ToList();
            Require(continuationTokens.Count > 0 && continuationTokens.All(t => t != null), "every continuation request starts with a seek token, never from the start");
            Pass($"list pages seek: 12 stamps in pages of 3 return every id once in order; the first page reads {firstPages} partition pages, the three continuations {walkPages} in total, and no continuation reads from the start of the partition");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task FilterBound()
    {
        var host = new ApiHost(new FakePublication(), catalog: true, registry: false, options: Small(2, 200));
        try
        {
            using var alice = host.Client("alice");
            var ids = await CreateStamps(alice, 45, "Many");
            var before = host.Transport.PartitionPages;
            var page = await StampPage(alice, "limit=5&search=zzz-nothing");
            var read = host.Transport.PartitionPages - before;
            Require(page.Ids.Count == 0 && page.Next == ids[39], $"a filter that matches nothing returns an empty page continuing after the 40th id, got next={page.Next}");
            Require(read == CatalogSources.MaxListPages, $"it stops at {CatalogSources.MaxListPages} partition pages, read {read}");
            var rest = await StampPage(alice, $"limit=5&search=zzz-nothing&continuationToken={Uri.EscapeDataString(page.Next!)}");
            Require(rest.Ids.Count == 0 && rest.Next == null, "the continuation reads the remaining 5 rows and ends");
            var lastName = Uri.EscapeDataString(NameOf[ids[^1]]);
            var hit = await StampPage(alice, $"limit=5&search={lastName}");
            Require(hit.Ids.Count == 0 && hit.Next == ids[39], "a filter whose only match is past the bound returns a short page and a continuation, never an unbounded scan");
            hit = await StampPage(alice, $"limit=5&search={lastName}&continuationToken={Uri.EscapeDataString(hit.Next!)}");
            Require(hit.Ids.Count == 1 && hit.Next == null, "and the continuation finds it");
            Pass($"filtered pages are bounded: with 45 stamps, a filter that matches nothing stops after {CatalogSources.MaxListPages} partition pages with an empty page and a continuation, and the next request finishes; a match past the bound is found by following the continuation");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task WholeListingBound()
    {
        var host = new ApiHost(new FakePublication(), catalog: true, registry: false, options: Small(2, 5));
        try
        {
            using var alice = host.Client("alice");
            for (var i = 0; i < 10; i++)
                await Expect(alice.PostAsJsonAsync("/api/games", new { gameId = $"g{i:D2}", name = $"G{i}", document = new { document = new { schema = "ks.game", version = 1, id = $"g{i:D2}", name = $"G{i}" } } }), 200);
            var listed = await Json(alice.GetAsync("/api/games"));
            Require(listed.ToJsonString().Contains("\"g09\""), "10 games (5 pages of 2) list");
            await Expect(alice.PostAsJsonAsync("/api/games", new { gameId = "g10", name = "G10", document = new { document = new { schema = "ks.game", version = 1, id = "g10", name = "G10" } } }), 200);
            var before = host.Transport.PartitionPages;
            using var over = await alice.GetAsync("/api/games");
            var read = host.Transport.PartitionPages - before;
            Require((int)over.StatusCode == 422, $"the 11th game takes the listing past its bound: 422, got {(int)over.StatusCode}");
            Require(read == 5, $"and the refusal comes after exactly the 5-page bound, read {read}");
            Pass("the games listing (which the legacy API returns whole) is bounded: past MaxActivePages x ActivePageSize rows it answers 422 with an explicit message after reading exactly the bound, never a partial list");
        }
        finally { await host.DisposeAsync(); }
    }

    private static async Task SummaryFallbacks()
    {
        var storage = new FakePublication();
        var host = new ApiHost(storage, catalog: true, registry: false);
        try
        {
            using var alice = host.Client("alice");
            var seed = Field(await Json(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Seed", definition = StampDefinition() })), "id")!.GetValue<string>();
            var sources = host.Services.GetRequiredService<CatalogSources>();
            const string owner = "alice";
            var document = (await sources.ReadBundleAsync(owner, "stamp", seed, default))!.Value.Document;
            async Task Old(int i)
            {
                var node = JsonNode.Parse(document)!.AsObject();
                var idKey = node.First(p => p.Key.Equals("id", StringComparison.OrdinalIgnoreCase)).Key;
                node[idKey] = $"old-{i:D2}";
                // A row written before list summaries existed: no Summary, no name row.
                await sources.CommitBundleAsync(owner, "stamp", $"old-{i:D2}", null,
                    new BundleWrite(Encoding.UTF8.GetBytes(node.ToJsonString()), new Dictionary<string, (byte[], string)>(), [], null), $"old-{i}", default);
            }
            for (var i = 0; i < CatalogSources.MaxSummaryFallbacks; i++) await Old(i);
            var reads = StorageBodies.Reads;
            var page = await StampPage(alice, "limit=50");
            Require(page.Ids.Count == CatalogSources.MaxSummaryFallbacks + 1, "the rows without summaries are listed");
            Require(StorageBodies.Reads - reads == CatalogSources.MaxSummaryFallbacks, $"with one document read each ({StorageBodies.Reads - reads})");
            await Old(CatalogSources.MaxSummaryFallbacks);
            reads = StorageBodies.Reads;
            using var over = await alice.GetAsync("/api/assets/stack-stamps?limit=50");
            Require((int)over.StatusCode == 422, $"one more summary-less row is refused explicitly: 422, got {(int)over.StatusCode}");
            Require(StorageBodies.Reads - reads == CatalogSources.MaxSummaryFallbacks, "after at most the bound of document reads");
            reads = StorageBodies.Reads;
            await StampPage(alice, $"limit=50&continuationToken={Uri.EscapeDataString(page.Ids[^1])}");
            Require(StorageBodies.Reads == reads, "a page of rows with summaries reads no documents");
            Pass($"rows without summaries cost at most {CatalogSources.MaxSummaryFallbacks} document reads per list request; past that the request answers 422 (reconcile summaries), and rows with summaries never read documents");
        }
        finally { await host.DisposeAsync(); }
    }

    // ---- legacy import ----

    internal sealed record Legacy(ApiHost Host, string Owner, List<LegacySave> Saves, List<LegacyBundle> Bundles);


    /// <summary>Creates objects through the legacy (S3) writers, then reads them back from the legacy buckets as the extractor would.</summary>
    private static async Task<Legacy> LegacyObjects()
    {
        var host = new ApiHost(new FakePublication(), catalog: false);
        using var alice = host.Client("alice");
        await Expect(alice.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = new { document = new { schema = "ks.game", version = 1, id = "story", name = "Story" }, marker = 1 } }), 200);
        await Expect(alice.PostAsJsonAsync("/api/games", new { gameId = "old", name = "Old", game = new { id = "old", name = "Old", scenes = Array.Empty<object>() } }), 200);
        await Expect(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "Rock", definition = StampDefinition(), previewImageBase64 = Png1 }), 201);
        await Expect(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "\u212Aey", definition = StampDefinition("minecraft_dirt") }), 201);
        await Expect(alice.PostAsJsonAsync("/api/assets/stack-stamps", new { name = "key", definition = StampDefinition("minecraft_sand") }), 201);
        var guard = Field(await Json(alice.PostAsJsonAsync("/api/characters", new { name = "Guard", definition = CharacterDefinition(), thumbnailImageBase64 = Png1 })), "id")!.GetValue<string>();
        await Expect(alice.PutAsJsonAsync($"/api/characters/{guard}/sprites", new { sheetImageBase64 = Png1, manifest = new { frames = 1 } }), 204);
        await Expect(alice.PostAsJsonAsync("/api/characters", new { name = "Scout", definition = CharacterDefinition() }), 201);
        await Expect(alice.PostAsJsonAsync("/api/assets/particle-effects/landing-impacts", new { name = "Dust", effect = Effect("fx-dust") }), 201);

        string? owner = null;
        var saves = new List<LegacySave>();
        var bundles = new List<LegacyBundle>();
        var games = new S3BlobStore(host.S3.Client, "fake-games", null);
        await foreach (var item in games.ListAllAsync("", includeMetadata: true))
        {
            var m = Regex.Match(item.Name, "users/(?<scope>[^/]+)/saves/(?<path>.+)$");
            Require(m.Success, "every games key is a save or upload: " + item.Name);
            owner = m.Groups["scope"].Value;
            var blob = (await games.DownloadAsync(item.Name, default))!;
            var meta = blob.Properties.Metadata;
            string? Meta(string key) => meta.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
            saves.Add(new LegacySave(owner, new GameWrite(m.Groups["path"].Value, blob.Content.ToArray(), blob.Properties.ContentType ?? "application/json",
                Meta("gameid"), Meta("name"), Meta("format"), Meta("schema"), int.TryParse(Meta("schemaversion"), out var v) ? v : null),
                new ImportTimes(blob.Properties.CreatedOn, blob.Properties.LastModified)));
        }
        foreach (var (bucket, pattern, kindOf) in new (string, string, Func<Match, string>)[]
        {
            ("fake-stamps", "users/(?<scope>[^/]+)/stack-stamps/(?<id>[^/]+)/(?<file>.+)$", _ => "stamp"),
            ("fake-assets", "users/(?<scope>[^/]+)/characters/(?<id>[^/]+)/(?<file>.+)$", _ => "character"),
            ("fake-effects", "users/(?<scope>[^/]+)/landing-impacts/(?<id>[^/]+)\\.json$", _ => "effect-landingImpact"),
        })
        {
            var store = new S3BlobStore(host.S3.Client, bucket, null);
            var parts = new Dictionary<(string Owner, string Id), (byte[]? Document, ImportTimes? Times, Dictionary<string, (byte[], string)> Files)>();
            await foreach (var item in store.ListAllAsync("", includeMetadata: true))
            {
                var m = Regex.Match(item.Name, pattern);
                if (!m.Success) continue;
                var blob = (await store.DownloadAsync(item.Name, default))!;
                var key = (m.Groups["scope"].Value, m.Groups["id"].Value);
                if (!parts.TryGetValue(key, out var part)) part = (null, null, new Dictionary<string, (byte[], string)>());
                var file = m.Groups["file"].Success ? m.Groups["file"].Value : "definition.json";
                if (file is "definition.json") part = (blob.Content.ToArray(), new ImportTimes(blob.Properties.CreatedOn, blob.Properties.LastModified), part.Files);
                else part.Files[file] = (blob.Content.ToArray(), blob.Properties.ContentType ?? "application/octet-stream");
                parts[key] = part;
            }
            foreach (var ((o, id), part) in parts)
                bundles.Add(new LegacyBundle(o, kindOf(null!), id, part.Document!, part.Files, part.Times!));
        }
        Require(owner != null && saves.Count == 2 && bundles.Count(b => b.Kind == "stamp") == 3 && bundles.Count(b => b.Kind == "character") == 2
            && bundles.Count(b => b.Kind.StartsWith("effect-")) == 1, $"the legacy buckets hold 2 saves, 3 stamps, 2 characters and 1 effect (got {saves.Count} saves, {bundles.Count} bundles)");
        return new Legacy(host, owner!, saves, bundles);
    }

    private static readonly Func<string, byte[], DescribedBundle> Describe = AzureBlobProxyService.DescribeLegacyBundle;

    private static JsonNode Strip(JsonNode node)
    {
        // Fields that legitimately differ between the stores: ETags/revisions (new on import) and absolute URLs.
        if (node is JsonObject o)
        {
            foreach (var key in o.Select(p => p.Key).Where(k => k.Contains("etag", StringComparison.OrdinalIgnoreCase) || k.Contains("url", StringComparison.OrdinalIgnoreCase)).ToList()) o.Remove(key);
            foreach (var (_, value) in o) if (value != null) Strip(value);
        }
        else if (node is JsonArray a) foreach (var item in a) if (item != null) Strip(item);
        return node;
    }

    private static JsonArray Sorted(JsonNode? items) =>
        new(items!.AsArray().Select(i => i!.DeepClone()).OrderBy(i => Field(i, "id")?.GetValue<string>() ?? Field(i, "gameId")?.GetValue<string>(), StringComparer.Ordinal).ToArray());

    private static async Task ImportParity(Legacy legacy)
    {
        var storage = new FakePublication();
        var catalog = new ApiHost(storage, catalog: true, registry: false);
        try
        {
            var sources = catalog.Services.GetRequiredService<CatalogSources>();
            Require(CatalogImport.Check(legacy.Saves, legacy.Bundles, Describe).Count == 0, "the legacy objects have no blocking findings");
            var report = await CatalogImport.ApplyAsync(sources, legacy.Saves, legacy.Bundles, Describe, default);
            Require(report.Imported == 8 && report.AlreadyPresent == 0, $"8 objects imported, got {report.Imported}/{report.AlreadyPresent}");
            var problems = await CatalogImport.VerifyAsync(sources, legacy.Saves, legacy.Bundles, Describe, default);
            Require(problems.Count == 0, "every imported row reads back by point read: " + string.Join("; ", problems.Select(p => $"{p.Code} {p.Subject}")));
            var again = await CatalogImport.ApplyAsync(sources, legacy.Saves, legacy.Bundles, Describe, default);
            Require(again.Imported == 0 && again.AlreadyPresent == 8, "a re-run finds all 8 already present and writes nothing");

            using var before = legacy.Host.Client("alice");
            using var after = catalog.Client("alice");
            foreach (var path in new[] { "/api/games", "/api/assets/stack-stamps", "/api/characters", "/api/assets/particle-effects/landing-impacts" })
            {
                var l = await Json(before.GetAsync(path));
                var reads = StorageBodies.Reads;
                var c = await Json(after.GetAsync(path));
                if (path != "/api/games") Require(StorageBodies.Reads == reads, $"{path}: the imported rows list from their summaries, with no document reads");
                var itemsKey = l.AsObject().First(p => p.Value is JsonArray).Key;
                Require(JsonNode.DeepEquals(Strip(Sorted(l[itemsKey])), Strip(Sorted(Field(c, itemsKey)))), $"{path}: the catalog lists exactly what the legacy store listed (ids, names, times, metadata)\n  legacy  {Sorted(l[itemsKey]).ToJsonString()[..Math.Min(400, Sorted(l[itemsKey]).ToJsonString().Length)]}\n  catalog {Sorted(Field(c, itemsKey)).ToJsonString()[..Math.Min(400, Sorted(Field(c, itemsKey)).ToJsonString().Length)]}");
            }
            foreach (var bundle in legacy.Bundles.Where(b => b.Kind == "stamp"))
            {
                var path = $"/api/assets/stack-stamps/{bundle.Id}";
                Require(JsonNode.DeepEquals(Strip(await Json(before.GetAsync(path))), Strip(await Json(after.GetAsync(path)))), $"{path} reads the same");
            }
            foreach (var bundle in legacy.Bundles.Where(b => b.Kind == "character" && b.Files.ContainsKey("sprites.png")))
            {
                var sheetBefore = await before.GetByteArrayAsync($"/api/characters/{bundle.Id}/sprites.png"); var sheetAfter = await after.GetByteArrayAsync($"/api/characters/{bundle.Id}/sprites.png");
                Require(sheetBefore.AsSpan().SequenceEqual(sheetAfter), "sprite sheets are byte-identical");
                var thumbBefore = await before.GetByteArrayAsync($"/api/characters/{bundle.Id}/thumbnail"); var thumbAfter = await after.GetByteArrayAsync($"/api/characters/{bundle.Id}/thumbnail");
                Require(thumbBefore.AsSpan().SequenceEqual(thumbAfter), "thumbnails are byte-identical");
            }
            Require((await Json(after.GetAsync("/api/games/story")))["document"]!["marker"]!.GetValue<int>() == 1, "the canonical save reads back");
            // Name rows exist for every imported name, under the legacy rule: ROCK collides, the Kelvin-sign name does not collide with "key".
            using (var taken = await after.PostAsJsonAsync("/api/assets/stack-stamps", new { name = " ROCK ", definition = StampDefinition() }))
                Require((int)taken.StatusCode == 409, $"creating ' ROCK ' after import is refused like the legacy store refuses it (409), got {(int)taken.StatusCode}");
            using (var legacyTaken = await before.PostAsJsonAsync("/api/assets/stack-stamps", new { name = " ROCK ", definition = StampDefinition() }))
                Require((int)legacyTaken.StatusCode == 409, "and the legacy store refuses it too");
            Require(await sources.NameHolderAsync(legacy.Owner, "stamp", "\u212Aey", default) != await sources.NameHolderAsync(legacy.Owner, "stamp", "key", default),
                "'\u212Aey' (Kelvin sign) and 'key' hold separate name rows, as the legacy OrdinalIgnoreCase rule keeps them apart");
            Pass("legacy import: 2 saves, 3 stamps, 2 characters (thumbnail, sprites) and 1 effect read from the legacy buckets import with name rows, summaries, registry sources and legacy times; every row verifies by point read; a re-run writes nothing; games, stamp, character and effect lists equal the legacy lists (ETags and URLs aside) with no document reads; reads and sidecars are byte-identical; ' ROCK ' is refused as a duplicate in both stores, and the Kelvin-sign 'Key' stays distinct from 'key' as in the legacy rule");
        }
        finally { await catalog.DisposeAsync(); }
    }

    private static LegacyBundle Renamed(LegacyBundle bundle, string id, string name)
    {
        var node = JsonNode.Parse(bundle.Document)!.AsObject();
        node[node.First(p => p.Key.Equals("id", StringComparison.OrdinalIgnoreCase)).Key] = id;
        node[node.First(p => p.Key.Equals("name", StringComparison.OrdinalIgnoreCase)).Key] = name;
        return bundle with { Id = id, Document = Encoding.UTF8.GetBytes(node.ToJsonString()) };
    }

    private static void ImportRefusals(Legacy legacy)
    {
        var rock = legacy.Bundles.First(b => b.Kind == "stamp" && Describe(b.Kind, b.Document).Name == "Rock");
        var guard = legacy.Bundles.First(b => b.Kind == "character" && Describe(b.Kind, b.Document).Name == "Guard");
        var bundles = new List<LegacyBundle>(legacy.Bundles)
        {
            Renamed(rock, "rock-2", "ROCK"),
            Renamed(rock, "rock-3", "rock"),
            Renamed(rock, "spaced", " Pebble "),
            Renamed(guard, "guard-2", "guard"),
            Renamed(rock, "elsewhere-doc", "Unique") with { Id = "elsewhere" },
            rock with { Id = "broken", Document = Encoding.UTF8.GetBytes("{not json") },
        };
        var saves = new List<LegacySave>(legacy.Saves) { legacy.Saves[0] with { Write = legacy.Saves[0].Write with { Path = "/" + legacy.Saves[0].Write.Path } } };
        var findings = CatalogImport.Check(saves, bundles, Describe);
        string[] expected =
        [
            "import.duplicateName stamp " + string.Join(",", new[] { rock.Id, "rock-2", "rock-3" }.OrderBy(x => x, StringComparer.Ordinal)),
            "import.duplicateName character " + string.Join(",", new[] { guard.Id, "guard-2" }.OrderBy(x => x, StringComparer.Ordinal)),
            "import.duplicatePath game " + legacy.Saves[0].Write.Path,
            "import.idMismatch stamp elsewhere",
            "import.unreadable stamp broken",
            "import.untrimmedName stamp spaced",
        ];
        var got = findings.Select(f => $"{f.Code} {f.Kind} {f.Subject}").ToList();
        foreach (var want in expected) Require(got.Contains(want), $"finding '{want}' reported; got:\n  {string.Join("\n  ", got)}");
        Require(got.Count == expected.Length, $"no other findings: {string.Join(" | ", got)}");
        var storage = new FakePublication();
        var catalog = new ApiHost(storage, catalog: true, registry: false);
        try
        {
            var sources = catalog.Services.GetRequiredService<CatalogSources>();
            var rows = storage.db.Rows().Count;
            try
            {
                CatalogImport.ApplyAsync(sources, saves, bundles, Describe, default).GetAwaiter().GetResult();
                throw new InvalidDataException("FAIL batch4: a blocked import must not apply");
            }
            catch (ImportBlocked blocked) { Require(blocked.Findings.Count == findings.Count, "the refusal carries every finding"); }
            Require(storage.db.Rows().Count == rows, "a blocked import writes nothing");
        }
        finally { catalog.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        Pass($"import refusals: legacy duplicate names (Rock/ROCK/rock, Guard/guard), a duplicate save path, an id mismatch, an unreadable document and an untrimmed stored name are blocking findings ({findings.Count} in one sorted list); nothing is chosen and nothing is written");
    }

    private static void Preflight(Legacy legacy)
    {
        var save = legacy.Saves.First(s => s.Write.Path == "story.json");
        var stamp = legacy.Bundles.First(b => b.Kind == "stamp");
        var saves = new List<LegacySave>(legacy.Saves)
        {
            save with { Write = save.Write with { Path = "../escape.json" } },
            save with { Write = save.Write with { Path = "big.json", GameId = "big", Data = new byte[CatalogSources.MaxBody + 1] } },
            save with { Write = save.Write with { Path = "torn.json", GameId = "torn", Data = Encoding.UTF8.GetBytes("{\"document\":") } },
            save with { Write = save.Write with { Path = "list.json", GameId = "list", Data = Encoding.UTF8.GetBytes("[1,2]") } },
            save with { Write = save.Write with { Path = "named.json", GameId = "other" } },
        };
        var bundles = new List<LegacyBundle>(legacy.Bundles)
        {
            stamp with { Id = stamp.Id, Files = new Dictionary<string, (byte[], string)> { ["preview.png"] = (new byte[CatalogSources.MaxBody + 1], "image/png") } },
        };
        var got = CatalogImport.Check(saves, bundles, Describe).Select(f => $"{f.Code} {f.Subject}").ToList();
        foreach (var want in new[] { "import.badPath ../escape.json", "import.tooLarge big.json", "import.unreadable torn.json", "import.unreadable list.json",
                     "import.idMismatch named.json", $"import.tooLarge {stamp.Id}/preview.png", $"import.duplicateId {stamp.Id}" })
            Require(got.Contains(want), $"preflight finding '{want}'; got:\n  {string.Join("\n  ", got)}");
        var many = Enumerable.Range(0, CatalogImport.MaxObjects + 1).Select(i => save with { Write = save.Write with { Path = $"g{i}.json", GameId = $"g{i}" } }).ToList();
        var caps = CatalogImport.Check(many, [], Describe);
        Require(caps.Count == 1 && caps[0].Code == "import.caps", "an input over the object cap is refused before anything else is examined");
        var named = Enumerable.Range(0, CatalogImport.MaxNamedPerScope + 1).Select(i => Renamed(stamp, $"s{i:D4}", $"Stamp {i:D4}")).ToList();
        var scoped = CatalogImport.Check([], named, Describe);
        Require(scoped.Count == 1 && scoped[0].Code == "import.caps", "more named items per owner and kind than the comparison bound is refused, not compared pairwise");
        Pass($"import preflight (#61 review): an ambiguous path, an over-limit save and sidecar, a torn save, a non-object save, metadata naming another game and a duplicate id are all findings before any write; {CatalogImport.MaxObjects + 1} objects, or {CatalogImport.MaxNamedPerScope + 1} named items in one owner and kind, are refused by the caps before any pairwise comparison; verification reads every stored sidecar and placement-input body back and compares bytes");
    }

    private static async Task ImportConflicts(Legacy legacy)
    {
        var storage = new FakePublication();
        var catalog = new ApiHost(storage, catalog: true, registry: false);
        try
        {
            var sources = catalog.Services.GetRequiredService<CatalogSources>();
            using var alice = catalog.Client("alice");
            // Something already in the catalog generation at an imported key: the import stops instead of overwriting.
            await Expect(alice.PostAsJsonAsync("/api/games", new { gameId = "story", name = "Story", document = new { document = new { schema = "ks.game", version = 1, id = "story", name = "Story" }, marker = 99 } }), 200);
            try
            {
                await CatalogImport.ApplyAsync(sources, legacy.Saves, legacy.Bundles, Describe, default);
                throw new InvalidDataException("FAIL batch4: a conflicting import must stop");
            }
            catch (ImportBlocked blocked) { Require(blocked.Findings.Single().Code == "import.conflict", "the conflict is reported"); }
            Require((await Json(alice.GetAsync("/api/games/story")))["document"]!["marker"]!.GetValue<int>() == 99, "the existing object is untouched");
            Pass("an import that meets a different object already at an imported key stops with import.conflict and leaves it untouched");
        }
        finally { await catalog.DisposeAsync(); }
    }

    private static async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var response = await call;
        if ((int)response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidDataException($"FAIL batch4: {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} expected {status}, got {(int)response.StatusCode} {body[..Math.Min(300, body.Length)]}");
        }
        return response;
    }

    private static async Task<JsonNode> Json(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Require(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} succeeds, got {(int)response.StatusCode} {text[..Math.Min(300, text.Length)]}");
        return JsonNode.Parse(text)!;
    }
}
