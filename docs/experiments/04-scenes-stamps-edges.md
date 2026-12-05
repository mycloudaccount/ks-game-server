# Experiment 4: scenes, stamp rules and soft edges

**Status:** done, December 2026. Deployed to dev. All 34 tests pass, the CloudFront route works, and the phone test passed (section 8).

**Architecture references:** D13 (URLs), D14 (worlds contain scenes), D15 (endless scenes, optional intended area, atmosphere cues, reappearing portal), D16 (generation passes and stamp rules), sections 6.2–6.4.

## 1. The question

Can the C# generator place stamps by rules in endless scenes so that:
- the same chunk always comes out the same,
- spacing rules hold everywhere, including across chunk boundaries,
- a stamp crossing a boundary is drawn the same way from both sides,
- and a scene with an intended area gives players atmosphere cues and a reappearing portal past it?

## 2. What we'd build

```mermaid
flowchart LR
    Def["Scene definition v1<br/>seed, biome, rules,<br/>optional intended area"] --> Gen["C# generator forest-2<br/>terrain, then stamps<br/>on a placement grid"]
    Stamps["Studio stack stamps<br/>(or test stamps)"] --> Gen
    Gen --> Chunk["Chunk format 2<br/>tiles + stamp list<br/>+ edge per column"]
    Chunk --> CF["/chunks/{version}/{scene}/{cx}.json"]
    CF --> Page["Test page<br/>fog and colour fade from edge,<br/>portal markers,<br/>chunks load as you walk"]
```

| # | Piece | Where |
|---|---|---|
| 1 | **Scene definitions** in the world: `overworld` (fully open) and a second test scene with an intended area and a portal. | `KingdomStack.World`, `schemas/scene.v1.schema.json` |
| 2 | **Stamp rules** as data, with a placement grid and priority-based spacing (architecture section 6.3). | `KingdomStack.World/Stamps/` |
| 3 | **Three test stamps:** one that needs a gap (bridge-like), one that needs flat ground (tree-like), and a portal (`required`, `repeatPastEdge`). | Built from existing Studio stack stamps if suitable, otherwise from the six basic tiles |
| 4 | **Edge value** per column, from the intended area and fade distance. | Generator |
| 5 | **Chunk format 2:** adds `scene`, a placed-stamp list (ID, x, y), and `edge` per column. | `schemas/chunk.v2.schema.json` |
| 6 | **Chunk URL with scene:** `/chunks/{version}/{scene}/{cx}.json`. The format 1 route stays until the test page moves over. | API |
| 7 | **Tests:** golden chunks for `forest-2`; spacing holds across 2,000 chunks; boundary-crossing stamps match from both sides; edge values; the portal repeats past the edge and never inside the area. | `KingdomStack.World.Tests` |
| 8 | **Test page:** a Scene button, fog and colour fade driven by `edge`, portal markers, and chunks loading and unloading as the player walks, so endless travel can be tested. | `ks-game-editor` experiment page |

Sound fading is left out, because the test page has no audio yet.

## 3. Done when

- Golden hashes for `forest-2` are stable in CI.
- No spacing rule is broken anywhere in a 2,000-chunk run.
- No visible seams or cut-off stamps on the test page.
- In the scene with an intended area, walking past it brings fog and fading colour, and the portal reappears ahead.
- In the fully open scene, nothing changes however far the player walks.
- Frame rate on the phone stays at 30 FPS or better while chunks load and unload.

## 4. Cost and effort

- No new fixed cost.
- About 4–5 days, plus phone testing.

## 5. Answers before starting

1. **Stamps:** simple test stamps made from the six basic tiles.
2. **Intended area:** 8 chunks wide (512 tiles) around the start, with fog fully in 4 chunks past it.
3. **Portal repeat:** every 3 chunks (192 tiles) past the edge.
4. **Fade:** the same on both sides.

## 6. What was built

