using Amazon.DynamoDBv2.Model;
using KingdomStackServer.Api.Publishing;
using System.Security.Cryptography;
using System.Text.Json;

// Disposable single-writer transport. The root file is the commit point for child-process tests.
internal sealed record Image(SortedDictionary<string,string> Rows,
    SortedDictionary<string,DateTimeOffset> Deadlines, SortedDictionary<string,byte[]> Objects)
{
    internal string Digest() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));

    internal void Verify(HashSet<string>? live = null)
    {
        if (Rows.Count > 8192 || Objects.Count > 2048 || Rows.Keys.Count(k => k.StartsWith("head/")) > 32 ||
            Objects.Values.Sum(b => b.LongLength) + Rows.Sum(kv => (long)System.Text.Encoding.UTF8.GetByteCount(kv.Value)) > 128L << 20)
            throw new CatalogLimit("Offline inventory exceeds rehearsal budget");
        foreach (var (key, bytes) in Objects)
            if (key != "private/revisions/" + Convert.ToHexString(SHA256.HashData(bytes)))
                throw new InvalidDataException("Immutable object drift");
        foreach (var (key, body) in Rows)
        {
            if (key == CatalogWrite.Epoch) continue;
            using var json = JsonDocument.Parse(body);
            Check(json.RootElement);
            if (key.StartsWith("game/"))
            {
                var link = JsonSerializer.Deserialize<WorldLink>(body)!;
                var head = JsonSerializer.Deserialize<HeadRow>(Rows["head/" + link.World])!;
                if (key != "game/" + PublicationIndex.Id(link.Owner,"game",link.Game) ||
                    head.Owner != link.Owner || head.Game != link.Game ||
                    head.Active is { } active && (active.WorldId != link.World || active.OwnerKey != link.Owner ||
                    active.GameId != link.Game || !Rows.ContainsKey("version/" + active.Version)))
                    throw new InvalidDataException("Mapping drift");
            }
        }
        void Check(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) Check(item);
            if (value.ValueKind != JsonValueKind.Object) return;
            if (value.TryGetProperty("Digest", out var digest) &&
                (!Objects.TryGetValue("private/revisions/" + digest.GetString(), out var bytes) ||
                bytes.Length != value.GetProperty("Length").GetInt32()))
                throw new InvalidDataException("Dangling immutable reference");
            if (digest.ValueKind == JsonValueKind.String) live?.Add("private/revisions/" + digest.GetString());
            foreach (var item in value.EnumerateObject()) Check(item.Value);
        }
    }

    internal void Persist(string path)
    {
        Verify();
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        using (var file = new FileStream(path + ".next", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(SHA256.HashData(data));
            file.Write(data);
            file.Flush(true);
        }
        File.Move(path + ".next", path, true);
    }

    internal static Image Load(string path)
    {
        if (new FileInfo(path).Length > 256L << 20) throw new InvalidDataException();
        var data = File.ReadAllBytes(path);
        if (data.Length <= 32 || !data.AsSpan(0,32).SequenceEqual(SHA256.HashData(data.AsSpan(32))))
            throw new InvalidDataException("Bad offline checkpoint");
        var image = JsonSerializer.Deserialize<Image>(data.AsSpan(32))!;
        image = new(new(image.Rows, StringComparer.Ordinal), new(image.Deadlines, StringComparer.Ordinal), new(image.Objects, StringComparer.Ordinal));
        image.Verify();
        return image;
    }
}

internal sealed partial class LocalDynamo
{
    internal object Sync => rows;
    internal string Rotate(string expected, string mode, string? root = null)
    {
        lock (rows)
        {
            var parts = expected.Split('/');
            if (mode is not ("writable" or "frozen" or "validating") ||
                (root != null && (parts[2] != "frozen" || mode != "validating")) ||
                (parts[2] == "frozen" && mode == "writable")) throw new InvalidOperationException();
            var next = $"{root ?? parts[0]}/{checked(long.Parse(parts[1]) + 1)}/{mode}";
            var cas = new PutItemRequest
            {
                TableName = Table,
                Item = new() { ["pk"] = new() { S = CatalogWrite.Epoch }, ["body"] = new() { S = next } },
                ConditionExpression = "#body = :expected",
                ExpressionAttributeNames = new() { ["#body"] = "body" },
                ExpressionAttributeValues = new() { [":expected"] = new() { S = expected } }
            };
            if (rows[cas.Item["pk"].S] != cas.ExpressionAttributeValues[":expected"].S) throw new PublicationConflict();
            return rows[CatalogWrite.Epoch] = cas.Item["body"].S;
        }
    }

    internal Image Capture(SortedDictionary<string,byte[]> objects)
    {
        lock (rows) return new(new(rows, StringComparer.Ordinal),
            new(deadlines.UnorderedItems.ToDictionary(x => x.Element, x => x.Priority), StringComparer.Ordinal), objects);
    }

