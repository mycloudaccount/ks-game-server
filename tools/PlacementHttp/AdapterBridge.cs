using KingdomStackServer.Api.Publishing;

// Harness-only bridge from the synchronous IPlacementObjects calls made by ConditionalRegistry to the asynchronous
// catalog adapter. Reads, snapshots, the world list and commits all go through AsyncCatalog, its generation-scoped
// keys and DynamoRequests, over a transport that executes the SDK requests against the shared LocalDynamo table.
// The real HTTP suites run unchanged on top. Run: dotnet run -c Release --project tools/PlacementHttp -- --adapter-http
internal sealed class AdapterBridge
{
    private readonly FakeCatalog transport;
    private readonly AsyncCatalog catalog;
    internal int Commits, Conflicts;
    internal int SnapshotCalls => transport.SnapshotCalls;
    internal static int TotalCommits, TotalConflicts, TotalSnapshots;
    internal static readonly List<LocalDynamo> Tables = new();

    /// <summary>Catalog rows written outside a generation prefix, across every bridged table. Must be none.</summary>
    internal static List<string> Unscoped() => Tables.SelectMany(t => t.Rows().Keys)
        .Where(k => k != CatalogWrite.Epoch && !k.StartsWith("placement-v1/", StringComparison.Ordinal)).Distinct().ToList();

    internal AdapterBridge(LocalDynamo db, Func<DateTimeOffset> clock)
    {
        transport = new FakeCatalog(db, clock);
        lock (Tables) Tables.Add(db);
        catalog = new AsyncCatalog(transport, new CatalogOptions
        {
            Table = LocalDynamo.TableName, BaseDelay = TimeSpan.FromMilliseconds(1), Jitter = () => 0.5,
        });
    }

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    // A synchronous view over the pinned route. Rows are read lazily through the transport under the route's generation.
    private PublicationIndex View(string epoch)
    {
        var route = KingdomStackServer.Api.Publishing.Route.Parse(epoch);
        var index = new PublicationIndex(key => key == CatalogWrite.Epoch
            ? epoch
            : Wait(transport.GetAsync(AsyncCatalog.Phys(route.Generation, key), default)))
        { Started = TimeProvider.System.GetTimestamp() };
        index.Pin(CatalogWrite.Epoch, epoch);
        return index;
    }

    internal PublicationIndex Read() => View(Wait(catalog.ReadAsync(default)).Epoch);

    internal PublicationIndex Snapshot(string[] keys)
    {
        Interlocked.Increment(ref TotalSnapshots);
        var snapshot = Wait(catalog.SnapshotAsync(default, keys));
        var view = View(snapshot.Epoch);
        foreach (var key in keys) view.Pin(key, snapshot.Body(key));
        return view;
    }

    internal IReadOnlyList<PublishedWorld> List() => Wait(catalog.ListPublishedAsync(default));

    internal void Admit(CatalogWrite write) => catalog.Admit(Read(), write);

    internal bool Commit(CatalogWrite write)
    {
        var state = Wait(catalog.ReadAsync(default));
        var result = Wait(catalog.CommitAsync(state, write, default));
        if (result.Committed) { Commits++; Interlocked.Increment(ref TotalCommits); }
        else { Conflicts++; Interlocked.Increment(ref TotalConflicts); }
        return result.Committed;
    }
}
