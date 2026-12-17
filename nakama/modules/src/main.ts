// Kingdom Stack Nakama modules (architecture doc section 5.1, Experiment 2).
//
// Sign-in: clients never authenticate with Nakama directly. ASP.NET calls the server-only RPC
// `issue_session` with Nakama's runtime http_key and passes the resulting token to the browser.
// Every client authenticate call is rejected by a before-hook, so a Cognito sign-in is the only way in.
//
// Realtime: one shared authoritative match, `ks_positions`, that relays player positions and looks.
// Movement runs on the client (D5); the match only rejects impossible moves. A look is the player's
// Character Editor definition: part IDs from an approved character pack, never URLs, so a client can
// only make others show parts their own catalog already has.
//
// Nakama's JavaScript runtime finds InitModule and every registered handler by name in the script
// source, so they must all be top-level `function` declarations (no arrow functions, `let`, or
// object-literal methods).

const SESSION_SECONDS = 60 * 60;
const MATCH_MODULE = "ks_positions";
/** Label for clients that don't name a world and scene (the Experiment 2 test page). */
const DEFAULT_MATCH_LABEL = "experiment-2";
/** World and scene IDs: lowercase letters, digits and hyphens, as in world definitions. */
const ROOM_ID_PATTERN = /^[a-z0-9-]{1,64}$/;
/**
 * The stage a session was issued for ("dev" or "prod"). Stages share this Nakama server, so rooms are
 * labelled with it and a dev player and a prod player never meet, even in a world with the same ID.
 */
const STAGE_PATTERN = /^[a-z0-9-]{1,16}$/;
const TICK_RATE = 15;
const MAX_PLAYERS = 16;
const EMPTY_TICKS_BEFORE_CLOSE = TICK_RATE * 60;
// Run speed is 5 tiles/s in the client; allow headroom for jumps, falls and network bunching.
const MAX_TILES_PER_SECOND = 40;

/** Client -> server: { x, y, f, s } position, facing and animation state. */
const OP_STATE = 1;
/** Server -> clients: { players: [{ id, name, x, y, f, s }] }, where id is the player's session ID. */
const OP_SNAPSHOT = 2;
/** Client -> server: any payload, echoed back to the sender only. */
const OP_PING = 3;
/** Server -> client: the Ping payload. */
const OP_PONG = 4;
/** Client -> server: { look } the player's character, or { look: null } for the default one. */
const OP_LOOK = 5;
/**
 * Server -> clients: { looks: [{ id, look }] }, where id is the player's session ID and look is null
 * for the default character. Sent to everyone when a look changes, and to a joining player with
 * every look in the match.
 */
const OP_LOOKS = 6;

// Looks: the largest accepted message, the packs a look may use, and how often a player may change it.
const MAX_LOOK_BYTES = 4096;
const LOOK_PACK_IDS = ["meshtint-characters"];
const MIN_LOOK_INTERVAL_MS = 250;
/** Part, texture and animation IDs in a character pack. */
const LOOK_ID_PATTERN = /^[A-Za-z0-9_.-]{1,80}$/;
/** The recipe's part categories: the core parts and every attachment category. */
const LOOK_CATEGORIES = [
  "body", "hair", "face",
  "sword", "axe", "wand", "bow", "shield", "scythe", "shuriken",
  "armor", "belt", "cape", "quiver", "spellbook", "sling", "vest",
  "beard", "bracer", "shoulder", "crown", "earrings", "hat", "headdress", "helmet", "hood", "mask",
];
const LOOK_RECIPE_IDS = ["gender", "skinToneId", "textureId", "hairTextureId", "beardTextureId", "animationId"];
const MAX_LOOK_OFFSETS = 32;
const MAX_LOOK_OFFSET = 1000;

const CUSTOM_ID_PATTERN = /^[A-Za-z0-9_-]{6,128}$/;
const CHARACTER_STATES = ["idle", "walk", "run", "jump"];

type PlayerState = {
  presence: nkruntime.Presence;
  name: string;
  x: number;
  y: number;
  f: number;
  s: string;
  lastUpdateMs: number;
  hasPosition: boolean;
  /** The sanitized look, or null for the default character. */
  look: Look | null;
  lastLookMs: number;
};

type LookOffset = { x: number; y: number; z: number };
type Look = {
  selectedPackId: string;
  recipe: {
    [key: string]: unknown;
    enabledAttachmentCategories: string[];
    selectedModelIds: { [category: string]: string };
  };
  attachmentPositionOffsets: { [id: string]: LookOffset };
  attachmentRotationOffsets: { [id: string]: LookOffset };
};

