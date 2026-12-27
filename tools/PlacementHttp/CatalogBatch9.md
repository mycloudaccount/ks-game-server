# #155 batch 9: exact Story Screens and effects v1, and the runnable local host

Run: `dotnet run -c Release --project tools/PlacementHttp -- --catalog-batch9` (6 checks, offline).
Local host: `dotnet run -c Release --project tools/PlacementHttp -- --serve [port]`. HTTP smoke test:
`node tools/PlacementHttp/local-serve/smoke.mjs` (7 steps).

## Story Screens: the C# twin of Patches' reference (editor `68021ea`)

- **`StoryScreensBuilder.Build(world, payload)`** ports `buildPublishedStoryScreens` exactly: the same rules, the same
  problems and the same order.
  - `WorldOf(save)` ports `cutawayWorldOf`.
  - Strings are read with every escape decoded and lone surrogates kept, so "broken character" is refused by name.
- **Server-only checks (`RevisionProblems`).** After the shared rules, attached arrivals, exits and milestones must be
  in the built scene, and an exit must still have a destination after links are resolved.
- **`StoryScreensText`** writes the exact canonical text: UTF-8 literal, only `\"`, `\\` and `\n` escaped, keys in
  order, `transition` always written.
  - `WorldDefinition.storyScreens` and `SceneDefinition.milestones` serialize as that raw text, so the version hash
    covers those exact bytes.
  - They read back to the same text and hash.
- **Fixture:** `published-story-screens/golden-v1.json`, a byte copy at `68021ea` (blob `0e2b1bc`, LF SHA-256
  `caaf3451…76fa`). It has 3 canonical cases, 2 absent and 19 refusals.

## Effects v1: the C# twin of Specter's reference (editor `409247d`)

- **`PublishedEffects.Build(game.effects, layout, effect-cue sounds)`** ports `canonicalPublishedEffects` together with
  the `worldProblems`, `validateCue` and `validateBindings` rules.
  - Numbers are millionths, rounded half away from zero, with -0 written as 0.
  - Key orders are fixed, presets are referenced by ID only, and only named cues are published.
  - Assignments for scenes or enemies the revision doesn't have are dropped with the reference's warning.
  - Duplicate JSON keys are refused.
- **Publish wiring.**
  - The layout is the built revision's scenes and placed enemy brick IDs.
  - Every named cue's sound is pinned in the same payload with the `effect-cue` role.
  - `WorldDefinition.effects` is the raw canonical text, placed between `characters` and `storyScreens`.
  - `/api/worlds/{id}` serves `effects`.
  - Publish warnings are now returned on the verified publish path too.
- **Fixture:** `published-effects/published-effects-v1.json`, a byte copy at `409247d` (blob `7b58b90`). It has 5
  canonical cases, 2 absent and 14 refused, plus the frozen preset list, which must equal the server's.
- **Contract scope:** problem wording is not part of the contract; refusal is. A seeded differential against the TS
  reference, to widen acceptance coverage beyond the fixture, is a good next step.

## Asset path (#65 review)

- Retention is bounded to 8 superseded versions per world, oldest out first.
- An unchanged republish retains nothing extra. A rollback to earlier content makes that version current.
- After an unpublish, a later republish serves only its own version.
- A body that the payload lists but the pinned row lacks is 503 `integrity`. An unlisted body is 404.

## Checks

1. Story Screens parity with the whole golden.
2. The version JSON embeds the exact canonical text and reads back.
3. A saved document goes through `WorldOf`.
4. Effects parity with the whole fixture.
5. Retention edges.
6. Effects publish end to end: canonical text in the details, the effect-cue pin, a dropped-override warning, refusals
   for an unknown cue and an outside sound, and no field when there are no effects.

## Still open

- Real curated media (content-built renditions and measured sample counts behind `IAuthoritativeMedia`).
- Creator media: there is no server library yet, and it is refused.
- A CDN cache policy for asset reads.
- Moving the shared TypeScript serializers into a package is Patches' and Hazel's call.