    internal void Restore(Image image, string epoch)
    {
        lock (rows)
        {
            rows.Clear();
            deadlines.Clear();
            compacted.Clear();
            activeHeads.Clear();
            operations = 0;
            foreach (var (key, body) in image.Rows)
            {
                rows.Add(key, body);
                if (key.StartsWith("head/") && JsonSerializer.Deserialize<HeadRow>(body)!.Active != null) activeHeads.Add(key);
                if (!Operation(key)) continue;
                if (++operations > OperationLimit) throw new CatalogLimit("Operation count");
                if (image.Deadlines.TryGetValue(key, out var due)) deadlines.Enqueue(key, due);
                else if (body == "{}" && key.StartsWith("receipt/")) compacted.Add(key);
                else throw new InvalidDataException("Missing deadline");
            }
            rows[CatalogWrite.Epoch] = epoch;
        }
    }
}

internal sealed partial class FakePublication
{
    internal string? Checkpoint;
    private bool directDenied;

    // Simulate an older credential with unconditional object access. Evaluate policy at
    // execution, even for requests assembled before maintenance. No catalog check here.
    internal Func<bool> LegacyPut(BlobRef target, byte[] data)
    {
        var request = new Amazon.S3.Model.PutObjectRequest
        {
            BucketName = "private-local", Key = "private/revisions/" + target.Digest
        };
        return () =>
        {
            lock (gate)
            {
                if (directDenied) return false;
                blobs[request.Key] = data.ToArray();
                return true;
            }
        };
    }

    internal void RevokeDirect()
    {
        lock (gate) directDenied = true;
    }
    // Mutating calls on the persisted transport publish their image before releasing
    // the catalog lock. A failed replace restores the prior root and all indexes.
    private T Change<T>(Func<T> apply)
    {
        lock (db.Sync) lock (gate)
        {
            if (Checkpoint == null) return apply();
            var prior = Capture();
            try
            {
                var result = apply();
                Capture().Persist(Checkpoint);
                return result;
            }
            catch
            {
                db.Restore(prior, prior.Rows[CatalogWrite.Epoch]);
                blobs.Clear();
                foreach (var pair in prior.Objects) blobs.Add(pair.Key, pair.Value);
                throw;
            }
        }
    }

    internal string Rotate(string expected, string mode) => Change(() => db.Rotate(expected, mode));

    // Rehearsal only. Cold rollback images own their own bytes. No request can commit
    // a reference staged before freeze after the route is reopened.
    internal int Collect(string frozen) => Change(() =>
    {
        if (db.Read().Epoch != frozen || !frozen.EndsWith("/frozen", StringComparison.Ordinal))
            throw new PublicationConflict();
        var image = Capture();
        var live = new HashSet<string>();
        image.Verify(live);
        var stale = blobs.Keys.Except(live).ToArray();
        foreach (var key in stale) blobs.Remove(key);
        return stale.Length;
    });

    internal Image Capture()
    {
        lock (db.Sync) lock (gate) return db.Capture(new(blobs, StringComparer.Ordinal));
    }

    internal static FakePublication Open(string path)
    {
        var image = Image.Load(path);
        var store = new FakePublication { Checkpoint = path, directDenied = true };
        foreach (var bytes in image.Objects.Values) store.Stage(bytes);
        store.db.Restore(image, image.Rows[CatalogWrite.Epoch]);
        return store;
    }

    // Bulk loading is isolated from request writers. No root becomes visible until all
    // conditional metadata requests and immutable reads have passed in a shadow store.
    internal static Image Import(Image source, string expected, int interrupt = -1)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        source.Verify();
        if (source.Digest() != expected) throw new InvalidDataException("Inventory drift");
        var shadow = new FakePublication();
        int count = 0;
        foreach (var page in source.Objects.Chunk(64))
        {
            foreach (var (key, bytes) in page)
            {
                var blob = shadow.Stage(bytes);
                if (key != "private/revisions/" + blob.Digest || !shadow.Fetch(blob, bytes.Length).SequenceEqual(bytes))
                    throw new InvalidDataException();
                if (++count == interrupt) throw new IOException("Interrupted import");
            }
            if (timer.Elapsed > TimeSpan.FromMinutes(10)) throw new TimeoutException();
        }
        foreach (var page in source.Rows.Where(p => p.Key != CatalogWrite.Epoch).Chunk(64))
        {
            var write = shadow.Read().Write();
            foreach (var (key, body) in page) write.Add(key, null, body);
            if (!shadow.Commit(write)) throw new PublicationConflict();
            if (timer.Elapsed > TimeSpan.FromMinutes(10)) throw new TimeoutException();
        }
        var copy = shadow.Capture() with { Deadlines = new(source.Deadlines, StringComparer.Ordinal) };
        copy.Rows[CatalogWrite.Epoch] = source.Rows[CatalogWrite.Epoch];
        if (copy.Digest() != expected || expected != source.Digest()) throw new InvalidDataException("Copy drift");
        shadow.db.Restore(copy, copy.Rows[CatalogWrite.Epoch]);
        return copy;
    }

    internal string Switch(string frozen, string name, Image verified, string digest)
    {
        if (verified.Digest() != digest) throw new InvalidDataException("Changed staging root");
        verified.Verify();
        var staged = new LocalDynamo();
        staged.Restore(verified, verified.Rows[CatalogWrite.Epoch]);
        return Change(() =>
        {
            var next = db.Rotate(frozen, "validating", name);
            db.Restore(verified, next);
            blobs.Clear();
            foreach (var pair in verified.Objects) blobs.Add(pair.Key, pair.Value.ToArray());
            return next;
        });
    }
}
