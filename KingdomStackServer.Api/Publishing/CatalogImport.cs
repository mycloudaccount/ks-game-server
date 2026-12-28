using System.Security.Cryptography;

namespace KingdomStackServer.Api.Publishing;

// #155 reconciliation: imports verified legacy objects (from the extractor's frozen manifest) into an empty catalog
// generation, building every row the catalog writers would have built: listing rows with list summaries, unique name
// rows, registry source rows, and game listing rows with the legacy metadata and timestamps. Nothing is chosen
// silently: names that collide under the legacy rule, names the legacy and catalog rules would treat differently,
// unreadable documents and id mismatches are blocking findings, and nothing is written while any exist. Verification
// then reads every imported row back by point read. Internal and unwired: no startup path, route or registration.

/// <summary>Legacy creation and modification times, kept on import.</summary>
internal sealed record ImportTimes(DateTimeOffset Created, DateTimeOffset Modified);

/// <summary>A legacy stamp, character or particle effect: its stored document and sidecar files.</summary>
internal sealed record LegacyBundle(string Owner, string Kind, string Id, byte[] Document,
    IReadOnlyDictionary<string, (byte[] Bytes, string ContentType)> Files, ImportTimes Times);

/// <summary>A legacy object under a user's games root (save or upload) with the metadata the legacy store kept.</summary>
internal sealed record LegacySave(string Owner, GameWrite Write, ImportTimes Times);

/// <summary>What the catalog writers would record for a document (see AzureBlobProxyService.DescribeLegacyBundle).</summary>
internal sealed record DescribedBundle(string DocumentId, string? Name, string Summary, byte[]? PlacementInput);

internal sealed record ImportFinding(string Code, string Owner, string Kind, string Subject, string Message);

internal sealed record ImportReport(int Imported, int AlreadyPresent);

internal sealed class ImportBlocked(IReadOnlyList<ImportFinding> findings)
    : Exception($"The import is blocked by {findings.Count} finding(s): " + string.Join("; ", findings.Select(f => $"{f.Code} {f.Subject}")))
{
    internal IReadOnlyList<ImportFinding> Findings { get; } = findings;
}

internal static class CatalogImport
{
    private static bool HasUniqueNames(string kind) => kind is "stamp" or "character";

    /// <summary>Input caps, the extractor's: objects, total bytes, and named items compared per owner and kind.</summary>
    internal const int MaxObjects = 2048;
    internal const long MaxBytes = 128L * 1024 * 1024;
    internal const int MaxNamedPerScope = 512;

    /// <summary>Every blocking finding for this import, sorted. Empty means it can be applied.</summary>
    internal static IReadOnlyList<ImportFinding> Check(IReadOnlyList<LegacySave> saves, IReadOnlyList<LegacyBundle> bundles, Func<string, byte[], DescribedBundle> describe)
    {
        var findings = new List<ImportFinding>();
        // Caps first: nothing else is examined (or compared pairwise) for an input past them.
        var objects = saves.Count + bundles.Sum(b => 1 + b.Files.Count);
        var bytes = saves.Sum(s => (long)s.Write.Data.Length) + bundles.Sum(b => (long)b.Document.Length + b.Files.Values.Sum(f => (long)f.Bytes.Length));
        if (objects > MaxObjects || bytes > MaxBytes)
            return [new("import.caps", "", "input", $"{objects} objects, {bytes} bytes", $"The input is over {MaxObjects} objects or {MaxBytes} bytes.")];
        foreach (var save in saves)
        {
            string path;
            try { path = CatalogSources.NormalizePath(save.Write.Path); }
            catch (SourceRejected) { findings.Add(new("import.badPath", save.Owner, "game", save.Write.Path, "The path is empty or ambiguous.")); continue; }
            if (save.Write.Data.Length > CatalogSources.MaxBody)
                findings.Add(new("import.tooLarge", save.Owner, "game", path, $"{save.Write.Data.Length} bytes; the limit is {CatalogSources.MaxBody}."));
            if (!CatalogSources.IsSavePath(path)) continue;
            var id = path[..^5];
            if (save.Write.GameId != id)
                findings.Add(new("import.idMismatch", save.Owner, "game", path, $"The save's metadata names game '{save.Write.GameId}'."));
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(save.Write.Data, new System.Text.Json.JsonDocumentOptions { MaxDepth = 256 });
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                    findings.Add(new("import.unreadable", save.Owner, "game", path, "A save must be a JSON object."));
            }
            catch (System.Text.Json.JsonException e) { findings.Add(new("import.unreadable", save.Owner, "game", path, e.Message)); }
        }
        foreach (var bundle in bundles)
            foreach (var (name, size) in bundle.Files.Select(f => (f.Key, f.Value.Bytes.Length)).Prepend(("document", bundle.Document.Length)))
                if (size > CatalogSources.MaxBody)
                    findings.Add(new("import.tooLarge", bundle.Owner, bundle.Kind, $"{bundle.Id}/{name}", $"{size} bytes; the limit is {CatalogSources.MaxBody}."));
        foreach (var group in saves.GroupBy(s => (s.Owner, Path: s.Write.Path.Replace('\\', '/').Trim('/'))).Where(g => g.Count() > 1))
            findings.Add(new("import.duplicatePath", group.Key.Owner, "game", group.Key.Path, $"{group.Count()} objects normalize to this path."));
        foreach (var group in bundles.GroupBy(b => (b.Owner, b.Kind, b.Id)).Where(g => g.Count() > 1))
            findings.Add(new("import.duplicateId", group.Key.Owner, group.Key.Kind, group.Key.Id, $"{group.Count()} bundles have this id."));

