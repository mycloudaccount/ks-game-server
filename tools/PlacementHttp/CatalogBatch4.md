# #155 batch 4: bounded listing and legacy import reconciliation (#59 review)

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch4` (8 checks, offline, no cloud).

The import is internal and unwired. Nothing at startup, no route and no registration calls it, so the startup inventory
is unchanged.

## Listing bounds

- **Seeking pages.** `AsyncCatalog.PagePartitionAsync` starts a partition query just after a sort key. The transport
  builds the seek with `ICatalogTransport.SeekToken`; on DynamoDB that is `ExclusiveStartKey {pk, sk}`. A page stops
  reading as soon as it has enough rows. Stamp, character and particle-effect lists use
  `CatalogSources.ListBundlesPageAsync`, so a continuation token (the last id returned, as in the legacy API) is a
  seek, not a rescan of the partition.
- **Filter bound.** One list request reads at most `MaxListPages` (20) partition pages. When a filter has not filled
  the page by then, the request returns the short page (possibly empty) with a continuation at the last id it read.
  The client keeps paging, and no request scans without bound.
- **Whole-partition bound.** The games list is returned whole by the legacy API. Past
  `MaxActivePages × ActivePageSize` rows it now answers 422 (`CatalogLimit`) with an explicit message, after reading
  exactly the bound. It used to throw `InvalidDataException` (500). The request deadline still answers 503 `retry`.
- **Rows without summaries.** A list request reads a document for at most `MaxSummaryFallbacks` (8) rows that have no
  summary. One more answers 422 ("reconcile summaries"). Rows with summaries never read documents.

## Name normalization

The catalog name key changed from `Trim().ToLowerInvariant()` to `Trim().ToUpperInvariant()`. That is the equality the
legacy controllers use (`OrdinalIgnoreCase` against the trimmed request name).

Example: the legacy store keeps `"\u212Aey"` (Kelvin sign) and `"key"` apart. The old lower-case key would have
collided them. Nothing is deployed, so no stored key changes.

## Legacy import (`Publishing/CatalogImport.cs`)

The inputs are verified legacy objects:
- `LegacySave`: a path, bytes, the legacy metadata and the legacy times.
- `LegacyBundle`: the stored document, its sidecar files and the legacy times.

`AzureBlobProxyService.DescribeLegacyBundle` describes each document with the catalog writers' own functions: id,
unique name, list summary and registry placement input.

### `Check` (blocking findings, sorted)

| Finding | Meaning |
| --- | --- |
| `import.duplicateName` | Names that collide under the legacy rule. Every id is listed, and none is chosen. |
| `import.nameNormalization` | The legacy rule and the catalog key disagree about a pair of names. |
| `import.untrimmedName` | A stored name has outer spaces, so the legacy rule could never match it. |
| `import.blankName` | A stamp or character has no name. |
| `import.unreadable` | The document cannot be read. |
| `import.idMismatch` | The document's id differs from its key. |
| `import.duplicatePath` | Two games-root objects normalize to the same path. |
| `import.duplicateId` | Two bundles share an id. |
| `import.badPath` | A games-root path that is empty or ambiguous. |
| `import.tooLarge` | A save, document or sidecar over `MaxBody`. |
| `import.caps` | Over 2048 objects or 128 MiB, or over 512 named items in one owner and kind. |

### `ApplyAsync`

`ApplyAsync` refuses to run while there are findings. It then creates each object in one create-only catalog
transaction, keeping the legacy times. Each transaction writes the listing row with its summary, the name row and the
registry source row; for games it writes the listing row with the legacy metadata.

A re-run skips identical rows. A different object at an imported key stops the run with `import.conflict` and is left
untouched.

### `VerifyAsync`

`VerifyAsync` reads every imported row back by point read. It checks bytes, metadata, times, file digests, the summary,
the name row holder and the registry source row.

## Checks

1. **Seek.** Twelve stamps are listed in pages of 3 (partition pages of 2 rows) and every id comes back once, in order.
   The first page reads 2 partition pages, and the three continuations read 6 in total. Every continuation starts with
   a seek token.
2. **Filter bound.** There are 45 stamps. A filter that matches nothing stops after 20 partition pages with an empty
   page and a continuation after the 40th id, and the next request finishes. A match past the bound is found by
   following the continuation.
3. **Whole-partition bound.** With 10 games the list succeeds. The 11th answers 422 after exactly 5 pages.
4. **Summary fallbacks.** Eight rows without summaries cost 8 document reads. A ninth answers 422 after at most 8
   reads. A page of rows with summaries reads none.
5. **Import parity.** The legacy (S3) writers create 2 saves, 3 stamps (one with a preview), 2 characters (thumbnail
   and sprites) and 1 effect. Those objects are read back from the legacy buckets with `S3BlobStore`, imported and
   verified.
   - A re-run writes nothing.
   - The games, stamp, character and effect lists equal the legacy lists, with ETags and URLs removed, and need no
     document reads.
   - Stamp reads, thumbnails and sprite sheets are identical.
   - `" ROCK "` is refused in both stores, and the Kelvin-sign name stays distinct from `"key"`.
6. **Refusals.** These are injected as historical data, because the legacy API refuses them today:
   - Rock/ROCK/rock and Guard/guard;
   - a duplicate save path;
   - an id mismatch;
   - an unreadable document;
   - an untrimmed name.

   They give 6 sorted findings, and the blocked import writes no row.
7. **Preflight (#61 review).** Each of these is a finding before any write:
   - an ambiguous path;
   - a save or sidecar over `MaxBody`;
   - a torn save, or a save that is not a JSON object;
   - save metadata naming another game;
   - a duplicate id.

   The caps (2048 objects, 128 MiB, and 512 named items per owner and kind) refuse oversized input before any pairwise comparison. `VerifyAsync` reads every stored sidecar and placement-input body back and compares its bytes.
8. **Conflict.** A different game already at an imported path stops the import with `import.conflict`, and the existing
   game is unchanged.

## Not done here

The cold/warm cache gate for importing legacy published worlds and rolling back is the next batch. It covers:
- the same player URL and revision;
- the direct API;
- an S3 hit on an edge miss;
- an S3 miss with fallback on a never-requested coordinate;
- play across the boundary and again after rollback;
- retained identical cache objects (no purge).

It needs a world-import step from the legacy worlds bucket into the isolated registry. The current suites only seed
that step (see `IntegrationChecks.ModeSwitch`, which records it as a held gate).