type PositionsState = {
  // Keyed by session, so one account signed in on two devices shows up as two players.
  players: { [sessionId: string]: PlayerState };
  emptyTicks: number;
  dirty: boolean;
  rejectedMoves: number;
};

/** Thrown from an RPC, this becomes the matching HTTP status (403, 400, ...) instead of a 500. */
function rpcError(message: string, code: nkruntime.Codes): nkruntime.Error {
  return { message, code };
}

/**
 * Server-only: called by ASP.NET with the runtime http_key. Payload: { sub, displayName?, stage? }.
 * The stage goes into the session token as a session variable. The token is signed, so the client
 * cannot change it, and find_match reads it back from the context.
 */
function rpcIssueSession(
  ctx: nkruntime.Context,
  logger: nkruntime.Logger,
  nk: nkruntime.Nakama,
  payload: string,
): string {
  // Calls made with the http_key carry no user. A signed-in client calling this would have one.
  if (ctx.userId) {
    throw rpcError(
      "issue_session is server-to-server only",
      nkruntime.Codes.PERMISSION_DENIED,
    );
  }
  let request: { sub?: unknown; displayName?: unknown; stage?: unknown };
  try {
    request = JSON.parse(payload || "{}");
  } catch (_error) {
    throw rpcError("payload must be JSON", nkruntime.Codes.INVALID_ARGUMENT);
  }
  const sub = typeof request.sub === "string" ? request.sub : "";
  if (!CUSTOM_ID_PATTERN.test(sub)) {
    throw rpcError(
      "sub is missing or invalid",
      nkruntime.Codes.INVALID_ARGUMENT,
    );
  }
  const displayName =
    typeof request.displayName === "string"
      ? request.displayName.slice(0, 64)
      : "";

  // No stage (null or left out) keeps the old behaviour: rooms without a stage prefix.
  const stage = typeof request.stage === "string" ? request.stage : "";
  if (stage && !STAGE_PATTERN.test(stage)) {
    throw rpcError("stage is invalid", nkruntime.Codes.INVALID_ARGUMENT);
  }
  const account = nk.authenticateCustom(sub, undefined, true);
  if (displayName) {
    nk.accountUpdateId(account.userId, null, displayName);
  }
  const exp = Math.floor(Date.now() / 1000) + SESSION_SECONDS;
  const generated = nk.authenticateTokenGenerate(
    account.userId,
    account.username,
    exp,
    stage ? { stage } : undefined,
  );
  if (account.created) {
    logger.info(
      "Created Nakama account %s for a new Cognito user",
      account.userId,
    );
  }
  return JSON.stringify({
    token: generated.token,
    exp: generated.exp,
    userId: account.userId,
  });
}

/**
 * Client RPC: returns the match for a world and scene (architecture D6: one match per active scene),
 * creating it if none is running. Payload: { world, scene }.
 */
function rpcFindMatch(
  ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  nk: nkruntime.Nakama,
  payload: string,
): string {
  if (!ctx.userId) {
    throw rpcError(
      "find_match needs a signed-in session",
      nkruntime.Codes.PERMISSION_DENIED,
    );
  }
  let request: { world?: unknown; scene?: unknown } = {};
  try {
    request = JSON.parse(payload || "{}");
  } catch (_error) {
    throw rpcError("payload must be JSON", nkruntime.Codes.INVALID_ARGUMENT);
  }
  let label = DEFAULT_MATCH_LABEL;
  if (request.world !== undefined || request.scene !== undefined) {
    const world = typeof request.world === "string" ? request.world : "";
    const scene = typeof request.scene === "string" ? request.scene : "";
    if (!ROOM_ID_PATTERN.test(world) || !ROOM_ID_PATTERN.test(scene)) {
      throw rpcError("world and scene must be IDs", nkruntime.Codes.INVALID_ARGUMENT);
    }
    label = world + "/" + scene;
  }
  // Rooms belong to the stage the session was issued for ("prod/world/scene").
  const stage = ctx.vars && typeof ctx.vars.stage === "string" ? ctx.vars.stage : "";
  if (stage && STAGE_PATTERN.test(stage)) {
    label = stage + "/" + label;
  }
  return JSON.stringify({ matchId: roomMatch(nk, label) });
}

/** Storage collection mapping a room label ("stage/world/scene") to its running match. Server-only. */
const ROOMS_COLLECTION = "rooms";
/** Storage records owned by the server use the system user. */
const SYSTEM_USER_ID = "00000000-0000-0000-0000-000000000000";

