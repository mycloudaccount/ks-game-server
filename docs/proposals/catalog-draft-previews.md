# Unsaved terrain and Scene Forge previews on the catalog API (#155, proposal)
Status: **offline, for review (#153 8184909385). Nothing is deployed.**
- It restores Studio's live preview of **unsaved** generation settings and of Scene Forge scenes that aren't saved yet. Today #181 asks you to save first.
- It does that by mapping the **existing** draft contract's preview subset in the production catalog composition.

## The change (server only; 2 files)
- **`PlacementDrafts.cs`:**
  - The draft create and cancel bodies are extracted into `CreateDraft` and `CancelDraft`. The test host's full `MapDrafts` now calls them, so its behaviour is unchanged.
  - A new `MapDraftPreviews` maps **only**:
    - `POST /api/worlds/placement-drafts`: create a full world draft from the unsaved document. `privateOnly: true` is refused with **422**, and library overlays are refused as before;
    - `POST /api/worlds/placement-drafts/cancel`.
  - Both require a signed-in user and send `private, no-store`.
- **`CatalogComposition.cs`:** registers that subset as an `IOptionalEndpoints`, **only when `PublishingCatalog` is on**. With the catalog off nothing is mapped, so the startup proof's forbidden list and the route baseline are unchanged.
- The preview itself is the existing `POST /api/worlds/preview-chunks`, with `draftToken` and `editEpoch`. That path already exists in production.

**Not mapped:**
- `promote`, `resolve`, `GET /{gameId}` and the publication-receipt routes.
- So no draft can **save** or **publish**. The save path, with its `X-Ks-Studio-Fields` guard and compare-and-swap, stays the only way a world is saved. Publish still requires a saved world's placement ticket.

## Safety
- **Ownership:** the draft row's key is the caller's scope plus a random 256-bit token. Another account's use is refused.
- **Fencing:** the draft records the fingerprint of its sources, the world head and the game. **Any later save, publish or library change makes it stale (409)**, and so does a different `editEpoch`.
- **Lifetime:** 10-minute expiry, and cancel closes it.
- **Bounds:** the registry gate's existing limits apply: a document of 4 MiB at most, a plan of 8 MiB at most, request permits, and 503 on storage failure.
- **Writes per draft:** one catalog row plus content-addressed private bodies (the document and the plan). No legacy store, no chunk cache, no published data.
  - Draft rows don't yet expire physically. Row TTL was deferred until after dev, so Studio should **debounce** draft creation (about 1 s after the last edit, or on an explicit Preview).

## Offline evidence
`--draft-previews` 5/5, in the production composition (`DeployPrepChecks.Composed`, catalog on):
1. **An unsaved, never-saved world:** its draft previews its terrain, and anonymous creation is 401. `generation` without a draft is still 400, and nothing is saved.
2. **A saved world with an unsaved edit:** the draft's terrain differs from the saved scene's, and the saved preview and revision are unchanged.
3. **Refused:** another account's use, a wrong edit epoch (409), a stale base revision (409), a draft after a save (409), and a cancelled draft (409).
4. **Only create and cancel exist:** `promote`, `resolve`, the receipt routes and the draft read answer 404/405, and `privateOnly` is 422.
5. **Catalog off:** the route doesn't exist.

**Regressions:**
- the full suite, including the test host's own draft checks ("PlacementHttp default") and every batch, all green;
- deploy-prep 22, studio-fields 9, cutover 7, startup 4, writers 4, flags 5, world 227;
- startup baseline: registrations SAME (272), routes EXPECTED.

## Studio integration (Specter)
1. **Create:** `POST /api/worlds/placement-drafts` with `{ gameId, document, baseRevision, editEpoch }`.
   - `document` is the full world exactly as Studio would save it; it must pass the same canonical-save validation.
   - `baseRevision` is the saved revision (the save's or `GET /api/games/{id}`'s ETag), or `null` if never saved.
   - `editEpoch` is a counter Studio increments per edit session.
   - Reply: `{ draftToken, expires, editEpoch, issues, warnings }`.
2. **Preview:** `POST /api/worlds/preview-chunks` with `{ gameId, sceneId, cx, draftToken, editEpoch }`. Reply: `{ chunks, editEpoch, issues, warnings }`.
3. **On 409** (stale or expired): create a new draft and retry once.
4. **On leaving the world or after a save:** `POST .../cancel` with `{ gameId, draftToken, editEpoch }`. It's best effort; expiry covers the rest.
5. **Keep the saved-scene fallback (#181)** for servers without the catalog.

## Rollout (each step its own go)
1. Review and merge the server PR as `kingdomstack`. The gated dev deploy updates code only, with no resource change, and the postflight is unchanged.
2. Specter's Studio change uses the contract above, proven against `--serve` (now with production's subset only).
3. The staged editor deploy, then the smoke: unsaved terrain previews live, Scene Forge previews a new scene, and save/publish are unchanged.
