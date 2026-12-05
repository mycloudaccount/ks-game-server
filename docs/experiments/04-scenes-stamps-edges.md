# Experiment 4: scenes, stamp rules and soft edges

**Status:** planned, December 2026.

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

## 5. Questions before starting

1. **Stamps:** use existing Studio stack stamps (which ones?), or simple test stamps made from the six basic tiles?
2. **Intended area for the test scene:** for example 8 chunks wide (512 tiles) around the start, with fog fully in by 4 chunks past it?
3. **Portal repeat distance:** for example, every 3 chunks (192 tiles) past the edge?
4. **Should the edge fade be the same on both sides** of the intended area, or could a scene fade on one side only?
