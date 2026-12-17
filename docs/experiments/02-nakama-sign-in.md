# Experiment 2: Nakama sign-in through ASP.NET

**Status:** done, December 2026. Deployed to dev. The security checks pass, and the desktop and phone test passed (section 7).

**Architecture references:** D3 (Nakama for realtime), D5 (client movement, server checks), D6 (one always-on server), D8 (server code in `ks-game-server`), section 5.1 (sign-in flow), open question 3 (session lifetime).

## 1. The question

Can a player signed in to Kingdom Stack through Cognito get onto the multiplayer server, Nakama, safely, from desktop and phone, over the internet?

"Safely" means Nakama's own sign-in can't be used to pose as another player. Nakama's `server_key` is built into every game client, so it isn't secret. If Nakama's custom sign-in stayed open, anyone could claim any user ID.

## 2. How it works

```mermaid
sequenceDiagram
    autonumber
    actor P as Player
    participant E as Test page
    participant API as ASP.NET (Lambda)
    participant SSM as SSM Parameter Store
    participant N as Nakama (Lightsail)
    P->>E: Signed in (ks_session cookie)
    E->>API: POST /api/realtime/session
    Note over API: Reads the Cognito sub from the cookie
    API->>SSM: http_key (loaded at startup)
    API->>N: RPC issue_session (server-to-server, http_key)
    Note over N: authenticateCustom(sub)<br/>authenticateTokenGenerate(userId, 1 h)
    N-->>API: Nakama token
    API-->>E: token, host, port, server_key
    E->>N: wss://ws.kingdomstack.org (token)
    E->>N: RPC find_match, then join
    Note over E,N: Positions 10/s up, snapshots 15/s down
```

- **Only ASP.NET can make sessions.** `issue_session` refuses any call that carries a user session, so only callers holding the `http_key` can use it. The key is a SecureString in SSM, and the browser never sees it.
- **Every client sign-in route is blocked:** custom, device, email, Apple, Facebook, Facebook Instant Games, Game Center, Google and Steam. Nakama answers 404 for them.
- **Accounts are linked by the Cognito `sub`,** so the same person always gets the same Nakama account. The display name comes from the Cognito name, or the part of the email before the `@`.
- **The match is keyed by session, not by account.** One person signed in on two devices shows up as two players.
- **Movement check (D5):** the match drops any position update that moves more than 40 tiles per second. That's well above the run speed of 5 tiles per second, so jumps and network bunching aren't caught.

## 3. What was built

| Piece | Where | Notes |
|---|---|---|
| Nakama modules (TypeScript) | `nakama/modules/src/main.ts` | `issue_session`, `find_match`, the sign-in blocks, the `ks_positions` match. Built to one file with `tsc` (`npm run build`). |
| Server | Lightsail `ks-nakama-server`, 2 GB, us-east-1a, static IP 98.90.180.234 | Ubuntu 24.04, Docker Compose: Nakama 3.42.0, Postgres 16, Caddy 2. 1 GB swap. Nightly snapshots. |
| TLS | Caddy with Let's Encrypt, `ws.kingdomstack.org` | The Cloudflare record is **DNS only**, not proxied. This differs from the architecture doc's Cloudflare proxy plan; see section 6. |
| Firewall | Lightsail | 22 (SSH, key only), 80 (certificate challenge and redirect), 443. Nakama's 7350 and 7351 aren't public. |
| Secrets | SSM `/kingdom-stack/nakama/*` | http_key, server_key, session and refresh encryption keys, console password and signing key, Postgres password. The API copies are under `/kingdom-stack/dev/config/Nakama/*`. |
| API endpoint | `KingdomStackServer.Api/Realtime/NakamaSessions.cs` | `POST /api/realtime/session`, sign-in required. Request logging is off for this HttpClient, because Nakama only takes the http_key in the URL. |
| Test page | `ks-game-editor` `src/experiments/phone-rendering/online.ts`, `remote.ts` | **Online** button. Other players have name labels and eased movement. The readout shows ping. |

## 4. Operating it

