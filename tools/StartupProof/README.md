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
