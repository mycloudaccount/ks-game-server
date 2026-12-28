# #155 batch 7: the single catalog asset pin and read path

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch7` (7 checks, offline).

## Building the payload (`Publishing/PublishedAssetsSources.cs`)

The server builds the payload. Nothing the client measured is used.

- **References.** At publish, `StoryScreenMedia(save)` collects the picture, music and cue of every Story Screen that is
  the opening or is attached to a marker. Unattached screens are not published, so their media is not pinned. An
  attachment to a missing screen is a problem.
- **Media source.** The references are resolved against `IAuthoritativeMedia`, the server's own curated library. The
  bytes come from there, never from an upload.
  - **Pictures:** the server computes the variant key from the curated source hash and the screen's framing (cover
    with its focus in hundredths, or contain, at 1600×900). The library must hold exactly that rendition, and it must
    sniff as a still WebP, PNG or JPEG whose header size is 1600×900. There is no substitution under a claimed hash,
    because the client sends no hash.
  - **Sounds:** the type is read from the signature. Duration and decoded size are derived from the library's recorded
    sample counts (frames, rate, channels):
    - `durationMs = frames × 1000 / rate`;
    - `decodedBytes = max(frames, ceil(frames × 48000 / rate)) × channels × 4`, which is float32 after resampling to
      the largest Web Audio context rate.
    - For WAV the recorded counts must match the header.
- **Fail closed.** Creator pictures fail closed because there is no server-side creator library yet. A composition
  without media refuses any reference.
- **Payload.** `PublishedAssets.Build` plus `CheckPublishLimits` (shared with batch 3) produce it. Every problem comes
  back in one 400 refusal, and nothing is committed.

## Pin (`ConditionalRegistry`)

`Prepare` builds the payload from the save, so preview and publish agree. When there are assets, the world definition
carries `AssetsHash`. It is the last property and is written only when not null, so worlds without assets keep their
bytes and version hash.

`Publish` stages the payload and every body immutably, then writes `assets/{assetsHash}` in the same transaction as
the version and head. The row is `AssetsRow`: world, payload and bodies by SHA-256. An existing row must be identical.

## Read (`WorldEndpoints`)

- `GET /assets/{version}/manifest.json` serves the payload, after checking that it is canonical for the world and
  hashes to the version's pin.
- `GET /assets/{version}/{bytesHash}` serves a body only if it is listed in that version's payload with the same
  type and its bytes hash to it.
- Both are version-addressed and anonymous. Since batch 8 they are `no-store` and authorized on every read (see CatalogBatch8.md). A stored object that fails verification answers 503 with
  `no-store`. Unknown, unlisted or malformed addresses answer 404. Ordinary mode answers 404 (it pins no assets).
- `/api/worlds/{id}` adds `assetsHash` and `assetsUrl` only for worlds that pin assets. Other worlds' details are
  byte-identical to before.
- The verified publish path now returns a `PublishException` as 400 with its message, the same as ordinary mode,
  instead of an unhandled 500.

## Startup

The two GET routes were added to `tools/StartupInventory/expected-changes.txt` after review. Nothing else changes.

## Checks

1. **Version-hash regression.** The built-in world and three Studio-built worlds (with and without #166's fields) keep
   the hashes they had at `acdc807`.
2. **Pin and read.** The opening screen uses a curated picture, music and a cue.
   - The payload is the server's own: the exact cover rendition, a PNG type from its bytes, a cue of 100 ms with
     4800 × 1 × 4 decoded bytes (checked against its WAV header), and music of 16 666 ms.
   - The manifest verifies against the pin, and each body is served byte-for-byte with its type.
   - Unlisted, malformed and unknown addresses answer 404.
3. **Pinning.** After the curated cue changes, a republish gets a new `assetsHash`. The earlier version keeps serving
   its own manifest and cue, and the old cue is not readable through the new version.
4. **Refusals.** One 400 names all of these, and nothing is committed:
   - a creator picture;
   - a sound outside the library;
   - a missing rendition;
   - an attachment to a missing screen;
   - a measurement that contradicts the WAV header.
5. **Plain world.** It has no `assetsHash` field and no manifest.
6. **Corruption.** A corrupted store answers 503 with `no-store` and recovers afterwards.
7. **Ordinary mode.** The asset routes answer 404.

## Open (waiting for confirmations or dev)

- The typed Story Screens and effects fields in `WorldDefinition` wait for Patches and Specter to confirm the exact
  shapes and fixtures (proposal on #153). Effects sounds will join the same payload builder.
- The real curated library behind `IAuthoritativeMedia`, meaning content-built renditions and recorded sample counts,
  is a dev and content gate.
- Creator media needs a server-side creator library and an approved decoder; until then it fails closed.