/**
 * The running match for a room, creating one if needed. Nakama lists a new match only after a short
 * delay, so two players entering an empty scene at the same moment could each create one. The room's
 * match ID is therefore also stored, with a conditional write: only the first creator's write
 * succeeds, and everyone else joins that match. A spare match closes itself once it's been empty for
 * a minute (EMPTY_TICKS_BEFORE_CLOSE).
 */
function roomMatch(nk: nkruntime.Nakama, label: string): string {
  const listed = nk.matchList(1, true, label, 0, MAX_PLAYERS - 1);
  if (listed.length > 0) {
    return listed[0].matchId;
  }
  const readRoom = () => {
    const records = nk.storageRead([{ collection: ROOMS_COLLECTION, key: label, userId: SYSTEM_USER_ID }]);
    const record = records.length > 0 ? records[0] : undefined;
    const matchId = record && record.value && typeof record.value.matchId === "string" ? (record.value.matchId as string) : "";
    return { record, matchId: matchId && nk.matchGet(matchId) ? matchId : "" };
  };
  const existing = readRoom();
  if (existing.matchId) {
    return existing.matchId;
  }
  const created = nk.matchCreate(MATCH_MODULE, { label: label });
  try {
    nk.storageWrite([
      {
        collection: ROOMS_COLLECTION,
        key: label,
        userId: SYSTEM_USER_ID,
        value: { matchId: created },
        // "*" writes only if no record exists; otherwise only if nobody changed it since we read it.
        version: existing.record ? existing.record.version : "*",
        permissionRead: 0,
        permissionWrite: 0,
      },
    ]);
    return created;
  } catch (_error) {
    // Someone else registered a match for this room first: use theirs.
    const winner = readRoom();
    return winner.matchId || created;
  }
}
function rejectClientAuthentication(
  ctx: nkruntime.Context,
  logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  _data: unknown,
): any {
  logger.warn(
    "Rejected a direct client sign-in attempt from %s",
    ctx.clientIp || "unknown",
  );
  return null;
}

