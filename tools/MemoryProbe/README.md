# Player memory checks

Run `dotnet run --project tools/MemoryProbe` from the server root. The probe hosts the API's memory routes on a random loopback port with disposable identities, ephemeral Data Protection keys and conditional in-memory storage. It does not load the normal server configuration. The test-only player header is implemented only in this executable.

To exercise the same routes from Explorer, build this project, then run the following from the editor root with Edge installed.

```sh
node tools/save-integrity/quick-exit.mjs /path/to/MemoryProbe/bin/Debug/net10.0/MemoryProbe.dll
node tools/save-integrity/account-isolation.mjs
```

## Contract and deployment order

1. Ship the API first. All instances need the same ASP.NET Data Protection key ring and application name. On AWS the existing DataProtection SSM path provides this. Verify forwarding of the X-Memory-* headers and both bound paths through the dev proxy before releasing the client.
2. A signed-in GET of `/api/worlds/{id}/memory` returns the existing JSON with X-Memory-Owner (URI-escaped identity ID), X-Memory-Binding (12-hour protected owner and world binding) and X-Memory-Revision. Treat bindings as transient. Never log or persist them.
3. PUT the existing bodies to `/api/worlds/{id}/bound-memory` or its `/place` child. Send the binding and revision, plus a fresh UUID in X-Memory-Write. On success use the acknowledged revision and refreshed binding. Wrong or expired bindings get 403. A stale revision or lost storage race gets 412. Re-read and verify the player before resuming. Never retry through legacy endpoints.
4. Old clients keep their routes and limitations. The initial revision is the existing ETag or "empty" for a missing blob. Subsequent writes set memoryrevision in blob metadata. Content, path and JSON schema stay unchanged. Position saves preserve the rest of the document.
5. To roll back, revert Explorer first. Keep bound endpoints available until updated tabs drain. A legacy API cannot process a bound PUT, and clients cannot start against an API missing the required response headers. No data conversion is required.
