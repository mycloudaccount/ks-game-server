# Kingdom Stack: Revised Architecture

*Companion to "Kingdom Stack: Product vision & technical design" (discussion draft, November 2026). This replaces the draft's sections 02 (generation responsibilities) and 04 (application architecture) with decisions that fit the system that already exists. The product vision, world model and milestones in the draft are unchanged.*

**Status:** working draft for discussion. Everything under "Decisions" is agreed; "Open questions" are not.

---

## 1. Decisions

| # | Decision | Why |
|---|---|---|
| D1 | **ASP.NET (C#) on the backend, TypeScript on the frontend.** | Matches the existing API (`ks-game-server`, .NET 10 on Lambda) and editor (`ks-game-editor`, React + Phaser + PlayCanvas). |
| D2 | **Chunks are generated on the server, in C#, once.** A chunk is a pure function of *(world definition version, generator version, asset manifest version, chunk coordinates)*. It is stored in S3 and served through CloudFront, cached permanently. Clients never generate terrain. | One implementation, so there are no cross-engine determinism problems (V8 versus JavaScriptCore on iOS). Fits the existing Lambda, S3 and CloudFront stack, and stored chunks cost almost nothing. |
| D3 | **Nakama from day one for everything real-time:** sessions, presence, authoritative matches and chat. | Proven multiplayer server. Its game logic is written in TypeScript, the frontend language. |
| D4 | **Player changes to worlds live in Nakama storage**, one record per chunk, written only by server code. | The match code that validates a change is the code that saves it. Base chunks stay pure and cacheable. |
| D5 | **Movement is run by the client and checked by the server.** The client runs 2D side-scrolling physics; the Nakama match checks speed, teleporting and solid tiles against chunk data. | Exploration-first gameplay doesn't need server-run physics. Avoids maintaining physics in two languages. |
| D6 | **One always-on server for Nakama**, budget up to about $50 a month. | Real-time connections stay open, which Lambda can't do. |
| D7 | **Studio and Explorer live in one TypeScript monorepo** (`ks-game-editor`, restructured). | The shared scene model and both renderers change together in one commit, with no package publishing between repos. |
| D8 | **Server code lives in `ks-game-server`:** ASP.NET, the C# world libraries, the Nakama modules, schemas and infrastructure. | All backend code and infrastructure in one place, deployed by one repo's workflows. |
| D9 | **Rendering is shared through an engine-independent scene model**, with a Phaser 2D adapter (Studio) and a PlayCanvas 2.5D adapter (Explorer). | The engines differ, so what's shared is the model, chunk loading, asset catalog and layer depth, not the drawing code. |
| D10 | **One `depth` value per layer** drives Studio's parallax and Explorer's z position, using the same camera math. | Studio's preview matches what players see. |
| D11 | **The asset pipeline (`ks-content-scripts`) generates the 2D-to-3D asset pairing** as a versioned manifest. Studio checks it; worlds name a manifest version. | Pairing is a build output from one source file, so it can't drift. Published worlds don't change when assets are updated. |
| D12 | **JSON Schema is the source of truth for shared data** (world, stamp, chunk, manifest, protocol), generating C# and TypeScript types. | Two languages share the same contracts without hand-copying. |

---

## 2. System overview

```mermaid
flowchart LR
    subgraph Browser
        Studio["KS Studio<br/>React + Phaser 2D<br/>(desktop)"]
        Explorer["KS Explorer<br/>React + PlayCanvas 2.5D<br/>(desktop + mobile PWA)"]
    end

    subgraph Cloudflare["Cloudflare (DNS, free proxy)"]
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
            Nakama["Nakama<br/>TypeScript modules"]
            PG[("Postgres")]
        end
    end

    Studio --> DNS
    Explorer --> DNS
    DNS --> CF
    DNS -- "wss" --> Nakama
    CF -- "/" --> WebS3
    CF -- "/chunks/*" --> ChunkS3
    CF -- "/api/*" --> API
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
| CloudFront | One public address for the apps, `/api/*` and `/chunks/*`. Caches immutable content. |
| ASP.NET API (Lambda) | Sign-in (Cognito), assets and manifests, world registry and definitions, chunk generation, saves and preferences, issuing Nakama sessions. |
| Nakama (Lightsail) | Real-time sessions, presence, authoritative matches, chat, player changes to worlds. |
| Postgres | Nakama's database: accounts, storage (including world changes), chat history. |
| Cloudflare | DNS for the domain. `ws.kingdomstack.org` is DNS only; Caddy on the Nakama server handles TLS (Experiment 2). The proxy can be turned on later for DDoS protection. |

---

## 3. Repositories

```mermaid
flowchart TB
    subgraph Server["ks-game-server"]
        direction TB
        Schemas["schemas/<br/>JSON Schema: world, stamp, chunk,<br/>manifest, protocol"]
        ApiProj["KingdomStackServer.Api<br/>ASP.NET"]
        WorldLibs["KingdomStack.World.*<br/>C# generator, stack and stamp engines"]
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
        StudioApp["apps/studio<br/>today's editor"]
        ExplorerApp["apps/explorer<br/>new"]
        SceneModel["packages/scene-model<br/>tiles, stacks, stamps, characters,<br/>layers, coordinates"]
        ChunkClient["packages/chunk-client<br/>load base chunk + changes, stream"]
        Catalog["packages/asset-catalog<br/>manifest lookups, 2D/3D pairing"]
        RPhaser["packages/renderer-phaser"]
        RPlay["packages/renderer-playcanvas"]
        Protocol["packages/protocol<br/>generated from server schemas"]
        StudioApp --> RPhaser
        StudioApp --> RPlay
        ExplorerApp --> RPlay
        RPhaser --> SceneModel
        RPlay --> SceneModel
        SceneModel --> Catalog
        ChunkClient --> SceneModel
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
| World definition (seed, theme, biome rules, overrides, layer depths) | ASP.NET | S3, versioned | Published versions are never changed. |
| Generated chunks | ASP.NET | S3 + CloudFront | Can be regenerated from the definition at any time. |
| Saves, preferences, stamps, characters | ASP.NET | S3 | As today. |
| Accounts | Cognito (identity), Nakama (game account) | Cognito, Postgres | Linked by the Cognito `sub`. |
| Presence, positions, match state | Nakama | Memory | Not saved. |
| Chat, friends, groups | Nakama | Postgres | |
| **Player changes to worlds** | **Nakama** | **Postgres (storage collection)** | One record per world and chunk. Only server code writes; players read. |

---

## 5. Key flows

### 5.1 Sign-in and the Nakama session

Nakama's `server_key` is built into game clients and isn't secret, so Nakama's own custom sign-in must not be callable directly by clients. ASP.NET acts as the trusted middleman instead.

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
    N-->>API: Nakama session token (short-lived)
    API-->>E: Nakama session token
    E->>N: Open socket (wss://ws.kingdomstack.org)
```

- A `before` hook on `AuthenticateCustom` rejects direct client calls, so the only route to a Nakama session is through ASP.NET.
- The Nakama `http_key` lives in SSM. The browser never sees it.
- Explorer asks ASP.NET for a new Nakama token before the current one expires.

### 5.2 Loading a chunk

```mermaid
sequenceDiagram
    autonumber
    participant E as Explorer / Studio
    participant CF as CloudFront
    participant S3 as S3 (chunks)
    participant API as ASP.NET (Lambda)
    participant N as Nakama

    E->>CF: GET /chunks/{worldVersionHash}/{cx}/{cy}
    alt Already generated
        CF->>S3: Read
        S3-->>CF: Chunk
    else First request
        CF->>S3: Read
        S3-->>CF: 404
        CF->>API: Failover origin: generate
        API->>API: Generate in C# (seed, rules, stamps, validation)
        API->>S3: Store chunk (immutable)
        API-->>CF: Chunk
    end
    CF-->>E: Chunk (cached permanently)
    E->>N: Read player changes for this chunk
    N-->>E: Change record (may be empty)
    E->>E: Apply changes to base chunk, build scene, render
```

- The chunk URL includes a hash of the world definition version, generator version and manifest version, so a changed world gets new URLs and never serves stale chunks.
- CloudFront origin groups can fail over from the S3 origin to the API when S3 returns 404, so generation happens on the first request only.
- Private worlds need a different URL policy, for example CloudFront signed cookies. See the open questions.

### 5.3 Moving and changing the world

```mermaid
sequenceDiagram
    autonumber
    participant E as Explorer
    participant M as Nakama match (TypeScript)
    participant CF as CloudFront (chunks)
    participant ST as Nakama storage

    loop About 10 times a second
        E->>M: Position, velocity, animation state
        M->>M: Check speed, teleport and solid tiles
        Note over M,CF: Chunk collision data is fetched and cached on first need
        M-->>E: Nearby players' state (interest-managed)
    end
    E->>M: Place sign at tile (x, y)
    M->>M: Validate (reach, permissions, rate limit)
    M->>ST: Write change to the chunk's record
    M-->>E: Broadcast change to players in range
```

---

## 6. Rendering: one scene model, two renderers

```mermaid
flowchart LR
    Chunk["Base chunk<br/>(from CloudFront)"] --> Merge
    Changes["Player changes<br/>(from Nakama)"] --> Merge
    Merge["chunk-client<br/>merge + stream"] --> Model["scene-model<br/>tiles, stacks, stamps,<br/>characters, layers (tile units)"]
    Manifest["asset-catalog<br/>2D + 3D asset per ID"] --> Model
    Model --> Phaser["renderer-phaser<br/>sprites + parallax<br/>(Studio editing)"]
    Model --> PlayCanvas["renderer-playcanvas<br/>3D blocks + GLB characters<br/>(Explorer, Studio preview)"]
```

### Coordinates
- The scene model stores everything in **tile units**: x horizontal, y vertical, layer `depth`.
- Each renderer converts to its own engine. Phaser's y-axis points down; PlayCanvas's points up.
- **Gameplay stays 2D.** Collision and movement use the tile grid of the gameplay layer only, so the 2.5D view is visual only.

### Layers, parallax and depth
Each layer has one `depth` value in tile units. Both renderers use the same camera distance `D`, set in the theme or world definition.

| Layer | `depth` | Studio (Phaser) scroll factor | Explorer (PlayCanvas) |
|---|---|---|---|
| Background | negative, e.g. -6 | `D / (D - depth)`, below 1 (scrolls slower) | z = depth (farther) |
| Main / gameplay | 0 | 1 | z = 0, the only collision layer |
| Foreground | positive, e.g. +2 | above 1 (scrolls faster) | z = depth (nearer) |

- The perspective camera is placed so the gameplay layer appears at the same scale in both views.
- Studio can turn parallax off while editing, so tiles are easier to line up.
- Existing saves get default depths, with Main at 0.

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

## 7. Asset pipeline and manifest

```mermaid
flowchart LR
    Source["Source assets<br/>(Blender files, textures)"] --> Build["ks-content-scripts<br/>build"]
    Build --> GLB["3D: GLB models,<br/>tile OBJ + face textures"]
    Build --> Sprites["2D: sprite sheets,<br/>tile images"]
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

## 8. Shared types

```mermaid
flowchart LR
    JS["JSON Schema<br/>(ks-game-server/schemas)"] --> CS["C# types<br/>ASP.NET, world libraries"]
    JS --> TSS["TypeScript types<br/>Nakama modules"]
    JS --> PKG["npm package<br/>(GitHub Packages)"]
    PKG --> Mono["ks-game-editor<br/>packages/protocol"]
    JS --> PY["Python validation<br/>ks-content-scripts"]
    OA["OpenAPI (Swashbuckle)"] --> Client["Generated TypeScript<br/>HTTP client"]
```

Covers the world definition, stamp, chunk format, asset manifest, the Nakama message protocol, and the HTTP API through OpenAPI.

---

## 9. Hosting and deployment

| Piece | Where | How it's deployed | Approx. monthly cost |
|---|---|---|---|
| Studio, Explorer | S3 + CloudFront | GitHub Actions in the monorepo, per app | Free tier |
| ASP.NET API, chunk generation | Lambda (.NET 10, ARM64) | GitHub Actions in `ks-game-server`, CDK | Free tier at current use |
| Chunks, assets, data | S3 (versioned buckets) | API and pipeline uploads | Cents |
| Nakama + Postgres | **Lightsail 2 GB instance**, Docker Compose | GitHub Actions in `ks-game-server` (pull image, restart) | About $12 |
| Backups | Lightsail snapshots (nightly) | Automatic | About $1–2 |
| TLS + WebSockets for `ws.kingdomstack.org` | Caddy (Let's Encrypt) on the Nakama instance; Cloudflare DNS only | Part of the Docker Compose stack | Free |
| **Total new fixed cost** | | | **About $15 a month** |

- **Growth path:** move Postgres to RDS (`db.t4g.micro`, about $15 more) if the database needs it, or move to a larger instance. Both stay under the $50 budget.
- **Single server:** open-source Nakama runs as one server. Running several together needs Heroic Labs' commercial edition, so measure load before planning it.
- **Prices:** these are approximate. Check current AWS pricing before committing.
- **The existing local Nakama** (`myServers\kingdom-stack`, version 3.22, modules from the old Blender add-on) is retired. The new modules start fresh on a current Nakama release.

---

## 10. Consistency and validation

- **Generation only runs in C#,** so chunk-hash tests are ordinary unit tests in `ks-game-server`. Cross-device consistency is no longer a concern.
- **Golden chunks:** a set of fixed seeds and coordinates with known hashes, checked in CI. Changing the generator means bumping its version.
- **Seams:** neighbouring chunks are generated together in tests, and their edges are compared.
- **Reachability** is guaranteed per chunk (every chunk connects to its neighbours) and around spawn points, not across the whole world.
- **Movement checks** use the same tile collision data the client uses. Thresholds are tuned against the client's movement limits.

---

## 11. Open questions

1. **World bounds:** infinite horizontally, with a fixed height? The proposed chunk size of 64 × 128 tiles assumes a fixed height.
2. **Private worlds:** chunk URLs with CloudFront signed cookies, or serve private worlds' chunks through the API?
3. **Nakama session lifetime and refresh,** and what happens to an open socket when the Cognito session expires.
4. **Chunk format:** JSON for the prototype, then a compact binary format? It needs a version field either way.
5. **Moderation** for chat and signs, and its milestone. It has to come before public worlds with chat.
6. **World version migrations:** when a published world gets a new version, what happens to existing player changes?
7. **Studio 3D preview fidelity:** full Explorer rendering, or a simplified preview?

---

## 12. First experiment (milestone 0.1 and 0.2 combined)

```mermaid
flowchart LR
    A["C# generator:<br/>one forest biome,<br/>golden chunk tests"] --> B["/chunks endpoint<br/>S3 + CloudFront cache"]
    B --> C["scene-model +<br/>renderer-playcanvas<br/>(gameplay layer only)"]
    C --> D["Explorer prototype:<br/>one character walks and jumps<br/>across generated terrain"]
    D --> E["Nakama on Lightsail:<br/>two players, desktop + phone,<br/>positions shared"]
```

**Exit criteria:**
- The same seed gives the same chunk hashes on every run.
- There are no visible seams.
- A desktop player and a phone player see each other move in the same world.