function isRecord(value: unknown): value is { [key: string]: unknown } {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function sanitizeOffsets(value: unknown): { [id: string]: LookOffset } | undefined {
  const offsets: { [id: string]: LookOffset } = {};
  if (value === undefined || value === null) {
    return offsets;
  }
  if (!isRecord(value)) {
    return undefined;
  }
  const ids = Object.keys(value);
  if (ids.length > MAX_LOOK_OFFSETS) {
    return undefined;
  }
  for (const id of ids) {
    const offset = value[id];
    if (!LOOK_ID_PATTERN.test(id) || !isRecord(offset)) {
      return undefined;
    }
    const x = Number(offset.x);
    const y = Number(offset.y);
    const z = Number(offset.z);
    if (!isFinite(x) || !isFinite(y) || !isFinite(z)) {
      return undefined;
    }
    const clamp = (axis: number) => Math.max(-MAX_LOOK_OFFSET, Math.min(MAX_LOOK_OFFSET, axis));
    offsets[id] = { x: clamp(x), y: clamp(y), z: clamp(z) };
  }
  return offsets;
}

/**
 * A look built only from known fields: an approved pack, known categories, and IDs that look like
 * pack IDs. Anything else makes the whole look invalid (undefined). null stays null (the default).
 */
function sanitizeLook(value: unknown): Look | null | undefined {
  if (value === null) {
    return null;
  }
  if (!isRecord(value) || !isRecord(value.recipe)) {
    return undefined;
  }
  const packId = value.selectedPackId === undefined ? LOOK_PACK_IDS[0] : value.selectedPackId;
  if (typeof packId !== "string" || LOOK_PACK_IDS.indexOf(packId) < 0) {
    return undefined;
  }
  const recipe = value.recipe;
  const look: Look = {
    selectedPackId: packId,
    recipe: { enabledAttachmentCategories: [], selectedModelIds: {} },
    attachmentPositionOffsets: {},
    attachmentRotationOffsets: {},
  };
  for (const field of LOOK_RECIPE_IDS) {
    const id = recipe[field];
    if (id === undefined || id === null) {
      continue;
    }
    if (typeof id !== "string" || !LOOK_ID_PATTERN.test(id)) {
      return undefined;
    }
    look.recipe[field] = id;
  }
  const enabled = recipe.enabledAttachmentCategories;
  if (enabled !== undefined) {
    if (!Array.isArray(enabled) || enabled.length > LOOK_CATEGORIES.length) {
      return undefined;
    }
    for (const category of enabled) {
      if (typeof category !== "string" || LOOK_CATEGORIES.indexOf(category) < 0) {
        return undefined;
      }
      if (look.recipe.enabledAttachmentCategories.indexOf(category) < 0) {
        look.recipe.enabledAttachmentCategories.push(category);
      }
    }
  }
  const selected = recipe.selectedModelIds;
  if (selected !== undefined) {
    if (!isRecord(selected)) {
      return undefined;
    }
    for (const category of Object.keys(selected)) {
      const id = selected[category];
      if (id === undefined || id === null) {
        continue;
      }
      if (LOOK_CATEGORIES.indexOf(category) < 0 || typeof id !== "string" || !LOOK_ID_PATTERN.test(id)) {
        return undefined;
      }
      look.recipe.selectedModelIds[category] = id;
    }
  }
  const positions = sanitizeOffsets(value.attachmentPositionOffsets);
  const rotations = sanitizeOffsets(value.attachmentRotationOffsets);
  if (!positions || !rotations) {
    return undefined;
  }
  look.attachmentPositionOffsets = positions;
  look.attachmentRotationOffsets = rotations;
  return look;
}

/** Sends looks to some players (null: everyone in the match). */
function sendLooks(
  dispatcher: nkruntime.MatchDispatcher,
  players: PlayerState[],
  to: nkruntime.Presence[] | null,
) {
  if (players.length === 0) {
    return;
  }
  const looks = players.map((player) => ({ id: player.presence.sessionId, look: player.look }));
  dispatcher.broadcastMessage(OP_LOOKS, JSON.stringify({ looks }), to, null, true);
}

function matchInit(
  _ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  params: { [key: string]: string },
): { state: PositionsState; tickRate: number; label: string } {
  return {
    state: { players: {}, emptyTicks: 0, dirty: false, rejectedMoves: 0 },
    tickRate: TICK_RATE,
    label: typeof params.label === "string" ? params.label : DEFAULT_MATCH_LABEL,
  };
}

function matchJoinAttempt(
  _ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  _dispatcher: nkruntime.MatchDispatcher,
  _tick: number,
  state: PositionsState,
  _presence: nkruntime.Presence,
  _metadata: { [key: string]: any },
): { state: PositionsState; accept: boolean; rejectMessage?: string } {
  const full = Object.keys(state.players).length >= MAX_PLAYERS;
  return {
    state,
    accept: !full,
    rejectMessage: full ? "match is full" : undefined,
  };
}

function matchJoin(
  _ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  nk: nkruntime.Nakama,
  dispatcher: nkruntime.MatchDispatcher,
  _tick: number,
  state: PositionsState,
  presences: nkruntime.Presence[],
): { state: PositionsState } {
  // The players already here, so the new ones can be told their looks.
  const present = Object.keys(state.players)
    .map((id) => state.players[id])
    .filter((player) => player.look !== null);
  const users = nk.usersGetId(presences.map((presence) => presence.userId));
  for (const presence of presences) {
    const user = users.find(
      (candidate) => candidate.userId === presence.userId,
    );
    state.players[presence.sessionId] = {
      presence,
      name: (user && user.displayName) || presence.username,
      x: 0,
      y: 0,
      f: 1,
      s: "idle",
      lastUpdateMs: 0,
      hasPosition: false,
      look: null,
      lastLookMs: 0,
    };
  }
  sendLooks(dispatcher, present, presences);
  state.dirty = true;
  return { state };
}

function matchLeave(
  _ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  _dispatcher: nkruntime.MatchDispatcher,
  _tick: number,
  state: PositionsState,
  presences: nkruntime.Presence[],
): { state: PositionsState } {
  for (const presence of presences) {
    delete state.players[presence.sessionId];
  }
  state.dirty = true;
  return { state };
}

function matchLoop(
  _ctx: nkruntime.Context,
  logger: nkruntime.Logger,
  nk: nkruntime.Nakama,
  dispatcher: nkruntime.MatchDispatcher,
  _tick: number,
  state: PositionsState,
  messages: nkruntime.MatchMessage[],
): { state: PositionsState } | null {
  const now = Date.now();
  for (const message of messages) {
    const player = state.players[message.sender.sessionId];
    if (!player) {
      continue;
    }
    if (message.opCode === OP_PING) {
      dispatcher.broadcastMessage(OP_PONG, message.data, [message.sender]);
      continue;
    }
    if (message.opCode === OP_LOOK) {
      if (message.data.byteLength > MAX_LOOK_BYTES || now - player.lastLookMs < MIN_LOOK_INTERVAL_MS) {
        continue;
      }
      let request: unknown;
      try {
        request = JSON.parse(nk.binaryToString(message.data));
      } catch (_error) {
        continue;
      }
      const raw = isRecord(request) ? request.look : undefined;
      const look = sanitizeLook(raw === undefined ? null : raw);
      if (look === undefined) {
        logger.warn("Rejected an invalid look from %s", player.presence.userId);
        continue;
      }
      player.look = look;
      player.lastLookMs = now;
      sendLooks(dispatcher, [player], null);
      continue;
    }
    if (message.opCode !== OP_STATE) {
      continue;
    }
    let update: { x?: unknown; y?: unknown; f?: unknown; s?: unknown };
    try {
      update = JSON.parse(nk.binaryToString(message.data));
    } catch (_error) {
      continue;
    }
    const x = Number(update.x);
    const y = Number(update.y);
    if (!isFinite(x) || !isFinite(y)) {
      continue;
    }
    // Sanity check (D5): reject teleports. The first position after joining is accepted as-is.
    if (player.hasPosition) {
      const seconds = Math.max(
        (now - player.lastUpdateMs) / 1000,
        1 / TICK_RATE,
      );
      const dx = x - player.x;
      const dy = y - player.y;
      if (Math.sqrt(dx * dx + dy * dy) > MAX_TILES_PER_SECOND * seconds + 1) {
        state.rejectedMoves += 1;
        if (state.rejectedMoves % 20 === 1) {
          logger.warn(
            "Rejected an impossible move by %s (%d so far)",
            player.presence.userId,
            state.rejectedMoves,
          );
        }
        continue;
      }
    }
    player.x = x;
    player.y = y;
    player.f = update.f === -1 ? -1 : 1;
    player.s =
      CHARACTER_STATES.indexOf(String(update.s)) >= 0
        ? String(update.s)
        : "idle";
    player.lastUpdateMs = now;
    player.hasPosition = true;
    state.dirty = true;
  }

  const ids = Object.keys(state.players);
  if (ids.length === 0) {
    state.emptyTicks += 1;
    return state.emptyTicks > EMPTY_TICKS_BEFORE_CLOSE ? null : { state };
  }
  state.emptyTicks = 0;

  if (state.dirty) {
    const players = ids
      .map((id) => state.players[id])
      .filter((player) => player.hasPosition)
      .map((player) => ({
        id: player.presence.sessionId,
        name: player.name,
        x: player.x,
        y: player.y,
        f: player.f,
        s: player.s,
      }));
    dispatcher.broadcastMessage(
      OP_SNAPSHOT,
      JSON.stringify({ players }),
      null,
      null,
      false,
    );
    state.dirty = false;
  }
  return { state };
}

function matchTerminate(
  _ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  _dispatcher: nkruntime.MatchDispatcher,
  _tick: number,
  state: PositionsState,
  _graceSeconds: number,
): { state: PositionsState } {
  return { state };
}

function matchSignal(
  _ctx: nkruntime.Context,
  _logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  _dispatcher: nkruntime.MatchDispatcher,
  _tick: number,
  state: PositionsState,
  data: string,
): { state: PositionsState; data?: string } {
  return { state, data };
}

function InitModule(
  _ctx: nkruntime.Context,
  logger: nkruntime.Logger,
  _nk: nkruntime.Nakama,
  initializer: nkruntime.Initializer,
): void {
  initializer.registerRpc("issue_session", rpcIssueSession);
  initializer.registerRpc("find_match", rpcFindMatch);
  initializer.registerMatch<PositionsState>(MATCH_MODULE, {
    matchInit: matchInit,
    matchJoinAttempt: matchJoinAttempt,
    matchJoin: matchJoin,
    matchLeave: matchLeave,
    matchLoop: matchLoop,
    matchTerminate: matchTerminate,
    matchSignal: matchSignal,
  });

  // Block every client sign-in route; sessions only come from issue_session.
  initializer.registerBeforeAuthenticateCustom(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateDevice(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateEmail(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateApple(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateFacebook(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateFacebookInstantGame(
    rejectClientAuthentication,
  );
  initializer.registerBeforeAuthenticateGameCenter(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateGoogle(rejectClientAuthentication);
  initializer.registerBeforeAuthenticateSteam(rejectClientAuthentication);
  // nakama-common also declares registerBeforeAuthenticateProvider, but Nakama 3.42 doesn't have it yet.

  logger.info("Kingdom Stack modules loaded");
}