        var named = new List<(LegacyBundle Bundle, string Name)>();
        foreach (var bundle in bundles)
        {
            DescribedBundle described;
            try { described = describe(bundle.Kind, bundle.Document); }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or NotSupportedException or ArgumentException)
            {
                findings.Add(new("import.unreadable", bundle.Owner, bundle.Kind, bundle.Id, e.Message));
                continue;
            }
            if (described.DocumentId != bundle.Id)
                findings.Add(new("import.idMismatch", bundle.Owner, bundle.Kind, bundle.Id, $"The document says its id is '{described.DocumentId}'."));
            if (!HasUniqueNames(bundle.Kind)) continue;
            if (string.IsNullOrWhiteSpace(described.Name))
            {
                findings.Add(new("import.blankName", bundle.Owner, bundle.Kind, bundle.Id, "A stamp or character needs a name."));
                continue;
            }
            // The legacy check compares the stored name with the trimmed request name, so a stored name with outer
            // spaces can never be matched by the legacy rule but would be by the catalog's trimmed key.
            if (described.Name != described.Name.Trim())
                findings.Add(new("import.untrimmedName", bundle.Owner, bundle.Kind, bundle.Id, $"The stored name '{described.Name}' has outer spaces."));
            named.Add((bundle, described.Name));
        }

        foreach (var scope in named.GroupBy(n => (n.Bundle.Owner, n.Bundle.Kind)))
        {
            var items = scope.ToList();
            if (items.Count > MaxNamedPerScope)
            {
                findings.Add(new("import.caps", scope.Key.Owner, scope.Key.Kind, $"{items.Count} named items", $"At most {MaxNamedPerScope} named items per owner and kind are compared."));
                continue;
            }
            // Pairs where the legacy rule (OrdinalIgnoreCase) and the catalog key (invariant upper case) disagree.
            for (var i = 0; i < items.Count; i++)
                for (var j = i + 1; j < items.Count; j++)
                {
                    var legacy = string.Equals(items[i].Name.Trim(), items[j].Name.Trim(), StringComparison.OrdinalIgnoreCase);
                    var catalog = CatalogSources.NameFold(items[i].Name) == CatalogSources.NameFold(items[j].Name);
                    if (legacy != catalog)
                        findings.Add(new("import.nameNormalization", scope.Key.Owner, scope.Key.Kind, $"{items[i].Bundle.Id},{items[j].Bundle.Id}",
                            "The legacy and catalog name rules disagree about these two names."));
                }
            foreach (var group in items.GroupBy(n => CatalogSources.NameFold(n.Name)).Where(g => g.Count() > 1))
            {
                var ids = group.Select(n => n.Bundle.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
                findings.Add(new("import.duplicateName", scope.Key.Owner, scope.Key.Kind, string.Join(",", ids),
                    $"{ids.Count} items share the name '{group.First().Name.Trim()}' (case-insensitive). Rename all but one before importing."));
            }
        }
        return findings.OrderBy(f => f.Code, StringComparer.Ordinal).ThenBy(f => f.Owner, StringComparer.Ordinal)
            .ThenBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.Subject, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Checks, then creates every object (one catalog transaction each, create-only). A re-run finds identical rows
    /// already present and skips them; a different row at the same key stops the import.
    /// </summary>
    internal static async Task<ImportReport> ApplyAsync(CatalogSources sources, IReadOnlyList<LegacySave> saves, IReadOnlyList<LegacyBundle> bundles,
        Func<string, byte[], DescribedBundle> describe, CancellationToken ct)
    {
        if (Check(saves, bundles, describe) is { Count: > 0 } findings) throw new ImportBlocked(findings);
        int imported = 0, present = 0;
        foreach (var save in saves)
        {
            if (await sources.ReadAsync(save.Owner, save.Write.Path, ct) is { } existing)
            {
                if (!SameSave(existing.Entry, existing.Data, save)) throw new ImportBlocked([Conflict(save.Owner, "game", save.Write.Path)]);
                present++;
                continue;
            }
            await sources.ImportGameAsync(save.Owner, save.Write, save.Times, ct);
            imported++;
        }
        foreach (var bundle in bundles)
        {
            var described = describe(bundle.Kind, bundle.Document);
            if (await sources.ReadBundleAsync(bundle.Owner, bundle.Kind, bundle.Id, ct) is { } existing)
            {
                if (!SameBundle(existing.Entry, existing.Document, bundle, described)) throw new ImportBlocked([Conflict(bundle.Owner, bundle.Kind, bundle.Id)]);
                present++;
                continue;
            }
            var write = new BundleWrite(bundle.Document, bundle.Files, [], described.PlacementInput, described.Name, described.Summary);
            await sources.CommitBundleAsync(bundle.Owner, bundle.Kind, bundle.Id, null, write,
                CatalogSources.Fingerprint("import-bundle", bundle.Owner, bundle.Kind, bundle.Id), ct, bundle.Times);
            imported++;
        }
        return new ImportReport(imported, present);
    }

    /// <summary>
    /// Reads every imported row back by point read and lists what does not match: game listing metadata, bytes and
    /// times; bundle document and file digests, summary, name row holder and registry source. Empty means reconciled.
    /// </summary>
    internal static async Task<IReadOnlyList<ImportFinding>> VerifyAsync(CatalogSources sources, IReadOnlyList<LegacySave> saves, IReadOnlyList<LegacyBundle> bundles,
        Func<string, byte[], DescribedBundle> describe, CancellationToken ct)
    {
        var findings = new List<ImportFinding>();
        foreach (var save in saves)
        {
            var found = await sources.ReadAsync(save.Owner, save.Write.Path, ct);
            if (found is not { } row || !SameSave(row.Entry, row.Data, save))
                findings.Add(new("verify.game", save.Owner, "game", save.Write.Path, "The imported object or its listing differs."));
        }
        foreach (var bundle in bundles)
        {
            var described = describe(bundle.Kind, bundle.Document);
            var found = await sources.ReadBundleAsync(bundle.Owner, bundle.Kind, bundle.Id, ct);
            if (found is not { } row || !SameBundle(row.Entry, row.Document, bundle, described))
            {
                findings.Add(new("verify.bundle", bundle.Owner, bundle.Kind, bundle.Id, "The imported bundle, its files or its summary differ."));
                continue;
            }
            // The bodies themselves, not just their listed digests: every sidecar file and the document.
            foreach (var (name, file) in row.Entry.Files)
            {
                var body = await sources.ReadBodyAsync(file.Digest, file.Length, file.ContentType, ct);
                if (!bundle.Files.TryGetValue(name, out var legacyFile) || !body.AsSpan().SequenceEqual(legacyFile.Bytes) || Digest(body) != file.Digest)
                    findings.Add(new("verify.body", bundle.Owner, bundle.Kind, $"{bundle.Id}/{name}", "The stored file differs from the legacy file."));
            }
            if (HasUniqueNames(bundle.Kind) && await sources.NameHolderAsync(bundle.Owner, bundle.Kind, described.Name!, ct) != bundle.Id)
                findings.Add(new("verify.name", bundle.Owner, bundle.Kind, bundle.Id, "The name row does not point at this bundle."));
            if (described.PlacementInput is { } input)
            {
                var source = await sources.BundleSourceAsync(bundle.Owner, bundle.Kind, bundle.Id, ct);
                if (source?.Blob is not { } blob || blob.Digest != Digest(input) || blob.Length != input.Length)
                    findings.Add(new("verify.source", bundle.Owner, bundle.Kind, bundle.Id, "The registry source row does not hold this placement input."));
                else if (!(await sources.ReadBodyAsync(blob.Digest, blob.Length, "application/json", ct)).AsSpan().SequenceEqual(input))
                    findings.Add(new("verify.source", bundle.Owner, bundle.Kind, bundle.Id, "The stored placement input differs from the expected bytes."));
            }
        }
        return findings;
    }

    private static ImportFinding Conflict(string owner, string kind, string subject) =>
        new("import.conflict", owner, kind, subject, "The catalog already holds a different object here.");

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool SameSave(GameListing entry, byte[] data, LegacySave save) =>
        data.AsSpan().SequenceEqual(save.Write.Data) && entry.ContentType == save.Write.ContentType && entry.GameId == save.Write.GameId
        && entry.Name == save.Write.Name && entry.Format == save.Write.Format && entry.Schema == save.Write.Schema
        && entry.SchemaVersion == save.Write.SchemaVersion && entry.Created == save.Times.Created && entry.Modified == save.Times.Modified;

    private static bool SameBundle(BundleListing entry, byte[] document, LegacyBundle bundle, DescribedBundle described) =>
        document.AsSpan().SequenceEqual(bundle.Document) && entry.Summary == described.Summary && entry.Name == described.Name
        && entry.Created == bundle.Times.Created && entry.Modified == bundle.Times.Modified
        && entry.Files.Count == bundle.Files.Count
        && bundle.Files.All(f => entry.Files.TryGetValue(f.Key, out var file) && file.Digest == Digest(f.Value.Bytes)
            && file.Length == f.Value.Bytes.Length && file.ContentType == f.Value.ContentType);
}
