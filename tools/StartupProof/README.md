# #155 ordinary start-up proof

Shows that the disabled catalog code (and the `AWSSDK.DynamoDBv2` package reference) changes nothing about ordinary API start-up. Not shipped. No cloud access: S3 is replaced with a fake that fails on any call, and the packaged run has no reachable AWS endpoint.

```sh
dotnet run -c Release --project tools/StartupProof
```

What it checks:

1. In-process start-up (`WebApplicationFactory`, Production) with five settings variants: none, `false`, `true`, an invalid value, and a set of plausible catalog keys. The sorted route inventory (65 routes), the dependency registrations (277) and the HTTP answers to six probes must be identical in every variant.
2. No registration or route mentions the placement or catalog types (`AsyncCatalog`, `ConditionalRegistry`, `ICatalogTransport`, `IPrivateBodies`, `DynamoCatalogTransport`, `S3PrivateBodies`, `IAmazonDynamoDB`, `LocalPlacementHost`) or `placement-drafts`, and there are zero storage calls during start-up and the probes.
3. Negative control: a deliberately added catalog registration is caught by both the forbidden-name scan and the inventory comparison, so the checks can fail.
4. The packaged API (`dotnet publish`, run as a separate process on a loopback port, Production, fake credentials, an unreachable AWS endpoint) answers the same six probes identically with and without forced-on settings, and draft and placement routes answer 404 or 405.

Limits: the inventories are compared across settings at this head, not against a binary built from the previous head. The editor's Studio and Explorer builds are not covered here.

## Legacy writer matrix

```sh
dotnet run -c Release --project tools/StartupProof -- --writers
```

Drives every write entry point of the real API over HTTP (`WebApplicationFactory`, Development, configured test identity) twice: as ordinary start-up (control) and with the isolated registry injected. Storage is an in-memory S3 fake with `fake-*` bucket names; the run aborts if any resolved store is not a fake bucket (the Development settings otherwise point at real Azure dev storage). Before each run an ordinary host seeds one stack stamp and one character in the same fake storage, so update, sprite and delete rows target real objects.

Checks:

1. Control: all 10 fenced source writers (canonical save, raw upload, game delete, stamp create/update/delete, character create/update/sprites/delete) write placement inputs. This proves the request bodies reach storage.
2. Injected: every fenced row, including legacy publish and unpublish, makes zero storage writes.
3. Injected: no endpoint, fenced or not, writes a save, upload, stamp, character or world row.

Findings printed by the run (not failures):

- Fenced writers fail closed and answer **409** over HTTP (`CatalogExceptionFilter`; they answered 500 before slice 1). Catalog-aware replacements for games are in slice 1 (`tools/PlacementHttp/CatalogWriters.md`); stamps and characters follow.
- Still active with the registry injected, outside placement inputs: preferences save/delete, client message read/dismiss/read-all (stored in the preferences bucket), player memory, and the **chunk cache writer** for built-in world versions (`WorldEndpoints` writes `chunks/{version}/...` to the chunk bucket). The proposal requires the chunk cache writer to be included before activation.
- Particle effect rows are not exercised: the bodies used are rejected with 400, so the matrix shows no write either way. Effects still need pinning or blocking before activation.
- Unauthorized access is not covered here (configured identity). Legacy publish and unpublish answer 404 in the control run (no published world), so only their injected no-write result is evidence.
