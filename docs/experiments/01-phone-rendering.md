# Experiment 1: 2.5D rendering on phones

*Part of the [Kingdom Stack architecture](../architecture/kingdom-stack-architecture.md). First of three short experiments that test the riskiest assumptions before the full build.*

**Status:** plan, not started. **Estimated effort:** 3–4 working days, plus device testing.

---

## 1. The question

> Can KS Explorer render the Studio's tiles and characters in 2.5D with PlayCanvas, at a playable frame rate and without running out of memory, on a mid-range iPhone and Android phone?

If the answer is no, the rendering approach (tile representation, chunk size, number of layers) changes **before** the scene model and Explorer are built around it.

## 2. What we already know about the assets

Checked against the dev bucket (`game-assets/tiles/tiles_bundle.zip` and the `meshtint-characters` pack):

| Asset | What's there | Consequence for this experiment |
|---|---|---|
| Tiles (6: `minecraft_dirt`, `minecraft_dirt_grass`, `minecraft_sand`, `minecraft_stone`, `minecraft_water`, `minecraft_waterfall`) | One `.obj` per tile: a 1 × 1 voxel-style mesh, origin at bottom centre, **about 970 faces**, one `palette` material with 3 texture coordinates | Drawn naively, a full 64 × 128 chunk could reach millions of triangles. Too many for a phone, so a lighter representation has to be tested alongside it. |
| | The `.obj` files reference `minecraft_dirt.mtl` and a palette texture, but **neither is in the bundle** | Without them the meshes have no colours. Either export the `.mtl` and palette from Blender, or use the side images as textures for the experiment. |
| | Four 256 × 256 PNG side views per tile (`__front`, `__back`, `__left`, `__right`) | The Studio's 2D images. Usable as face textures for a cube version of each tile. |
| Characters | `character-01/02/03.glb`, about 1.9–2.0 MB each, with animations embedded (the manifest's `embeddedAnimationsInRuntimeGlb: true`). Costume and skin textures are separate PNGs applied at runtime. | Reuse the Character Editor's loading code (`CharacterViewportStage`, now with a shared asset cache). One body plus one costume is enough here. |

## 3. What we compare

```mermaid
flowchart LR
    Chunk["Sample chunk<br/>64 x 128, 3 layers"] --> A["A. Detailed tiles<br/>voxel OBJ per tile,<br/>GPU instancing"]
    Chunk --> B["B. Light tiles<br/>cubes with side textures<br/>from an atlas, merged per chunk,<br/>hidden faces removed"]
    A --> M["Measure on<br/>desktop, iPhone, Android"]
    B --> M
    Char["Character GLB<br/>+ costume texture"] --> M
    M --> D{"Meets targets?"}
    D -- "A passes" --> UseA["Use detailed tiles"]
    D -- "only B passes" --> UseB["Use light tiles in play,<br/>detailed for close-ups"]
    D -- "neither" --> Fix["Reduce: chunk size,<br/>layers, render scale"]
```

| | A. Detailed tiles | B. Light tiles |
|---|---|---|
| Geometry | The tile's own voxel mesh | A 1 × 1 × 1 cube |
| Look | Matches the 3D asset | Flat faces with the Studio's side images |
| Draw method | One instanced draw per tile type | A few merged meshes per chunk and layer; faces between filled cells are skipped |
| Expected cost | High triangle count, low draw calls | Low triangle count, low draw calls |

## 4. Scope

**In**
- A synthetic 64 × 128 chunk from a small TypeScript script: surface noise, a few caves, all 6 tile types. Not the real C# generator, which isn't needed to test rendering.
- Three layers using the architecture's depth rule: Background (`depth = -6`), Main (`0`), Foreground (`+2`), with a perspective camera.
- 1 chunk and 3 chunks side by side (the realistic visible range).
- One character model, walking and jumping on the Main layer, with simple tile collision.
- Keyboard controls on desktop, a touch joystick and jump button on phones.
- An on-screen readout of measurements (section 6).

**Out**
- The real generator, Nakama, multiplayer, Studio integration, saving.
- Final art quality, lighting tuning, sound.

## 5. Where it lives and how to open it

- **Code:** in `ks-game-editor` as an extra Vite page, `experiments/phone-rendering/`, so it builds and deploys with the editor through the existing GitHub Actions workflow and lands on the dev site. The editor app itself is untouched. The monorepo restructure isn't needed yet.
- **Assets:** loaded through the real `/api/assets/*` endpoints, so the test includes the actual delivery path (CloudFront, Lambda, S3 and the shared cache).
- **Opening it on a phone:**
  1. Sign in on the dev site, `https://dn2b9xiqserj6.cloudfront.net`, on the phone.
  2. Open `https://dn2b9xiqserj6.cloudfront.net/experiments/phone-rendering/index.html`.
  
  Use the full `index.html` URL. Paths without a file extension go to the editor because of the CloudFront fallback.

## 6. Measurements and targets

| Measure | How | Target |
|---|---|---|
| Frame rate | Average and 1% low over 30 s while walking | Desktop 60; phones **at least 30**, ideally 60 |
| Frame time | Readout, milliseconds | Under 33 ms on phones |
| Draw calls, triangles | PlayCanvas stats | Recorded for comparing A and B |
| Memory | Chrome: JS heap. All devices: estimated GPU memory from textures and buffers (PlayCanvas stats) | No tab reloads or crashes. Estimated GPU memory under about 300 MB. |
| Load time | From opening the page to the first frame with the chunk and character | Under 5 s on a 4G or good Wi-Fi connection after the first visit |
| Download size | Bytes for tiles and character | Recorded. Feeds the compression decision. |
| Stability | 5 minutes of play, including rotating the phone | No crash, no tab reload, no lost WebGL context |

**iOS limitation:** detailed Safari profiling needs a Mac with Safari's Web Inspector. Without one, the on-screen readout and the stability check are the iPhone measurements. That's enough to make the decision.

## 7. Steps

| # | Step | Effort | Done when |
|---|---|---|---|
| 1 | Sample chunk generator (TypeScript) and the shared tile-unit coordinates | 0.5 day | The same seed gives the same chunk. All three layers filled. |
| 2 | Tile representation B: texture atlas, merged meshes per chunk and layer, hidden faces removed | 1 day | 1 and 3 chunks render on desktop |
| 3 | Tile representation A: instanced voxel meshes (needs the `.mtl` and palette, or a stand-in colour) | 0.5 day | Same scenes render with A, switchable at runtime |
| 4 | Character, camera follow, collision, desktop and touch controls | 1 day | Walk and jump across the chunk on desktop and a phone |
| 5 | Measurement readout, published to the dev site | 0.5 day | Readout visible. Results can be copied as text. |
| 6 | Device runs and write-up | 0.5 day + your testing | Results table filled in (section 8), decision recorded |

## 8. Results

Measured by eye from the on-screen readout on the tester's phone, December 2026. The exact phone model and the full readouts weren't captured. Blank cells weren't measured.

| Device | Browser | Tiles | Chunks | Avg FPS | 1% low | Draw calls | Triangles | GPU MB (est.) | Load s | Stable 5 min |
|---|---|---|---|---|---|---|---|---|---|---|
| Tester's phone | Mobile browser | A | 3 | ~20 | | ~179 | ~17 M in scene | | | |
| Tester's phone | Mobile browser | B | 3 | ~60 | | ~25 | ~40 k in scene, ~10 k drawn | 12 | | |
| Desktop, headless Chrome (software GPU) | Chrome | B | 3 | not meaningful | | 23–26 | ~40 k in scene, ~10 k drawn | 12 | 0.9–2.6 | |

Load size for both options: 3.33 MB (tile bundle and character).

**Decision: B, light tiles.** B holds about 60 FPS on the phone, well above the 30 FPS target. A falls to about 20 FPS, because it draws about 300 times as many triangles (roughly 17 million for 3 chunks). Textures for A would not help, because they add cost. Detailed models stay an option for a few special tiles or close-ups.

**Look changes made during testing, kept as the Explorer's starting point:**
- **Camera tilt:** the camera pitches 20° down at the player, so block tops show. The flat side view stays available.
- **Cube tops:** the tile bundle has no top images, so tops use a stretched copy of the top strip of the front image. That gives grass blocks a green top. Follow-up: have the asset pipeline (`ks-content-scripts`) export a real top image per tile.
- **Background relief:** a solid background wall reads as flat, because only front faces show. The background now has openings and a stepped skyline, so tops, sides and undersides show there too. Follow-up: the real C# generator should give the background layer the same kind of relief.
- **Movement:** walk at 2.5 tiles/s, run at 5 tiles/s. RUN is a tap-to-toggle button on touch screens.

**Not yet measured:** a second, lower-end phone; iPhone vs Android; the 5-minute stability run; load time on 4G. These matter before launch but don't change the A vs B decision.

## 9. Before starting

1. **Which phones?** The iPhone and Android models you'll test on. They set the "mid-range" baseline for the targets.
2. **Tile colours:** re-export the tile `.mtl` and palette texture from Blender into the bundle, or run option A with a stand-in colour for now?
3. **Targets:** are 30 FPS minimum on phones and a 5 s load acceptable for the first version?
