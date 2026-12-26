namespace LegacyExtract;

/// <summary>Private staging area. Objects are named by digest and created only if absent.</summary>
public interface IStageTarget
{
    /// <summary>Creates the object if it does not exist. Returns false when it already exists.</summary>
    Task<bool> TryCreateAsync(string key, byte[] bytes, CancellationToken ct);
    Task<byte[]?> ReadAsync(string key, CancellationToken ct);
}

public sealed record StageResult(int Copied, int AlreadyPresent, bool NamespaceReady);

public static class Stager
{
    /// <summary>
    /// Copies each manifest entry by digest. Refuses a blocked manifest, a source that drifted from the
    /// frozen manifest, and a duplicate whose bytes differ. NamespaceReady is true only for a complete,
    /// unblocked manifest, so a disposable subset can validate staging but never a namespace switch.
    /// </summary>
    public static async Task<StageResult> StageAsync(
        Manifest manifest, string expectedDigest, DevManifest dev, IExtractSource data, IExtractSource? chunks, IStageTarget target, CancellationToken ct)
    {
        if (manifest.Digest != expectedDigest) throw new ExtractRefusal("stage.differentManifest", "The manifest is not the frozen one.");
        if (manifest.DevDigest != dev.Digest()) throw new ExtractRefusal("stage.differentDevManifest", "The dev manifest changed since inventory.");
        if (manifest.Blocked) throw new ExtractRefusal("stage.blocked", "The manifest has unresolved errors.");
        Inventory.ValidateManifest(dev, data, chunks);
        int copied = 0, present = 0;
        foreach (var entry in manifest.Entries)
        {
            var source = entry.Source == "chunks" ? chunks! : data;
            var read = await source.ReadAsync(entry.Key, ct) ?? throw new ExtractRefusal("stage.vanished", $"'{entry.Key}' is gone.");
            if (read.Info.ETag != entry.ETag || Hashing.Sha256(read.Bytes) != entry.Digest)
                throw new ExtractRefusal("stage.drift", $"'{entry.Key}' differs from the frozen manifest.");
            var key = $"objects/{entry.Digest}";
            if (await target.TryCreateAsync(key, read.Bytes, ct)) copied++;
            else
            {
                var existing = await target.ReadAsync(key, ct);
                if (existing is null || Hashing.Sha256(existing) != entry.Digest)
                    throw new ExtractRefusal("stage.duplicateMismatch", $"Staged object for '{entry.Key}' has different bytes.");
                present++;
            }
        }
        // Verify pass: everything staged reads back with the manifest digest.
        foreach (var entry in manifest.Entries)
        {
            var staged = await target.ReadAsync($"objects/{entry.Digest}", ct);
            if (staged is null || Hashing.Sha256(staged) != entry.Digest)
                throw new ExtractRefusal("stage.verifyFailed", $"Staged copy of '{entry.Key}' does not match.");
        }
        var covered = dev.PrefixAllowlist.Count >= Keys.Roots.Length;
        return new StageResult(copied, present, covered);
    }
}
