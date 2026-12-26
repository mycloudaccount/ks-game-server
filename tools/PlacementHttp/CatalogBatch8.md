# #155 batch 8: typed Story Screens, and access gates on the asset path

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch8` (7 checks, offline).

## Typed fields (`StoryScreensBuilder`, `WorldDefinition`)

Story Screens follow Patches' rules confirmed on #153 (#174 `9c44597`/`a279bbf`):

- **`storyScreens`** (world level, after `characters` and before `assetsHash`): `{screens, opening?, attachments}`.
  - Only used screens are published: the opening and attached screens. Unused screens and the creator-only `name`
    are dropped.
  - `play` is always written.
  - `image` is `{library, id, variant}`. The variant is exactly the pinned payload key for this use: it is recomputed
    from the library entry's content hash and the use's framing.
  - `music` and `cue` must be pinned with their roles.
  - Text is kept verbatim within the 80 and 280 character limits.
  - `transition` is `fade` or absent.
- **Triggers** are stable ids: `start` (scene), `arrival`, `exit` and `milestone` (scene plus marker id). They are
  sorted by (kind, scene, id). There are at most 24 screens and 256 attachments.
- **`milestones`** (scene level, new): `{id, x, completes?}` for every flag with a stable id that shows a screen or is
  final, sorted by column. `checkpoints` is unchanged.
- **Refused, all in one 400:**
  - a missing screen;
  - a flag with a screen (or final) but no stable id;
  - a final with no screen;
  - two finals;
  - an exit whose screen has no destination (refused, not dropped);
  - a bad `play` value;
  - a used screen with no title, text or image;
  - a picture that is not pinned at its framing;
  - music or a cue that is not pinned.
- **Absent fields:** a world without Story Screens has no new field, and its hash is unchanged. The batch 7 regression
  still holds.
- **`/api/worlds/{id}`** adds `storyScreens` and each scene's `milestones` only for worlds that have them.

## Asset path gates (#64 review)

- **Authorization on every read.** The world must be published, and the version must be its current one or a
  superseded one inside `RetainFor` (24 h, recorded in `retained/{world}` at each publish). Unpublishing revokes
  every version at once. Unknown, other-world, unpublished, revoked and expired versions answer 404.
- **No caching:** `Cache-Control: no-store` on every asset response, until a CDN revocation policy is approved.
- **Integrity.** A pinned version whose row is missing or names another world answers 503 with `X-Ks-Outcome:
  integrity` and `no-store`, never a substitute. A body must match its payload entry exactly: type, size and SHA-256.
- **Pin row.** An existing `assets/{hash}` row must be identical in every field (payload and each body's blob and
  type), and it is condition-checked in the publish transaction.
- **Ticket binding.** The payload is built before the preview ticket, and its hash, problems and body digests are part
  of the ticket. Media that changes after a preview makes that ticket's publish answer 409 with nothing committed. An
  earlier operation's receipt still returns its result.
- **Failure.** A publish whose commit fails leaves the head, the world list and the earlier version's assets as they
  were.

## Checks

1. **Typed fields.** The world's shape is checked in full: screens, opening, attachments in trigger order, milestones
   with the final flag, and the unused screen left out.
2. **Refusals.** Six rule violations come back in one 400, and nothing is committed.
3. **Absent fields.** A world without screens has no new fields.
4. **Retention and revocation.** One world has versions A, B and C.
   - All three are readable at first.
   - After the window, A and B answer 404 and C stays readable.
   - Unpublishing (after a warm read) makes all three answer 404.
5. **Integrity.** A damaged pinned row answers 503 `integrity` with `no-store`.
6. **Ticket binding.** Changing the media after a preview gives 409 with nothing written. The old receipt is still
   replayed, and a fresh preview publishes.
7. **Failed commit.** The head, the list and the old assets are unchanged.

## Next

- Effects v1: a C# port of Specter's `canonicalPublishedEffects`, checked for parity against his
  `published-effects-v1.json` (copied with provenance). Its cue sounds join this same payload with the `effect-cue`
  role.
- Real curated media and creator media remain gated (see CatalogBatch7.md).