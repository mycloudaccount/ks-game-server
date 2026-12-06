# Kingdom Stack: Revised Architecture

*Companion to "Kingdom Stack: Product vision & technical design" (discussion draft, November 2026). This replaces the draft's sections 02 (generation responsibilities) and 04 (application architecture) with decisions that fit the system that already exists. The product vision and milestones in the draft are unchanged. The world model is refined in section 6 (worlds, scenes and generation).*

**Status:** working draft for discussion. Everything under "Decisions" is agreed; "Open questions" are not.

**Revision, December 2026:** after Experiments 1–3, this revision adds the URL scheme (D13), worlds and scenes (D14), endless scenes with soft edges (D15), and generation with stamp rules (D16). It renames the shared "scene model" to **render model**, so that "scene" only means a place in a world.

---

## 1. Decisions

| # | Decision | Why |
|---|---|---|
| D1 | **ASP.NET (C#) on the backend, TypeScript on the frontend.** | Matches the existing API (`ks-game-server`, .NET 10 on Lambda) and editor (`ks-game-editor`, React + Phaser + PlayCanvas). |
| D2 | **Chunks are generated on the server, in C#, once.** A chunk is a pure function of *(world definition version, generator version, asset manifest version, scene, chunk coordinate)*. It is stored in S3 and served through CloudFront, cached permanently. Clients never generate terrain. | One implementation, so there are no cross-engine determinism problems (V8 versus JavaScriptCore on iOS). Fits the existing Lambda, S3 and CloudFront stack, and stored chunks cost almost nothing. Proven in Experiment 3. |
| D3 | **Nakama from day one for everything real-time:** sessions, presence, authoritative matches and chat. | Proven multiplayer server. Its game logic is written in TypeScript, the frontend language. Proven in Experiment 2. |
| D4 | **Player changes to worlds live in Nakama storage**, one record per world, scene and chunk, written only by server code. | The match code that validates a change is the code that saves it. Base chunks stay pure and cacheable. |
| D5 | **Movement is run by the client and checked by the server.** The client runs 2D side-scrolling physics; the Nakama match checks speed, teleporting and solid tiles against chunk data. | Exploration-first gameplay doesn't need server-run physics. Avoids maintaining physics in two languages. |
| D6 | **One always-on Nakama server for every world**, budget up to about $50 a month. Each scene that has players gets its own **match**, a lightweight room inside that server. A new world adds data, not servers. | Real-time connections stay open, which Lambda can't do. Matches start when the first player arrives and close when the scene is empty, so cost doesn't grow with the number of worlds. |
| D7 | **Studio and Explorer live in one TypeScript monorepo** (`ks-game-editor`, restructured). | The shared render model and both renderers change together in one commit, with no package publishing between repos. |
| D8 | **Server code lives in `ks-game-server`:** ASP.NET, the C# world libraries, the Nakama modules, schemas and infrastructure. | All backend code and infrastructure in one place, deployed by one repo's workflows. |
| D9 | **Rendering is shared through an engine-independent render model**, with a Phaser 2D adapter (Studio) and a PlayCanvas 2.5D adapter (Explorer). | The engines differ, so what's shared is the model, chunk loading, asset catalog and layer depth, not the drawing code. |
| D10 | **One `depth` value per layer** drives Studio's parallax and Explorer's z position, using the same camera math. | Studio's preview matches what players see. |
| D11 | **The asset pipeline (`ks-content-scripts`) generates the 2D-to-3D asset pairing** as a versioned manifest. Studio checks it; worlds name a manifest version. | Pairing is a build output from one source file, so it can't drift. Published worlds don't change when assets are updated. |
| D12 | **JSON Schema is the source of truth for shared data** (world, scene, stamp, chunk, manifest, protocol), generating C# and TypeScript types. | Two languages share the same contracts without hand-copying. |
| D13 | **One domain, separated by path:** `/` is the **world browser** (every published world), `/world/{world-id}` and `/world/{world-id}/{scene-id}` are **Explorer**, and `/studio/…` is **Studio**. `/api/*` and `/chunks/*` stay as they are. | One CloudFront distribution, one certificate and one sign-in cookie for everything. The API stays same-origin, so there's no CORS. Players land on worlds, not on the editor. |
| D14 | **A world contains scenes.** A scene is a separate area, like an overworld, a cave system or a sky realm, with its own terrain, chunks and match. Players move between scenes through portals. | Lets a creator build varied places in one world, with each place generated and cached independently. |
| D15 | **Scenes are endless horizontally, with a fixed height of 128 tiles.** Scenes are fully open by default, with no walls and no end condition. A scene can optionally set an **intended area**. Past it, an `edge` value rises, Explorer adds **atmosphere cues** (fog, fading colour and sound), and the scene's **portal stamp reappears** ahead of the player. | The world should feel wide open. Players are nudged, never stopped. Chunks only need an x coordinate. Answers the former open question on world bounds. |
| D16 | **Generation has three passes:** terrain from the biome, then **generated stamps** placed by rules, then **hand-placed stamps** from Studio's Scene Editor. Stamp rules are data (biome, fit, spacing, chance, edge range, required or repeating), and placement is decided on a global grid, so every chunk gets the same answer whenever it's generated. | Creators get handmade and procedural content together. Rules like spacing stop repetition, such as bridges chained to bridges, and stay deterministic across chunk boundaries. |

---

## 2. System overview

```mermaid
flowchart LR
    subgraph Browser
        Studio["KS Studio<br/>React + Phaser 2D<br/>(desktop), /studio"]
        Explorer["KS Explorer<br/>React + PlayCanvas 2.5D<br/>(desktop + mobile PWA)<br/>/ and /world/*"]
    end

    subgraph Cloudflare["Cloudflare (DNS)"]
        DNS["kingdomstack.org<br/>ws.kingdomstack.org"]
    end

    subgraph AWS["AWS account careflow (us-east-1)"]
        CF["CloudFront"]
        WebS3[("S3: web apps")]
        ChunkS3[("S3: generated chunks<br/>immutable")]
        DataS3[("S3: assets, manifests,<br/>world definitions, saves")]
        API["ASP.NET API on Lambda<br/>.NET 10, ARM64"]
        Cognito["Cognito<br/>user pool"]
        SSM["SSM Parameter Store<br/>secrets, keys"]
        subgraph Lightsail["Lightsail instance (always on)"]
            Nakama["Nakama<br/>TypeScript modules<br/>one match per active scene"]
            PG[("Postgres")]
        end
    end

    Studio --> DNS
    Explorer --> DNS
    DNS --> CF
    DNS -- "wss" --> Nakama
    CF -- "/, /world/*, /studio/*" --> WebS3
    CF -- "/chunks/*" --> ChunkS3
    CF -- "/chunks/* (missing)<br/>and /api/*" --> API
    API --> DataS3
    API --> ChunkS3
    API --> Cognito
    API --> SSM
    API -- "server-to-server RPC" --> Nakama
    Nakama --> PG
    Nakama -- "fetch chunks" --> CF
```

**What each part owns**

| Component | Responsibility |
|---|---|
| CloudFront | One public address for the apps, `/api/*` and `/chunks/*`. Caches immutable content. A CloudFront function picks the app by path (D13). |
| ASP.NET API (Lambda) | Sign-in (Cognito), assets and manifests, the world registry (including the public list of published worlds) and world definitions, chunk generation, saves and preferences, issuing Nakama sessions. |
| Nakama (Lightsail) | Real-time sessions, presence, one authoritative match per active scene, chat, player changes to worlds. |
| Postgres | Nakama's database: accounts, storage (including world changes), chat history. |
| Cloudflare | DNS for the domain. `ws.kingdomstack.org` is DNS only; Caddy on the Nakama server handles TLS (Experiment 2). The proxy can be turned on later for DDoS protection. |

---

## 3. Repositories

```mermaid
flowchart TB
    subgraph Server["ks-game-server"]
        direction TB
        Schemas["schemas/<br/>JSON Schema: world, scene, stamp,<br/>chunk, manifest, protocol"]
        ApiProj["KingdomStackServer.Api<br/>ASP.NET"]
        WorldLibs["KingdomStack.World.*<br/>C# generator, stamp placement"]
        NakamaMods["nakama/modules<br/>TypeScript match, RPCs, hooks"]
        Infra["infra/<br/>CDK (API, CloudFront)<br/>Lightsail + Docker Compose (Nakama)"]
        GenTypes["generated types<br/>C# + TypeScript"]
        Schemas --> GenTypes
        GenTypes --> ApiProj
        GenTypes --> NakamaMods
        WorldLibs --> ApiProj
    end

    subgraph Editor["ks-game-editor (npm workspaces monorepo)"]
        direction TB
        StudioApp["apps/studio<br/>today's editor, at /studio"]
        ExplorerApp["apps/explorer<br/>world browser at /,<br/>worlds at /world/*"]
        RenderModel["packages/render-model<br/>tiles, stacks, stamps, characters,<br/>layers, coordinates"]
        ChunkClient["packages/chunk-client<br/>load base chunk + changes, stream"]
        Catalog["packages/asset-catalog<br/>manifest lookups, 2D/3D pairing"]
        RPhaser["packages/renderer-phaser"]
        RPlay["packages/renderer-playcanvas"]
        Protocol["packages/protocol<br/>generated from server schemas"]
        StudioApp --> RPhaser
        StudioApp --> RPlay
        ExplorerApp --> RPlay
        RPhaser --> RenderModel
        RPlay --> RenderModel
        RenderModel --> Catalog
        ChunkClient --> RenderModel
        ExplorerApp --> ChunkClient
        StudioApp --> ChunkClient
        ExplorerApp --> Protocol
    end

    subgraph Content["ks-content-scripts (Python + Blender)"]
        Pipeline["asset build<br/>GLB, sprite sheets, tile OBJ + faces,<br/>versioned manifest"]
    end

    GenTypes -- "published package<br/>(GitHub Packages)" --> Protocol
    Pipeline -- "upload assets + manifest" --> AssetStore[("S3: assets")]
    Schemas -. "validates manifest" .-> Pipeline
```

- The only dependency between repos is the generated TypeScript types, published from `ks-game-server` and installed by `packages/protocol`.
- Studio uses **both** renderers: Phaser for editing, PlayCanvas for the 3D preview.
- GitHub Actions in the monorepo deploy each app only when its folder or the shared packages change.

---

## 4. Data ownership

| Data | Owner | Store | Notes |
|---|---|---|---|
| Assets (tiles, characters, sounds) | Asset pipeline, then ASP.NET | S3 | Uploaded by `ks-content-scripts`. |
| Asset manifest (2D/3D pairing) | Asset pipeline | S3, versioned, never changed in place | Worlds name a manifest version. |
| World definition (name, scenes, each scene's seed, biome, layer depths, optional intended area and portal, stamp rules and hand-placed stamps) | ASP.NET | S3, versioned | Published versions are never changed. |
| Published world list | ASP.NET | S3 (registry) | Public, read by the world browser at `/`. |
| Stamps (tile patterns) | Studio, then ASP.NET | S3 | Today's stack stamps (`/api/assets/stack-stamps`). Placement rules are part of the world definition. |
| Generated chunks | ASP.NET | S3 + CloudFront | Can be regenerated from the definition at any time. |
| Saves, preferences, characters | ASP.NET | S3 | As today. |
| Accounts | Cognito (identity), Nakama (game account) | Cognito, Postgres | Linked by the Cognito `sub`. |
| Presence, positions, match state | Nakama | Memory | Not saved. |
| Chat, friends, groups | Nakama | Postgres | |
| **Player changes to worlds** | **Nakama** | **Postgres (storage collection)** | One record per world, scene and chunk. Only server code writes; players read. |

---

## 5. Key flows

### 5.1 Sign-in and the Nakama session

Nakama's `server_key` is built into game clients and isn't secret, so Nakama's own custom sign-in must not be callable directly by clients. ASP.NET acts as the trusted middleman instead. Built and tested in Experiment 2 (`docs/experiments/02-nakama-sign-in.md`).

```mermaid
sequenceDiagram
    autonumber
    actor P as Player
    participant E as Explorer
    participant API as ASP.NET API
    participant C as Cognito
    participant N as Nakama

    P->>E: Open kingdomstack.org/world/forgotten-kingdom
    E->>API: GET /api/auth/me
    API-->>E: Not signed in
    E->>API: GET /api/auth/login
    API->>C: Hosted sign-in (code + PKCE)
    C-->>API: Callback with code
    API-->>E: ks_session cookie (HttpOnly)
    E->>API: POST /api/realtime/session
    Note over API: Reads the Cognito sub from the session cookie
    API->>N: RPC issue_session (runtime http_key from SSM)
    Note over N: authenticateCustom(sub) then<br/>authenticateTokenGenerate(userId)
    N-->>API: Nakama session token (1 hour)
    API-->>E: Nakama session token
    E->>N: Open socket (wss://ws.kingdomstack.org)
```

- Before-hooks reject every client sign-in route (custom, device, email and the social ones), so the only route to a Nakama session is through ASP.NET.
- The Nakama `http_key` lives in SSM. The browser never sees it.
- Explorer asks ASP.NET for a new Nakama token before the current one expires.

### 5.2 Loading a chunk

Built in Experiment 3 (`docs/experiments/03-server-chunks.md`). Experiment 4 added the scene ID to the URL and chunk format 2 (`schemas/chunk.v2.schema.json`).

```mermaid
sequenceDiagram
    autonumber
    participant E as Explorer / Studio
    participant CF as CloudFront
    participant S3 as S3 (chunks)
    participant API as ASP.NET (Lambda)
    participant N as Nakama

    E->>CF: GET /chunks/{worldVersion}/{sceneId}/{cx}.json
    alt Cached or stored
        CF->>S3: Read (unless cached)
        S3-->>CF: Chunk
    else First request
        CF->>S3: Read
        S3-->>CF: 403 (missing)
        CF->>API: Fallback origin: generate
        API->>API: Generate in C# (terrain, stamp rules, hand-placed stamps)
        API->>S3: Store chunk (immutable)
        API-->>CF: Chunk
    end
    CF-->>E: Chunk (cached permanently)
    E->>N: Read player changes for this chunk
    N-->>E: Change record (may be empty)
    E->>E: Apply changes to base chunk, build render model, render
```

- The world version hash covers the world definition (every scene), the generator version and the manifest version, so a changed world gets new URLs and never serves stale chunks.
- The CloudFront origin group falls back from S3 to the API on 403 or 404. A missing object gives 403, because CloudFront's access doesn't include listing the bucket.
- Chunks of public worlds need no sign-in, so CloudFront caches one copy for everyone. Private worlds need a different URL policy; see the open questions.
- Measured on dev: about 760 ms for the first request (11 ms of generation), 220 ms from S3, 160 ms from the CloudFront cache, about 1 KB over the wire.

### 5.3 Moving and changing the world

```mermaid
sequenceDiagram
    autonumber
    participant E as Explorer
    participant M as Nakama match for this scene (TypeScript)
    participant CF as CloudFront (chunks)
    participant ST as Nakama storage

    loop About 10 times a second
        E->>M: Position, facing, animation state
        M->>M: Check speed, teleport and solid tiles
        Note over M,CF: Chunk collision data is fetched and cached on first need
        M-->>E: Nearby players' state (interest-managed)
    end
    E->>M: Place sign at tile (x, y)
    M->>M: Validate (reach, permissions, rate limit)
    M->>ST: Write change to the chunk's record
    M-->>E: Broadcast change to players in range
```

### 5.4 Finding and entering a world

```mermaid
sequenceDiagram
    autonumber
    actor P as Player
    participant B as World browser (/)
    participant API as ASP.NET API
    participant E as Explorer (/world/...)
    participant N as Nakama

    P->>B: Open kingdomstack.org
    B->>API: GET /api/worlds (published, public)
    API-->>B: Worlds: name, creator, thumbnail, scenes
    P->>B: Pick a world
    B->>E: /world/{world-id}
    E->>API: GET /api/worlds/{world-id}
    API-->>E: Version, scenes, starting scene, chunk URL template
    E->>N: find_match(world, scene), then join
    Note over P,N: Walking through a portal leaves this scene's match<br/>and joins the next scene's match on the same server
```

- The world list and world details are public. Joining a match needs a sign-in, as in Experiment 2.
- Moving between scenes changes the URL to `/world/{world-id}/{scene-id}`, so a scene can be shared as a link.

---

## 6. Worlds, scenes and generation

### 6.1 Structure

```mermaid
flowchart TB
    World["World<br/>id, name, creator,<br/>published version"] --> S1["Scene: overworld<br/>(starting scene)"]
    World --> S2["Scene: caves"]
    World --> S3["Scene: sky realm"]
    S1 --> C1["Chunks cx = ... -1, 0, 1 ...<br/>64 x 128 tiles, endless"]
    S1 -. "portal" .-> S2
    S2 -. "portal" .-> S1
    S1 -. "portal" .-> S3
```

- **World:** what a creator publishes from Studio. It has a name, a creator and a published version, and it appears in the world browser.
- **Scene:** a separate area with its own seed, biome, layer depths, stamps and portals. One scene is the starting scene.
- **Chunk:** a 64 × 128 tile slice of a scene, identified by `cx` alone, because scenes have a fixed height (D15).

### 6.2 Generation passes (D16)

```mermaid
flowchart LR
    Def["Scene definition<br/>seed, biome, rules,<br/>hand-placed stamps"] --> T["1. Terrain<br/>biome noise to<br/>basic tiles"]
    T --> G["2. Generated stamps<br/>rules on a global<br/>placement grid"]
    G --> H["3. Hand-placed stamps<br/>from the Scene Editor,<br/>exact positions"]
    H --> V["Validation<br/>reachability,<br/>spacing checks"]
    V --> Out["Chunk<br/>tiles + stamp list<br/>+ edge values"]
```

1. **Terrain:** biome noise produces the basic tiles. This is the Experiment 3 generator.
2. **Generated stamps:** stamps are placed where their rules allow. The placement grid is global, so the result never depends on which chunk is generated first.
3. **Hand-placed stamps:** Scene Editor placements go exactly where the author put them. Pass 2 keeps clear of the areas they cover.

### 6.3 Stamp rules

Rules are data in the scene definition, described by JSON Schema (D12). For example:

```json
{
  "stamp": "rope-bridge",
  "biomes": ["forest"],
  "layer": "main",
  "fits": { "gapWidth": [4, 10], "groundOnBothSides": true },
  "spacing": { "sameStamp": 48, "anyStamp": 12 },
  "chance": 0.3,
  "edge": [0, 1]
}
```

| Rule | Meaning |
|---|---|
| `biomes`, `layer` | Where the stamp may appear. |
| `fits` | What the terrain must look like at the spot, such as a gap of a given width with ground on both sides, flat ground or water. |
| `spacing.sameStamp`, `spacing.anyStamp` | Minimum distance, in tiles, to the same stamp and to any stamp. This stops repetition such as bridges chained to bridges. |
| `chance` | How often a suitable spot gets the stamp. |
| `edge` | The range of the scene's `edge` value where the stamp may appear (D15). Lets stamps grow sparse, or appear only past the intended area. |
| `required`, `repeatPastEdge` | For portals: the stamp must exist, and reappears every N tiles past the intended area. |

**Deterministic placement across chunks:**
- The scene is divided into fixed placement slots along x. Each slot's candidate depends only on the seed, the slot position and the terrain there. Terrain is a pure function of position, so it's known for any slot without generating its chunk.
- Spacing conflicts are settled by a priority computed from the slot's hash. A candidate is kept only if no higher-priority candidate breaks its spacing rule. Spacing distances are bounded, so this only needs nearby slots.
- When building a chunk, the generator also checks slots just outside it, as far as the widest stamp. A stamp that crosses a chunk boundary is then drawn the same way from both sides.

### 6.4 Open scenes and soft edges (D15)

- **Fully open scenes** have no intended area. They're endless in both directions, and nothing changes as players travel.
- **Scenes with an intended area** set a start and end x and a fade distance. Past the area, the chunk's `edge` value rises from 0 to 1. The value goes into the chunk data, so generation and rendering agree.
  - **Atmosphere:** Explorer thickens fog, fades colour and lowers ambient sound and music as `edge` rises.
  - **Reappearing portal:** the scene's portal stamp has `repeatPastEdge`, so a player who missed it finds it again ahead.
- **Storage limit:** the API serves chunks up to 10,000 chunk widths from the centre (|cx| ≤ 10,000), about 640,000 tiles. That's far beyond normal play, but the behaviour there still needs deciding (open question).

---

## 7. Rendering: one render model, two renderers

```mermaid
flowchart LR
    Chunk["Base chunk<br/>(from CloudFront)"] --> Merge
    Changes["Player changes<br/>(from Nakama)"] --> Merge
    Merge["chunk-client<br/>merge + stream"] --> Model["render-model<br/>tiles, stacks, stamps,<br/>characters, layers (tile units)"]
    Manifest["asset-catalog<br/>2D + 3D asset per ID"] --> Model
    Model --> Phaser["renderer-phaser<br/>sprites + parallax<br/>(Studio editing)"]
    Model --> PlayCanvas["renderer-playcanvas<br/>3D blocks + GLB characters<br/>(Explorer, Studio preview)"]
```

### Coordinates
- The render model stores everything in **tile units**: x horizontal, y vertical, layer `depth`.
- Each renderer converts to its own engine. Phaser's y-axis points down; PlayCanvas's points up.
- **Gameplay stays 2D.** Collision and movement use the tile grid of the gameplay layer only, so the 2.5D view is visual only.

### Layers, parallax and depth
Each layer has one `depth` value in tile units. Both renderers use the same camera distance `D`, set in the theme or scene definition.

| Layer | `depth` | Studio (Phaser) scroll factor | Explorer (PlayCanvas) |
|---|---|---|---|
| Background | negative, e.g. -6 | `D / (D - depth)`, below 1 (scrolls slower) | z = depth (farther) |
| Main / gameplay | 0 | 1 | z = 0, the only collision layer |
| Foreground | positive, e.g. +2 | above 1 (scrolls faster) | z = depth (nearer) |

- The perspective camera is placed so the gameplay layer appears at the same scale in both views.
- Studio can turn parallax off while editing, so tiles are easier to line up.
- Existing saves get default depths, with Main at 0.

### Tiles (Experiment 1)
- **Light tiles:** textured cubes merged per 16 × 16 section, with hidden faces removed. They held about 60 FPS on the test phone. Detailed voxel tiles held about 20 FPS, so they're kept for a few special tiles or close-ups only.
- **The camera tilts 20° down** at the player so block tops show. Tops use a top image per tile; until the asset pipeline exports one, a stretched copy of the front image's top strip is used.

### Depth haze and backdrops
- **Depth haze (built):** in Explorer, layers behind the gameplay layer blend toward the sky colour, 4 % per tile of depth, so the background (depth -6) is 24 % lighter and bluer. Past a scene's intended area the haze colour follows the fog colour. Layers in front of the gameplay layer aren't hazed.
- **2D parallax backdrop (planned):** an image behind the furthest layer, such as mountains or a sky, that scrolls slower than the world. A creator uploads or picks it in Studio, per scene, with a scroll factor (for example 0.1: it moves a tenth as fast as the camera) and a vertical offset.
  - **Explorer (PlayCanvas):** a textured quad kept at a fixed distance behind the background layer, following the camera. Its texture repeats horizontally, and its offset moves with the camera's x times the scroll factor, so it never runs out in an endless scene. It's drawn before the tiles and isn't affected by the depth haze; past the intended area the fog covers it like everything else.
  - **Studio (Phaser):** a TileSprite behind the layers with the same scroll factor, so the editor shows the same parallax.
  - **Storage:** the image is a creator asset in S3, like other uploads. The backdrop setting goes in the world details, but **outside the version hash**: it doesn't change terrain, so changing it shouldn't give the world new chunk URLs or regenerate its chunks.
### Characters
- **Explorer:** 3D GLB models and animations with PlayCanvas, building on the Character Editor's existing loading and animation code (`CharacterViewportStage`) and its shared asset cache.
- **Studio:** sprites for editing, baked from the same 3D models by `build_spritesheets.py`, so both views of a character match.

### Mobile performance
- Build each chunk as a few merged or instanced meshes, not one mesh per tile.
- Use texture atlases.
- Compress GLBs (meshopt or Draco geometry, KTX2 textures). A body model is about 2 MB today.
- Unload distant chunks.
- Test on real iOS and Android devices.

---

## 8. Asset pipeline and manifest

```mermaid
flowchart LR
    Source["Source assets<br/>(Blender files, textures)"] --> Build["ks-content-scripts<br/>build"]
    Build --> GLB["3D: GLB models,<br/>tile OBJ + face textures"]
    Build --> Sprites["2D: sprite sheets,<br/>tile images (incl. top faces)"]
    Build --> Man["manifest vN<br/>asset ID to 2D + 3D files,<br/>collision, metadata"]
    Schema["manifest JSON Schema<br/>(ks-game-server)"] -. validate .-> Man
    GLB --> S3[("S3 assets")]
    Sprites --> S3
    Man --> S3
    S3 --> StudioCheck["Studio: shows missing 3D versions,<br/>theme overrides"]
    S3 --> WorldDef["World definition<br/>names manifest vN"]
```

- The pairing is generated, never edited by hand. Theme-level overrides, such as a different 3D model for one theme, are saved in the theme or world definition.
- **Fallbacks for assets with no 3D version**, such as creator uploads that are 2D only: Explorer shows a textured box for tiles and a flat billboard for decorations, and Studio warns about it.

---

## 9. Shared types

```mermaid
flowchart LR
    JS["JSON Schema<br/>(ks-game-server/schemas)"] --> CS["C# types<br/>ASP.NET, world libraries"]
    JS --> TSS["TypeScript types<br/>Nakama modules"]
    JS --> PKG["npm package<br/>(GitHub Packages)"]
    PKG --> Mono["ks-game-editor<br/>packages/protocol"]
    JS --> PY["Python validation<br/>ks-content-scripts"]
    OA["OpenAPI (Swashbuckle)"] --> Client["Generated TypeScript<br/>HTTP client"]
```

Covers the world and scene definitions, stamps and stamp rules, the chunk format (`schemas/chunk.v1.schema.json` today), the asset manifest, the Nakama message protocol, and the HTTP API through OpenAPI.

---

## 10. Hosting and deployment

| Piece | Where | How it's deployed | Approx. monthly cost |
|---|---|---|---|
| World browser, Explorer, Studio | S3 + CloudFront, one distribution, routed by path (D13) | GitHub Actions in the monorepo, per app | Free tier |
| ASP.NET API, chunk generation | Lambda (.NET 10, ARM64) | GitHub Actions in `ks-game-server`, CDK | Free tier at current use |
| Chunks, assets, data | S3 | API and pipeline uploads | Cents |
| Nakama + Postgres | **Lightsail 2 GB instance** (`ks-nakama-server`), Docker Compose | `infra/aws/deploy-nakama.ps1` today; GitHub Actions planned | About $12 |
| Backups | Lightsail snapshots (nightly) | Automatic | About $1–2 |
| TLS + WebSockets for `ws.kingdomstack.org` | Caddy (Let's Encrypt) on the Nakama instance; Cloudflare DNS only | Part of the Docker Compose stack | Free |
| **Total new fixed cost** | | | **About $15 a month** |

- **App routing:** today's CloudFront function sends every path without a file extension to the editor. For D13 it changes to: `/world/*` and `/` go to Explorer's page, `/studio/*` goes to Studio's page, and paths with a file extension go to the file.
- **Growth path:** move Postgres to RDS (`db.t4g.micro`, about $15 more) if the database needs it, or move to a larger instance. Both stay under the $50 budget.
- **Single server:** open-source Nakama runs as one server. Running several together needs Heroic Labs' commercial edition, so measure load before planning it. A very busy scene can be split across several matches on the same server.
- **Prices:** these are approximate. Check current AWS pricing before committing.
- **The old local Nakama** (`myServers\kingdom-stack`, version 3.22, modules from the old Blender add-on) is retired. The new modules run on Nakama 3.42.

---

## 11. Consistency and validation

- **Generation only runs in C#,** so chunk-hash tests are ordinary unit tests in `ks-game-server`. Cross-device consistency is no longer a concern.
- **Golden chunks:** a set of fixed seeds and coordinates with known hashes, checked in CI. Changing the generator means bumping its version.
- **Seams:** neighbouring chunks are generated together in tests, and their edges are compared.
- **Stamp rules:** tests generate long runs of chunks and check that no rule is broken, such as two bridges closer than their spacing, and that a stamp crossing a boundary is identical from both sides.
- **Reachability** is guaranteed per chunk (every chunk connects to its neighbours) and around spawn points and portals, not across a whole scene.
- **Movement checks** use the same tile collision data the client uses. Thresholds are tuned against the client's movement limits.

---

## 12. Open questions

1. **Private worlds:** chunk URLs with CloudFront signed cookies, or serve private worlds' chunks through the API?
2. **What happens to a connected player when their Cognito session ends?** Experiment 2 settled token refresh; this part is still open.
3. **Chunk format:** JSON (format 1) for now, then a compact binary format? It needs a version field either way.
4. **Moderation** for chat, signs and the world browser, and its milestone. It has to come before public worlds with chat.
5. **World version migrations:** when a published world gets a new version, what happens to existing player changes?
6. **Studio 3D preview fidelity:** full Explorer rendering, or a simplified preview?
7. **The far outskirts:** what happens near the storage limit (|cx| = 10,000)? For example, a gentle return to the starting area.
8. **Portals between scenes:** how they're placed in Studio, where players arrive, and whether a portal can lead to another world.
9. **World browser:** what's shown (name, creator, thumbnail, player count), how worlds are sorted and searched, and what "published" requires.
10. **Interest management:** in an endless scene, players far apart share one match. When should each player only receive nearby players?
11. **Backdrop images:** size limits, formats (PNG, WebP), and whether a backdrop can be animated or have several parallax layers.

---

## 13. First experiments (milestone 0.1 and 0.2 combined)

```mermaid
flowchart LR
    A["Experiment 1<br/>2.5D on phones<br/>(done)"] --> B["Experiment 2<br/>Nakama sign-in<br/>and shared positions<br/>(done)"]
    B --> C["Experiment 3<br/>C# chunks via<br/>S3 + CloudFront<br/>(done)"]
    C --> D["Experiment 4<br/>scenes, stamp rules,<br/>soft edges<br/>(done)"]
```

| Experiment | Result | Write-up |
|---|---|---|
| 1. Phone rendering | Light tiles hold about 60 FPS on a phone; detailed tiles about 20. | `docs/experiments/01-phone-rendering.md` |
| 2. Nakama sign-in | Sign-in through ASP.NET works; direct Nakama sign-in is blocked; desktop and phone see each other at about 35 ms ping. | `docs/experiments/02-nakama-sign-in.md` |
| 3. Server chunks | The C# generator matches the TypeScript terrain exactly; no seams; about 1 KB per chunk over the wire after the first request. | `docs/experiments/03-server-chunks.md` |
| 4. Scenes, stamps and soft edges | Two scenes, three test stamps placed by rules, fog past the intended area, a reappearing portal. 34 tests pass, including spacing over 2,000 chunks. On the phone the fog builds, the portal reappears and the frame rate holds while chunks stream. | `docs/experiments/04-scenes-stamps-edges.md` |

**Exit criteria for the first experiments, all met:**
- The same seed gives the same chunk hashes on every run.
- There are no visible seams.
- A desktop player and a phone player see each other move in the same world.