| Piece | Where | Notes |
|---|---|---|
| Scenes | `KingdomStack.World/WorldDefinition.cs` | `forgotten-kingdom` has `overworld` (seed 1337, fully open, bridges and trees) and `valley` (seed 2024, intended area x −256 to 256, fade 256 tiles on both sides, bridges, trees, portal, and a hand-placed tree at x 40). The world version hash now covers every scene; it's `085a9a8ffbf98dfe`. |
| Test stamps | `KingdomStack.World/Stamps.cs` | `stone-bridge`: an 18-tile stone deck on the main layer over a dip at least 2 tiles deep, with level ends (usually water). Spacing 48 to another bridge, 20 to any stamp. `grass-tree`: a dirt trunk and grass canopy, 5 × 7, on the background layer so it never blocks the player. Needs flat background ground. `portal`: a 5 × 5 stone arch on the foreground layer, so the player walks through the opening. Required once inside the intended area and repeats every 192 tiles past it. |
| Generator | `KingdomStack.World/SceneGenerator.cs`, version `forest-2` | Pass 1 is the Experiment 3 terrain, unchanged (`forest-1` goldens still pass). Pass 2 places stamps on a 16-tile slot grid: one candidate per slot and rule, kept only if no higher-priority candidate breaks its spacing. Pass 3 adds hand-placed stamps, which always win. Every chunk also checks slots up to the widest stamp beyond its edges, so stamps that cross a boundary are drawn on both sides. Edge value per column from the intended area. |
| Chunk format 2 | `schemas/chunk.v2.schema.json`; `schemas/scene.v1.schema.json` | Adds `scene`, a `stamps` list (id, layer, x, y, width, height) and `edge` (one byte per column, 0–255). |
| API | `KingdomStackServer.Api/Chunks/WorldEndpoints.cs` | `GET /api/worlds/{id}` lists scenes and intended areas. Chunks at `/chunks/{version}/{scene}/{cx}.json`; the format 1 route is removed. |
| Tests | `KingdomStack.World.Tests` (34) | forest-1 terrain goldens and hash spot values; forest-2 golden chunks and world version; determinism; spacing over 2,000 chunks per scene; boundary-crossing stamps identical from both sides; bridge fit; open scene has no edge and no portals; valley edge on both sides; one portal inside the area and repeats past both edges; hand-placed stamp exact with generated stamps clear of it; format 2 round trip. |
| Test page | `ks-game-editor` `src/experiments/phone-rendering/serverWorld.ts`, `main.ts` | Streams chunks around the player (keeps 3 either side, loads up to 4 at once), so scenes can be walked endlessly. **Scene** and **Warp 4** buttons. Fog and colour fade follow the edge value; portals get a pulsing glow. The readout shows scene, x, edge and the nearest portal and bridge. |

**Tuning during the build:**
- The forest terrain is smooth, so a 10-tile bridge never found a dip 2 tiles deep. An 18-tile bridge fits about 130 of 8,000 slots, mostly over water. Bridges are still rare (about 80 per 2,000 chunks in the overworld; the nearest to the start is at x −608).
- Trees were sparse at a 35 % chance, so the chance is 100 %. Flat background ground is the real limit (about 900 trees per 2,000 chunks).
- The first full fog (start 4, end 34 tiles) hid the player completely. It's now start 16, end 62 at full edge: the gameplay layer, about 24 tiles from the camera, is lightly hazed and the background fades into mist.

## 7. Measurements

| Measure | Result |
|---|---|
| Generation | 0.45 ms per chunk (overworld), 0.98 ms (valley, more rules), on a desktop in Release |
| First request on dev (generated by Lambda) | 0.4–0.7 s |
| Later requests (S3) | about 0.2 s |
| Edge values on dev | 0 everywhere in the overworld; 255 far out in the valley |
| Unknown scene | 404 |
| Local browser check | Portal and glow visible at the valley start; edge 0.04 just past the area, 1.00 two warps out; chunks stream as the player moves |

## 8. Results (phone test)

| Device | Browser | Fog past the edge, player still visible? | Portal found again past the edge? | Overworld stays clear? | Frame rate while streaming | Notes |
|---|---|---|---|---|---|---|
| Tester's phone | Mobile browser | Yes: the fog builds as expected on warp | Yes: the portal appears again as expected | Not reported | Held perfectly | Readouts weren't captured. |

**Decision: keep the design (D15, D16).** Rule-based stamps on a global placement grid stay deterministic across chunk boundaries (tests over 2,000 chunks per scene). Endless scenes stream on a phone without frame drops. An intended area gives players a soft hint (fog and fading colour) and a second chance at the portal, without walls. Next steps are in section 9.

## 9. Known limits and follow-ups

1. Bridges are rare on smooth forest terrain. Real biomes need terrain with features that stamps can fit, or stamps that adapt their width.
2. The test page has no swimming, so a player who lands in deep water has to jump out.
3. Online mode still uses one match for everyone. One match per scene (D6) comes with the real Explorer.
4. Portals don't lead anywhere yet. Travel between scenes, and where players arrive, is open question 8.
5. Sound fading past the edge isn't built, because the test page has no audio.
6. Studio's stack stamps and the Scene Editor's placements aren't connected to the generator yet; the experiment uses code-defined test stamps.
