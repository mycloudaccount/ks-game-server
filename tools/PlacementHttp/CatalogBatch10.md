# #155 batch 10: Story Screens progress in world memory, and receipts that replay warnings

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch10` (6 checks, offline).

## Story Screens progress (Patches' request on #153, assigned to #155 by Hazel)

- **Field.** `WorldMemoryDocument.storyScreens` is optional and written only when set:
  `{ "seen": {key: true}, "pending": {key: true}, "completed": {key: true} }`.
- **Strict.** These answer 400 with a named problem, and nothing is stored or truncated:
  - the field is not an object, or is null;
  - a map is not an object;
  - a value is not `true`;
  - a key is empty, over 400 characters, or `__proto__`, `constructor` or `prototype`;
  - a map has more than 512 keys;
  - a field other than seen, pending and completed;
  - a duplicate key.
- **Capability.** `X-Memory-Story-Screens: 1` is sent on every GET and every accepted PUT (full, bound and
  position-only).
- **Preservation.** A save without the field keeps the stored progress. That covers an older client's full save, a
  bound progress save and a position-only save. Only an explicit `X-Memory-Mode: reset` clears it.
- **Unchanged behaviour.** Revisions, CAS (a stale progress precondition is still 412), the binding token and account
  isolation work as before.
- **Stricter than the client parser.** An unknown field inside `storyScreens` is refused, where Patches'
  `parseProgressStrict` ignores it. This is deliberate, so nothing unvalidated is stored.

## Publish receipts

A receipt now keeps the warnings its publish reported. Replaying the same operation returns the original version and
the original warnings, which used to be empty on replay.

## Checks

1. The field is stored and read back, and the capability header is present.
2. An older client's full save and a position-only save keep the progress.
3. Ten malformed fields are refused and nothing is stored.
4. A bound save without the field keeps it, a stale precondition is still 412, and a reset clears it.
5. Account isolation.
6. A receipt replays its warnings.