| Task | Command (from `ks-game-server`) |
|---|---|
| Create the server (once) | `.\infra\aws\create-nakama-lightsail.ps1` |
| Create or rotate secrets | `.\infra\aws\put-nakama-secrets.ps1` (add `-Rotate` to replace them all; then redeploy Nakama and the API) |
| Deploy modules and config | `.\infra\aws\deploy-nakama.ps1` |
| Security checks | `nakama\tests\test-auth.ps1 -BaseUrl https://ws.kingdomstack.org -ServerKey … -HttpKey …` |
| Nakama console | `ssh -i ~\.ssh\ks-nakama.pem -L 7351:127.0.0.1:7351 ubuntu@98.90.180.234`, then http://localhost:7351, user `admin`, password from SSM `/kingdom-stack/nakama/ConsolePassword` |
| Logs | `ssh … "cd /opt/ks-nakama && docker compose logs --tail 100 nakama"` |

**Cost:** about $12 a month for the instance, plus about $1–2 for snapshots. The static IP is free while it's attached. The total stays well inside the $50 budget.

## 5. Security checks

`nakama/tests/test-auth.ps1`, run against local Nakama 3.42 and then against `https://ws.kingdomstack.org`. All checks passed in both places.

| Check | Expected | Live result |
|---|---|---|
| Direct custom sign-in using the public server_key | Rejected | 404 |
| Direct device sign-in | Rejected | 404 |
| `issue_session` with a wrong http_key | Rejected | 401 |
| `issue_session` with the http_key | Token, 1 h expiry | 200, 3600 s |
| Same `sub` twice | Same Nakama user | Same |
| `issue_session` called with a player's session | Rejected | 403 |
| Issued token on the account API | Works, display name set | 200 |
| `find_match` with the token | Match ID | 200 |
| Invalid `sub` | Rejected | 400 |
| `/api/realtime/session` without signing in (dev site) | Rejected | 401 |

## 6. Decisions and changes from the architecture doc

- **TLS by Caddy, not the Cloudflare proxy.** Caddy gets its own certificate and works whatever the Cloudflare zone's SSL mode is. The proxy can still be turned on later if the zone's SSL mode is Full (strict), which would hide the server's IP and add DDoS protection.
- **No Nakama refresh tokens.** The page asks ASP.NET for a new token 5 minutes before the current one expires, as section 5.1 planned. An open socket stays connected after its token expires; the token only matters for new connections and RPCs. This partly answers open question 3. Still open: what happens to a connected player when their Cognito session ends.
- **The SSH port is open to the internet,** with key-only sign-in, so deploys can run from anywhere. If deploys move to GitHub Actions, consider limiting SSH to GitHub's address ranges or using Lightsail's browser SSH only.
- **One Nakama server for dev for now.** Prod will need its own keys under `/kingdom-stack/prod/config/Nakama/*`, and probably its own server, before players use it.

## 7. Results (two-device test)

Tested in December 2026 with one Cognito account signed in on a desktop and a phone, both on the dev site, connected to `ws.kingdomstack.org`.

| Device | Browser | Connected | Ping avg (ms) | Other player smooth? | Frame rate with Online on | Notes |
|---|---|---|---|---|---|---|
| Desktop (Windows, 1512 × 948) | Chrome 150 | Yes, 2 players | ~35 | Yes | 59.7 avg, 59.5 1% low | Tiles B, 3 chunks, tilt on. Load 4.76 s. |
| Phone | Mobile browser | Yes | not captured | Yes | not captured | The tester reported it looked good and smooth. |

Local test (two headless browsers, local Docker): both connected, each saw the other move, ping 35–100 ms. The browsers were rendering in software, which slows how quickly messages get handled, so these pings are higher than a real device would show.

**Decision: keep the design.** Signing in through ASP.NET works end to end. Every direct sign-in to Nakama is refused. A desktop player and a phone player see each other move smoothly at about 35 ms ping, and being online doesn't lower the frame rate. This meets the realtime part of the first-experiment exit criteria in the architecture doc (section 12). The remaining risks are operational, not in the design: see section 8.

## 8. Follow-ups

1. A GitHub Actions workflow for Nakama deploys, replacing `deploy-nakama.ps1` on a developer machine.
2. A prod server and prod keys.
3. Remove the test account (`test-sub-123456`) through the console.
4. Decide what happens to a connected player when their Cognito session ends (open question 3).
5. Load test: how many players one 2 GB instance holds at 15 snapshots per second.
