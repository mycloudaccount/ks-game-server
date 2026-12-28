namespace LegacyExtract;

/// <summary>Private staging area. Objects are named by digest and created only if absent.</summary>
public interface IStageTarget
{
    /// <summary>Creates the object if it does not exist. Returns false when it already exists.</summary>
    Task<bool> TryCreateAsync(string key, byte[] bytes, CancellationToken ct);
    Task<byte[]?> ReadAsync(string key, CancellationToken ct);
}

/// <param name="NamespaceReady">
/// True only for every approved root, no scope restriction and an explicit full-reconciliation flag in the dev manifest.
/// It is evidence about staging input, never an activation or cutover claim.
/// </param>
public sealed record StageResult(int Copied, int AlreadyPresent, bool NamespaceReady);

public static class Stager
{
    public static bool CoversWholeNamespace(DevManifest dev) =>
        dev.FullNamespaceReconciliation
        && dev.AllowedScopes is null
        && dev.PrefixAllowlist.Count == Keys.Roots.Length
        && Keys.Roots.All(root => dev.PrefixAllowlist.Contains(root, StringComparer.Ordinal));

    /// <summary>
    /// Copies each manifest entry by digest. The caller's manifest is not trusted: the digest over entries and findings
    /// is recomputed, semantic verification is run again against the source, and every read must match the frozen entry
    /// (size, ETag/version, bytes, content type, metadata) within the same time cap.
    /// </summary>
    public static async Task<StageResult> StageAsync(
        Manifest manifest, string expectedDigest, DevManifest dev, IExtractSource data, IExtractSource? chunks,
        IStageTarget target, IClock clock, ChunkReference? chunkReference, CancellationToken ct)
    {
        if (manifest.Digest != expectedDigest || manifest.Recompute() != expectedDigest)
            throw new ExtractRefusal("stage.differentManifest", "The manifest is not the frozen one.");
        if (manifest.DevDigest != dev.Digest() || manifest.Generation != dev.SourceGeneration)
            throw new ExtractRefusal("stage.differentDevManifest", "The dev manifest changed since inventory.");
        Inventory.ValidateManifest(dev, data, chunks);
        if (manifest.Blocked) throw new ExtractRefusal("stage.blocked", "The manifest has unresolved errors.");

        var budget = new Budget(clock, dev.Caps.TimeSeconds);
        var reader = Inventory.CheckedReader(data, chunks, budget);
        var again = await Verifier.VerifyAsync(manifest.Entries, reader, chunkReference, dev.AllowedScopes, ct);
        if (again.Any(f => f.IsError)) throw new ExtractRefusal("stage.blocked", "Verification at stage time found errors.");

        int copied = 0, present = 0;
        foreach (var entry in manifest.Entries)
        {
            budget.Check();
            var read = await reader(entry, ct) ?? throw new ExtractRefusal("stage.drift", $"'{entry.Key}' is gone.");
            var key = $"objects/{entry.Digest}";
            if (await budget.RunAsync(t => target.TryCreateAsync(key, read.Bytes, t), ct)) copied++;
            else
            {
                var existing = await budget.RunAsync(t => target.ReadAsync(key, t), ct);
                if (existing is null || Hashing.Sha256(existing) != entry.Digest)
                    throw new ExtractRefusal("stage.duplicateMismatch", $"Staged object for '{entry.Key}' has different bytes.");
                present++;
            }
        }
        foreach (var entry in manifest.Entries)
        {
            budget.Check();
            var staged = await budget.RunAsync(t => target.ReadAsync($"objects/{entry.Digest}", t), ct);
            if (staged is null || Hashing.Sha256(staged) != entry.Digest)
                throw new ExtractRefusal("stage.verifyFailed", $"Staged copy of '{entry.Key}' does not match.");
        }
        // A whole-namespace claim needs a fresh listing after the last read, not just a flag: any new, changed,
        // missing or unclassifiable row ends the stage.
        await Inventory.RelistAsync(dev, data, chunks, manifest.Entries, budget, ct);
        budget.Check();
        return new StageResult(copied, present, CoversWholeNamespace(dev));
    }
}
