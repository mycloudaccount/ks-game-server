# #155 batch 6: the cold/warm cache gate for importing and rolling back legacy worlds

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch6` (5 checks, offline, in-memory S3 and catalog).

## World import (`Publishing/WorldImport.cs`, internal and unwired)

The input is the legacy worlds bucket read verbatim: `published/{world}.json`, `versions/{hash}.json` and
`games/{owner}/{game}.json`. Every version is imported, because chunk URLs name versions and history must keep
resolving. Each version becomes a `version/{hash}` row whose artifact is the frozen revision, the same artifact a
catalog publish commits. Heads keep the legacy published record, and links keep their world. The import makes one
transaction per world, with at most 90 versions per world.

`Check` lists these blocking findings:

| Finding | Meaning |
| --- | --- |
| `world.badVersion` | A version file is unreadable or hashes to something else. |
| `world.badHead` | A published record is unreadable or names another world. |
| `world.missingVersion` | A head's version is not in the bucket. |
| `world.headMismatch` | A head's version belongs to another world. |
| `world.badLink` | A game link is unreadable. |
| `world.ambiguousLink` | Two games link to one world. |
| `world.linkMismatch` | A link contradicts the head's owner or game. |
| `world.orphanLink` | A link names a world that has no version. |
| `world.tooManyVersions` | A world has more versions than one transaction can hold. |

Two cases are informational notes rather than findings: a head without a link, and history-only worlds.

- **`Apply`** refuses to run while there are findings. A re-run after an interruption skips worlds that were already
  imported identically and continues. A different row at an imported key stops it with `import.conflict`.
- **`Verify`** reads every row back, thaws every version artifact and compares it with the legacy definition, and
  reports any registry row under `version/`, `head/` or `game/` that the bucket does not account for
  (`verify.extraRow`).
- The import never reads, writes or purges the chunk cache bucket.

## Checks

1. **Import.** Ordinary mode publishes 2 worlds, one of them republished, for 3 versions in total. The legacy bucket is
   read back and imported.
   - An import interrupted at its 2nd transaction resumes against the same bucket: it skips the committed world and
     finishes the other.
   - A third run writes nothing.
   - `Verify` is clean, with no extra rows.
2. **Switch, on a warm host and then a cold host, over the same S3 and the imported registry.** Before the switch,
   players requested 4 chunk URLs, including one from the older version. After the switch:
   - those 4 URLs, both world documents and the owner's published-game status serve the same bytes and Cache-Control
     as in ordinary mode;
   - each cached S3 object equals the bytes the API serves (the edge-miss case: CloudFront tries S3 first);
   - 2 coordinates nobody requested serve the generator's own output for the imported version, the same on both
     hosts, with no cache write;
   - the chunk bucket's objects are unchanged, with none removed or rewritten.
3. **Rollback and repeat.** Ordinary mode over the same S3 serves every URL with the same bytes and keeps the retained
   objects. It caches the newly played coordinates with exactly the bytes the switched hosts served. Switching again
   serves the same bytes and agrees with S3 for every URL.
4. **Refusals.** These are blocking findings, and nothing is written:
   - a version file that hashes differently;
   - a head whose version belongs to another world;
   - two games linking one world;
   - a link to a world that has no version.
5. **Extra row.** A stray `head/ghost` row is reported as `verify.extraRow`.

## Not covered here (dev gates)

- Real CloudFront, S3 and DynamoDB.
- The extractor's real S3 transport and signed manifest.
- The Explorer page run with real character packs and Nakama.