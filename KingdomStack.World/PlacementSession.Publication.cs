using System.Security.Cryptography;
using System.Text.Json;

namespace KingdomStack.World;

internal sealed partial class PlacementSession
{
    // One local writer per game. Disk admission rejects publication before displacing a URL.
    // Keep only the active revision and one historical revision hot. Readers hold their
    // selected object through serialization even if another request replaces that slot.
    private readonly PublicationArchive? archive;
    private readonly object readers = new();
    private Revision? historical;
    private readonly Dictionary<string, Lazy<Revision>> loading = new(StringComparer.Ordinal);
    private int restores;
    internal int RestoreCount => Volatile.Read(ref restores);
    internal string? Head => Volatile.Read(ref published)?.Version;

    internal T Describe<T>(Func<WorldDefinition, string, T> project, T missing)
    {
        var active = Volatile.Read(ref published);
        return active == null ? missing : active.Describe(project);
    }

    private void Activate(Revision revision)
    {
        lock (readers)
        {
            if (published?.Key != revision.Key) historical = published;
            Volatile.Write(ref published, revision);
        }
    }

    private Revision? FindPublished(string key)
    {
        lock (readers)
        {
            if (published?.Key == key) return published;
            if (historical?.Key == key) return historical;
        }
        if (archive == null) return null;
        string? version = archive.Find(key);
        return version == null ? null : Resolve(version);
    }

    private Revision Resolve(string version)
    {
        Lazy<Revision> load;
        lock (readers)
        {
            if (published?.Version == version) return published;
            if (historical?.Version == version) return historical;
            if (archive == null) throw new KeyNotFoundException();
            if (!loading.TryGetValue(version, out load!))
                loading.Add(version, load = new Lazy<Revision>(() =>
                {
                    Interlocked.Increment(ref restores);
                    return archive.Load(version);
                }));
        }
        try
        {
            var found = load.Value;
            lock (readers)
                if (published?.Version != version) historical = found;
            return found;
        }
        finally
        {
            lock (readers)
                if (loading.GetValueOrDefault(version) == load) loading.Remove(version);
        }
    }

    // Public requests never consult draft or take an owner credential.
    internal byte[] PublicChunk(string version, string scene, int cx, Action<object>? pin = null)
    {
        var selected = Volatile.Read(ref published);
        if (selected?.Version != version)
        {
            selected = Resolve(version);
        }
        pin?.Invoke(selected);
        return selected.Chunk(scene, cx);
    }

    internal void Rollback(string scope, string expectedHead, string version)
    {
        Authorize(scope);
        lock (gate)
        {
            if (archive == null || Head != expectedHead) throw new InvalidOperationException("Head changed.");
            var prior = archive.Load(version);
            archive.Switch(version);
            draft = null;
            Activate(prior);
        }
    }

    internal sealed partial class Revision
    {
        private sealed record Artifact(WorldDefinition World, Dictionary<string, TargetResult[]> Plans);
        internal string Version => version;
        internal T Describe<T>(Func<WorldDefinition, string, T> project) => project(world, version);
        internal byte[] Freeze() => JsonSerializer.SerializeToUtf8Bytes(new Artifact(world,
            plans.ToDictionary(p => p.Key, p => p.Value.Results.ToArray())));

        internal static Revision Thaw(byte[] bytes, string id, string key, string version, bool privateDraft = false)
        {
            var artifact = JsonSerializer.Deserialize<Artifact>(bytes) ?? throw new InvalidDataException();
            Admit(artifact.World);
            var digest = artifact.World.CanonicalDigest();
            if (artifact.World.Id != id || digest[..16] != version ||
                key != $"{PlacementPlan.Version}/{ChunkJson.FormatVersion}/{digest}" ||
                artifact.Plans.Count != artifact.World.Scenes.Count(s => s.PlacementVersion != null))
                throw new InvalidDataException("Publication identity mismatch.");
            var restored = new Revision(artifact.World, version, key, default, artifact.Plans);
            if (!privateDraft && restored.Issues.Count != 0) throw new InvalidDataException("Blocked publication.");
            return restored;
        }
    }

    private sealed class PublicationArchive
    {
        private sealed record Entry(string Key, string Digest, int Length);
        private sealed record Catalog(string? Head, Dictionary<string, Entry> Versions);
        private readonly string root, index, id;
        private volatile Catalog catalog;
        private const int MaxBlob = 8 * 1024 * 1024;
        private const long MaxDisk = 128L * 1024 * 1024;
        internal string? Head => catalog.Head;

        internal PublicationArchive(string directory, string owner, string game, string world)
        {
            id = world;
            root = Path.Combine(directory, Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new[] { owner, game, world }))));
            Directory.CreateDirectory(root);
            index = Path.Combine(root, "published.json");
            catalog = File.Exists(index)
                ? JsonSerializer.Deserialize<Catalog>(Read(index, 1024 * 1024)) ?? throw new InvalidDataException()
                : new(null, new());
        }

        internal string? Find(string key) => catalog.Versions.FirstOrDefault(p => p.Value.Key == key).Key;

        private static byte[] Read(string path, int limit)
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > limit) throw new InvalidDataException("Publication too large.");
            byte[] data = new byte[(int)stream.Length];
            stream.ReadExactly(data);
            return data;
        }

        private static void Replace(string path, byte[] bytes)
        {
            string staging = path + ".pending";
            using (var output = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(staging, path, overwrite: true);
        }

        internal Revision Load(string version)
        {
            if (!catalog.Versions.TryGetValue(version, out var entry)) throw new KeyNotFoundException();
            if (version.Length != 16 || !version.All(char.IsAsciiHexDigit) || entry.Length is <= 0 or > MaxBlob)
                throw new InvalidDataException("Invalid publication manifest.");
            byte[] data = Read(Path.Combine(root, version + ".plan"), entry.Length);
            if (data.Length != entry.Length || Convert.ToHexString(SHA256.HashData(data)) != entry.Digest)
                throw new InvalidDataException("Publication digest mismatch.");
            return Revision.Thaw(data, id, entry.Key, version);
        }

        internal void Commit(Revision revision)
        {
            var version = revision.Version;
            if (catalog.Versions.TryGetValue(version, out var previous))
            {
                if (previous.Key != revision.Key) throw new InvalidDataException("Version collision.");
                _ = Load(version);
                Switch(version);
                return;
            }
            byte[] bytes = revision.Freeze();
            string path = Path.Combine(root, version + ".plan");
            if (bytes.Length > MaxBlob || catalog.Versions.Count >= 2048 ||
                Directory.EnumerateFiles(root, "*.plan").Sum(p => new FileInfo(p).Length) + bytes.Length > MaxDisk)
                throw new IOException("Local publication budget exhausted.");
            var versions = new Dictionary<string, Entry>(catalog.Versions)
            {
                [version] = new(revision.Key, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length)
            };
            Replace(path, bytes);
            Set(new(version, versions));
        }

        internal void Switch(string version) => Set(catalog with { Head = version });

        private void Set(Catalog next)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(next);
            if (bytes.Length > 1024 * 1024) throw new IOException("Local catalog full.");
            Replace(index, bytes);
            catalog = next;
        }
    }
}
