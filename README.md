[![Overview](https://img.shields.io/badge/overview-GitHub%20Pages-1f6feb)](https://curitor.github.io/curitor-multiplayer-server/) [![Installation](https://img.shields.io/badge/install-3%20steps-1a7f45)](https://curitor.github.io/curitor-multiplayer-server/#install) [![Version](https://img.shields.io/badge/version-0.3.1-555555)](https://github.com/Curitor/curitor-multiplayer-server/tags) [![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

> **This is a skeleton, not a server you can deploy as it is.** It is a template that shows the multiplayer scenarios of your Curitor product (lobbies and join codes, relay, a dedicated game server, saves, chat) and lets you do all the preparation and configuration, so that you can later host it on a real server of your own. Deploying it somewhere does not make your game available to players on Steam or anywhere else: for that you still need your game's server build, hosting and operations, your own sign-in and the setup of your platform.
>
> **Multiplayer server for the Curitor multiplayer module** (version 0.3.1). Delivered as a Git repository next to the Unity package: update it with `git pull`, extend it like any .NET project (for example with your own services), run it yourself.
> The `Protocol/` folder holds the engine-free protocol sources of the module and the rules of the chat module (`Protocol/Chat`); use the server version that matches your game version (tags carry the package version).
> **Chat is included but off by default**: it only runs with `"chat": { "enabled": true }` in `server-config.json` (see section 3a below) and needs this server.
> **Online saves are included but off by default** (`"saves": { "enabled": false }`): identity (`Protocol/Identity`, your own auth system plugs in there) and save slots are described in section 3b. They keep data in the `data` folder (a Docker volume in the compose file).
> Licensed under the MIT License (see `LICENSE`).
# Multiplayer Server Skeleton

A small, game-neutral server stack that you run yourself. It needs no account and no cloud service.

| Part | What it does |
| --- | --- |
| **Session service** (`SessionService/`, .NET 8) | Lobbies, join codes, version and catalog handshake, allocation of a dedicated game server, health and metrics |
| **Relay** (inside the session service, UDP) | Forwards datagrams between the host of a lobby and its clients when a direct connection fails behind NAT |
| **Game server** (`Dockerfile`) | Your Unity Linux Dedicated Server build in a container. The server is the authority; only a dedicated server writes rankings and online currency |

## What this is, and what it is not

**This is a skeleton, not a server you can deploy as it is.** It is a template that shows the multiplayer scenarios of your Curitor product (lobbies and join codes, relay, a dedicated game server, saves, chat) and lets you do all the preparation and configuration, so that you can later host it on a real server of your own. Deploying it somewhere does not make your game available to players on Steam or anywhere else: for that you still need your game's server build, hosting and operations, your own sign-in and the setup of your platform.

The skeleton contains no game code. Your product customises it only through data: `server-config.json`.

## Contents

| File | Purpose |
| --- | --- |
| `SessionService/` | Session service and relay. Uses only the .NET SDK, no NuGet packages. Compiles the module's own protocol sources, so client and server share one protocol |
| `docker-compose.yml` | Session service, relay and one game server |
| `Dockerfile` | Game server image (Unity Linux server build) |
| `smoke/smoke.ps1` | End-to-end check of the running stack |
| `smoke/e2e.ps1` | Starts the stack in diagnostics mode and runs the Unity client against it (section 9) |
| `ai/`, `.claude/skills/` | Facts file and check tool for the AI helper skill that guides your coding agent through starting the server (section 10) |
| `docs/index.html` | One-page overview for GitHub Pages (installation, core elements, what you run yourself); self-contained, no scripts |
| `SessionService/Dockerfile` | Session service image |
| `server-config.example.json` | All settings as data. **Copy it to `server-config.json` first**: the `Dockerfile` copies `server-config.json` into the image and the build fails without it |

## 1 Start locally in a few minutes

Without Docker (needs the .NET 8 SDK):

```
copy server-config.example.json server-config.json
dotnet run --project SessionService -- server-config.json
```

Then open `http://localhost:8080/health`. Create a lobby from the game or with any HTTP client:

```
curl -X POST http://localhost:8080/lobbies -H "content-type: application/json" ^
  -d "{\"name\":\"Test\",\"maxPlayers\":2,\"handshake\":{\"productId\":<hash>,\"protocolVersion\":1,\"catalogHash\":\"0\"}}"
```

`productId` is the 32-bit hash of your product id (`ProductIds.Hash`); the game computes it for you.

With Docker (session service, relay and one game server). Verified on Windows with Docker Desktop (Linux engine) and Unity 6000.3.9f1 with the module "Linux Dedicated Server Build Support":

1. Build the game server in batch mode (about 75 seconds once the project is imported; the menu **Curitor > Multiplayer > Build Dedicated Server (Linux)** does the same). The output folder must be `Server~/build`; the executable is `Server.x86_64`. Without `-curitorScene` the empty server scene of the package is used, because `DedicatedServerEntry` starts the server on its own:

   ```
   Unity.exe -batchmode -nographics -quit -projectPath <your project> ^
     -executeMethod Curitor.Multiplayer.Editor.DedicatedServerMenu.BuildFromCommandLine ^
     -curitorOut <package>/Server~/build -logFile build.log
   ```

   If the Dedicated Server module is not installed, the build falls back to a normal Linux64 player and logs a warning; the image starts it headless and works the same, but is larger. Install the module in Unity Hub for the smaller build.
2. `copy server-config.example.json server-config.json` and edit it (product id and catalog hash must match the game).
3. `docker compose up -d --build` (about 15 seconds; both containers report healthy after about 20 more seconds).
4. `powershell -File smoke/smoke.ps1` checks the whole stack: container health, `/health`, lobby and join code, accepted and rejected handshakes, allocation, and the relay forwarding a UDP packet in both directions. It prints PASS or FAIL per step and exits with a non-zero code on failure. Pass `-ProductId` and `-CatalogHash` if you changed them in the config.
5. `docker compose down` stops everything.

Measured end to end: from a project that is already imported, about 2 minutes to a running, verified stack. The first Unity import of a project takes longer.

Without a Unity server build you can still run just the session service: `docker compose up --build session-service`.

**Parallel stacks.** Several stacks can run side by side (for example one per worktree). Defaults keep the behaviour above exactly; set variables (shell or `.env`) to separate them:

| Variable | Default | Effect |
| --- | --- | --- |
| `CURITOR_IMAGE_PREFIX` | `curitor` | Image names `<prefix>-session-service` and `<prefix>-game-server` (`:latest` is no longer shared) |
| `CURITOR_HTTP_PORT` | `8080` | Host port of the HTTP API (container port stays 8080) |
| `CURITOR_RELAY_PORT` | `7778` | UDP port of the relay, host and container (the service advertises it to clients) |
| `CURITOR_GAME_PORT` | `7777` | UDP port of the game server, host and container (`GAME_PORT`) |

Use `docker compose -p <project>` (own containers and network) and keep personal changes in `docker-compose.override.yml` (ignored by git). `smoke/smoke.ps1` and `smoke/e2e.ps1` take `-ComposeProject <name>` and `-ComposeFile <path>` and pass them to every `docker compose` call; `-Containers a,b` (array or one comma-separated string) selects the services to wait for, `-HealthTimeoutSeconds` (smoke, default 120) bounds the wait and a failing `docker compose ps` is reported as FAIL. Point `-BaseUrl` at the HTTP port you chose; the smoke test sends its relay packets to the relay the lobby answer announces, so a stack on other ports needs no relay argument (`-RelayHost` and `-RelayPort` override it).

## 2 From product metadata to `server-config.json`

You do not write the config by hand. The product owns a **MultiplayerProfileAsset** (create it from the Curitor menu; the mask validates it). The build menu exports it as `server-config.json`:

| Profile asset field | Key in `server-config.json` |
| --- | --- |
| Product id | `productId` |
| Catalog hash (from the definitions, typed in, or from the game factory via `FromFactory`) | `catalogHash` (hexadecimal) |
| Tick rate | `tickRate` |
| Players per match | `maxPlayers` |
| Region label | `regionLabel` |
| Join code policy | `joinCodePolicy` (`required` or `open`) |
| Auth mode | `authMode` (`off`; other values need an add-on you provide) |
| Snapshot interval | `server.snapshotEveryTicks` (1 = every tick) |
| Idle timeout (seconds) | `server.idleTimeoutSeconds` (0 = never; a client silent that long is dropped) |
| Reconnect window (seconds) | `server.reconnectWindowSeconds` (0 = a dropped player loses the slot at once; otherwise the player can return with the ticket received at the join) |
| Violation limit | `server.maxViolations` (rate-limit violations before a kick, 0 = never) |
| Session id | `server.sessionId` (0 = random at every server start) |
| Protocol range | `service.protocolVersion`, `service.minProtocolVersion` |
| Network budget | `service.relayMaxPacketBytes`, `service.relayPacketsPerSecond`, `service.relayBurstPackets` |

Hosting settings (ports, relay address, join code length, lobby lifetime, game server pool) live in the `service` section. Every key can also be set by an environment variable with the prefix `CURITOR_`; nested keys use a double underscore, for example `CURITOR_service__relayPublicHost`. Keep secrets out of the image and out of the file; pass them as environment variables.

## 3 The HTTP API

| Call | Purpose |
| --- | --- |
| `GET /health` | Liveness, for health checks and load balancers |
| `POST /lobbies` | Create a lobby. Body: `name`, `maxPlayers`, `isPrivate`, `handshake`. Returns `sessionId`, `joinCode`, `slot`, `relayToken`, `relay` (host and port) |
| `POST /lobbies/join` | Join by `joinCode` with a `handshake`. Refused with the reason when product, protocol range or catalog differ, or the lobby is full |
| `POST /lobbies/{sessionId}/leave` | Leave with the `relayToken`. When the host leaves, the lobby closes |
| `GET /lobbies` | Public lobbies of this product |
| `POST /allocations` | The host asks for a dedicated game server from the pool. Body: `sessionId`, `relayToken` |
| `GET /metrics` | Players, lobbies, relay bytes, dropped packets by reason |

Errors have the shape `{ "error": { "code": "...", "message": "..." } }`; the message names the fix.

## 3a Chat (optional, off by default)

The session service contains a small lobby chat for the Curitor chat module. It is **off by default**: while `chat.enabled` is `false` the chat routes answer `404` with `chat.disabled` and a hint, and the service keeps no chat state at all. Switch it on in `server-config.json`:

```
"chat": { "enabled": true, "maxLength": 200, "messagesPerSecond": 1.0, "burst": 5, "bufferSize": 200, "maxWaitSeconds": 25, "blockedWords": [] }
```

| Key | Default | Meaning |
| --- | --- | --- |
| `chat.enabled` | `false` | Master switch (also `CURITOR_chat__enabled=true`) |
| `chat.maxLength` | `200` | Longest message in characters (1 to 2000) |
| `chat.messagesPerSecond`, `chat.burst` | `1.0`, `5` | Token bucket per member: refill rate and burst |
| `chat.bufferSize` | `200` | Messages kept per room (ring buffer); older ones are gone |
| `chat.maxWaitSeconds` | `25` | Upper limit for the `waitSeconds` of a long poll (0 to 120) |
| `chat.blockedWords` | empty | Words the reference filter rejects (whole words, case-insensitive) |
| `chat.quickMessages` | built-in set | Quick messages by id (`"chat.quick.gg": "Good game"`); replaces the built-in set when given |

| Call | Purpose |
| --- | --- |
| `POST /chat/{sessionId}/messages` | Post `text` or a `quickId` (not both); optional `clientMessageId` (a retry with the same id is posted once) and `displayName`. Body field `relayToken` or header `X-Relay-Token` |
| `GET /chat/{sessionId}/messages?after=<id>&limit=<n>&waitSeconds=<n>` | Messages with an id above `after`, oldest first. With `waitSeconds` above 0 the call waits (long poll) until a message arrives, the time is up (capped by `chat.maxWaitSeconds`), the room ends or the client disconnects. Token in header `X-Relay-Token` |
| `POST /chat/{sessionId}/reports` | Report a message still in the buffer (`messageId`, `reason`) |

The identity is the lobby ticket (`sessionId` and `relayToken`); no account is needed. Only members of the lobby can read and write, the sender id (`slot-<n>`) comes from the seat and never from the body, and the room ends when the lobby closes. Errors use the usual shape with codes `chat.disabled`, `chat.not_member` (403), `chat.rate` (429), `chat.too_long`, `chat.filtered`, `chat.empty`, `chat.quick.unknown` (400), `chat.duplicate` (409) and `chat.message.unknown` (404). `/metrics` adds `chatSent`, `chatRejected` and `chatReports`.

**Privacy.** Messages live only in the memory of the service (ring buffer per room) and disappear when the lobby closes or the service stops; nothing is written to disk. A report writes the reported message, the reporter's seat and the reason to the server log; you decide how long logs are kept and whether to act on them. Tell your players what you log.

The rules (length, rate limit, filter, duplicates, buffer) are the chat module's own `LocalChat`, compiled into the service from `Protocol/Chat`, so the offline adapter and the server follow the same rules.

## 3b Identity and online saves (optional, off by default)

Two optional features share the same process and HTTP port: **identity** (who is calling?) and **save slots** (opaque, versioned documents per player, for the save store of your game). Both are off until you switch them on; while off, the routes answer `404` with a hint, no state is kept and **no file is created**.

```
"auth":  { "authenticator": "device-token", "tokenLifetimeSeconds": 0, "issuePerMinute": 10 },
"saves": { "enabled": true, "maxSlotBytes": 262144, "maxSlotsPerPlayer": 16, "writesPerMinute": 60 },
"service": { "dataFolder": "data" }
```

| Key | Default | Meaning |
| --- | --- | --- |
| `auth.authenticator` | `off` | `off`, `device-token` (reference, below) or the StableId of your own authenticator (see "Connect your own auth system") |
| `auth.tokenLifetimeSeconds` | `0` | Lifetime of a device token; `0` = never expires. An expired token answers `auth.expired` |
| `auth.issuePerMinute` | `10` | Upper limit for `POST /devices` per client address and minute |
| `saves.enabled` | `false` | Master switch (also `CURITOR_saves__enabled=true`). Needs `auth.authenticator` |
| `saves.maxSlotBytes` | `262144` | Largest payload of one slot (UTF-8 bytes) |
| `saves.maxSlotsPerPlayer` | `16` | Slots one player may hold |
| `saves.writesPerMinute` | `60` | Writes (`PUT`) per player and minute |
| `service.dataFolder` | `data` | Where device hashes and save slots live. In Docker it is `/app/data`, a named volume in `docker-compose.yml` (back it up) |

| Call | Purpose |
| --- | --- |
| `POST /devices` | Reference authenticator only: creates a device and returns `{ playerId, scheme, token }` **once** (status 201, `Cache-Control: no-store`). Rate limited |
| `DELETE /devices/me` | Header `Authorization: Bearer <token>`. Removes **all saves of the player and the device**; the token stops working at once. `204` |
| `GET /saves` | Your slots with `revision`, `schemaVersion`, `savedAtUnixMs`, `bytes` |
| `GET /saves/{slot}` | `{ slot, revision, schemaVersion, payload, savedAtUnixMs }` and an `ETag` with the revision, or `404 save.notFound` |
| `PUT /saves/{slot}` | Body `{ "schemaVersion": 1, "payload": "<text>", "savedAtUnixMs": 0 }` with header `If-Match: <revision>`. No `If-Match` (or `0`) means "create, must not exist yet". A different revision answers `409 save.conflict` and changes nothing: read, merge, retry. Returns the new `revision` |
| `DELETE /saves/{slot}` | Removes the slot (`204`, also when it did not exist) |

All save calls carry `Authorization: Bearer <token>` (never in a URL). The service works on the player id the authenticator returns, never on the token, so one player can never read another player's slots. The payload is opaque: the server checks the envelope (shape, size, slot name) and never looks into it. Slot names are lowercase letters, digits, `.`, `_`, `-` (up to 64, start with a letter, no `..`), so a name is never a path.

| Code | HTTP | Meaning |
| --- | --- | --- |
| `auth.missing`, `auth.invalid`, `auth.expired` | 401 | no, unknown/wrong (identical answer) or expired credential |
| `auth.unavailable` | 503 | identity store failed, retry later |
| `auth.disabled`, `save.disabled` | 404 | feature is off; the message names the setting |
| `auth.rate`, `save.rate` | 429 | too many devices or writes |
| `save.notFound` | 404 | slot never written |
| `save.conflict` | 409 | `If-Match` does not match the slot's revision |
| `save.too_large` | 413 | payload above `saves.maxSlotBytes` |
| `save.limit` | 422 | new slot beyond `saves.maxSlotsPerPlayer` |
| `save.slot.invalid`, `save.payload.invalid`, `save.revision.invalid` | 400 | slot name, envelope or `If-Match` malformed |
| `save.io`, `save.corrupt.*` | 503, 500 | storage failed or a stored slot is damaged (delete the slot to recover) |

`/metrics` adds `savesWritten`, `savesRejected` (every refused write: conflict, size, limit, rate, malformed) and `devicesIssued`.

**Privacy.** What is stored: for every device a random player id (`dev-...`), the **SHA-256 hash of its token** (never the token), and the issue and expiry time; for every slot the payload your game wrote, its schema version, a revision counter and the write time. No name, e-mail, address or IP address is stored (the client address is only held in memory for the rate limit). Deleting: `DELETE /devices/me` removes the device and all its saves in one call; `DELETE /saves/{slot}` removes one slot. Data lives in the data folder only (`devices.json`, `saves/<hash of player id>/s_<slot>.json`), so you can back it up or wipe it yourself. **Token loss:** the token exists only on the player's device. If it is lost (new phone, cleared app data) nobody, including you, can get the player's saves back: the identity is gone. Say so in your privacy text, or connect an auth system with real accounts. Payloads can contain whatever your game writes, so keep personal data out of them or tell your players.

The device store is a single JSON file rewritten on every change and the save backend is one directory per player on one disk: right for one service instance and a few thousand players. For more, implement `IDeviceTokenStore` and `ISaveBackend` (both are extension points) and pass them to `ServiceHost.StartAsync`.

**Client: `HttpSaveStore`.** The game side of these routes is the save store adapter `HttpSaveStore : ISaveStore` (package `com.curitor.onlinesaves`, guide in its documentation): it plugs into the same `SaveService`, settings, progress and run-statistics code as the offline stores, with your HTTP transport and your `IIdentityProvider`. It sends `If-Match`, remembers revisions, wraps documents in the client-side save envelope (counted against `saves.maxSlotBytes`) and maps the codes below to the port's `SaveErrors`. The port contract and the settings, progress and run-statistics contracts run against this service in `Tests/HttpSaveStoreContractTests.cs`.

### Connect your own auth system

You do not have to use device tokens. The server asks one interface, `IAuthenticator` (`Protocol/Identity`), who is calling and gets a stable player id or an error code (`auth.missing`, `auth.invalid`, `auth.expired`). Write your own (OIDC/JWT validation, a platform ticket, an account database, or just trust a gateway header), register it with an `IModuleInstaller`, pass the installer to `ServiceHost.StartAsync(config, installers: new[] { new MyAuthInstaller() })` and set `"auth": { "authenticator": "<your StableId>" }`. Everything else (saves, rate limits, deletion of saves) keeps working on the player id you return; `POST /devices` then answers `404` because your system issues the credentials. The client side is the matching `IIdentityProvider` of the identity module. Full guide: the identity module documentation, section "Connect your own auth system".

A working example ships in `SessionService/ExampleAuthenticator.cs`: a fixed list of known secrets, one per player. Try it without writing code: set `CURITOR_EXAMPLE_SECRETS="alice=alice-secret;bob=bob-secret"` and `"auth": { "authenticator": "example.auth.secrets" }`, start the stack, and send `Authorization: Bearer alice-secret`; the saves of that request belong to the player `alice`. The client side is any `IIdentityProvider` that returns the secret as its credential. Use the file as the template for your own authenticator; it is not meant for production (the secrets sit in an environment variable).

## 3c Leaderboards with replay verification (optional, off by default)

For single-player games that want a weekly ranking among players. The server never believes a score a client reports: the client sends the **seed of the week and the log of its moves**, and the server **replays** them with a verifier that comes from your game's rules and enters only the score the replay produces (design: ADR-0018). Off until you switch it on; while off the routes answer `404 lb.disabled`, no state is kept and no file is created. It needs identity (`auth`).

```
"leaderboards": { "enabled": true, "verifier": "dungeon.run.v1", "boards": ["weekly"], "maxIntentLogBytes": 65536, "submitsPerMinute": 6 }
```

Set the secret of the weekly seed in the environment, never in a file you share: `CURITOR_leaderboards__seedSecret` (at least 16 characters). The seed of a board and period is the HMAC of that secret over the board id and the period, so a client cannot compute it before the server hands it out.

| Key | Default | Meaning |
| --- | --- | --- |
| `leaderboards.enabled` | `false` | Master switch. Needs `auth.authenticator` |
| `leaderboards.verifier` | empty | Rules version of the verifier that judges new runs. A run that names another version is refused (`lb.rules.mismatch`) |
| `leaderboards.seedSecret` | empty | Secret of the weekly seed; use the environment variable |
| `leaderboards.boards` | empty | Board ids this service accepts |
| `leaderboards.maxIntentLogBytes` | `65536` | Largest move log; checked before anything is parsed or replayed |
| `leaderboards.maxDeckEntries` | `100` | Largest deck list |
| `leaderboards.submitsPerMinute` | `6` | Runs per player and minute |
| `leaderboards.verifyTimeoutSeconds` | `5` | Wall-clock limit of one replay; a run that needs longer is dropped |
| `leaderboards.maxConcurrentVerifies` | `2` | Replays at the same time |
| `leaderboards.queueLimit` | `8` | Runs that may wait for a replay slot; more answer `503 lb.busy` |
| `leaderboards.maxEntriesPerPeriod` | `10000` | Entries kept per board and week (the best ones) |

| Call | Purpose |
| --- | --- |
| `GET /leaderboards/{board}/seed` | `{ board, period, seed, rulesVersion, periodStartUnixMs, periodEndUnixMs }`. The period is the current ISO week in UTC (for example `2026-W48`); `seed` is a decimal string |
| `POST /leaderboards/{board}/runs` | `Authorization: Bearer <token>`. Body `{ "period", "seed", "rulesVersion", "deck": ["id", ...], "intentLog": "<base64>", "claimedScore": 0 }`. Returns `{ accepted, stored, rank, score: { primary, tiebreak, summary }, claimMatches }`. `claimedScore` is only compared (`claimMatches`), never stored |
| `GET /leaderboards/{board}/entries?period=&offset=&limit=` | Entries best first (`limit` up to 100). A player is shown as a short hash, never as the identity id; with a valid token `own` marks your entry |

The server checks cheap things first and **never replays** a run that fails one of them: board, rate limit, period (only the current week takes runs), size, deck, rules version and seed. Then it replays with a time limit and a queue limit. One entry is kept per player and week, the best one (higher `primary` wins, then higher `tiebreak`). Codes: `lb.disabled`, `lb.board.unknown` (404), `leaderboard.period.invalid`, `leaderboard.submission.invalid`, `leaderboard.seed_mismatch`, `leaderboard.rules_version` (400), `leaderboard.log_too_large` (413), `lb.period.closed` (409), `lb.run.rejected` (422, the verifier's reason; its own code is named in the message) and the verifier's contract codes `leaderboard.*` such as `leaderboard.too_many_steps` (422), `lb.run.timeout` (408), `lb.rate` (429), `lb.busy` (503). The `leaderboard.*` codes are the ones of the leaderboard contract in `Protocol/Core/Leaderboard.cs`. `/metrics` adds `leaderboardRunsAccepted` and `leaderboardRunsRejected`.

**The verifier is yours.** The service knows no game. A verifier implements `IRunVerifier` of the leaderboard contract (`Protocol/Core/Leaderboard.cs`, the same interface your game's offline leaderboard uses, so one verifier serves both): `RulesVersion` and a pure `Verify(RunSubmission)` that replays the run from the seed, deck and move log and returns a `Score` (primary, tiebreak, at most eight summary entries) or an error with the reason. It may use no clock, files, network or randomness besides the seed, and it must count its own steps and fail at a limit. Pass it to `ServiceHost.StartAsync(config, verifiers: new[] { new MyVerifier() })` and set `leaderboards.verifier` to its `RulesVersion`; without a registered verifier the service refuses to start and says so. `ISeedSource` and `ILeaderboardStore` (reference stores: a JSON file per board and week in `data/leaderboards`, and in memory) are replaceable the same way. The server stays product-neutral: this repository contains no game's rules and no verifier. Yours lives in your own project, next to the game rules it replays.

**Loading your verifier without changing the server.** List the assembly in `leaderboards.verifierAssemblies`, for example `"verifierAssemblies": ["plugins/MyGame.Verifier.dll"]`, and copy the dll with its dependencies into the `plugins` folder next to `server-config.json` (in Docker, mount it: `./plugins:/app/plugins:ro` in `docker-compose.yml`). The service loads exactly the files you list, only from that folder (nothing is scanned or downloaded), finds the classes that implement `IRunVerifier` (a public static `Create()` or a public parameterless constructor), registers them and logs the SHA-256 of each file. Set `leaderboards.verifier` to the `RulesVersion` of the one that judges new runs. A listed file that is missing, outside the folder, not loadable or without a verifier stops the start with the reason. **A plugin runs with the rights of the service**: list only assemblies you built or trust. Your verifier project references `Curitor.SessionService.dll` for the contract types.

## 4 The relay

Datagram format: byte 0 is the kind (1 bind, 2 data, 3 bind acknowledgement), byte 1 the slot, the rest is your payload. A member sends one bind datagram with its relay token, then data. Clients reach the host, the host reaches one slot or all clients (slot 255). The relay never reads payloads, forwards only inside one lobby, drops packets above `relayMaxPacketBytes` and drops excess packets per client (token bucket from `relayPacketsPerSecond` and `relayBurstPackets`). Forwarding allocates no memory per packet.

Open the relay port for **UDP** and the HTTP port for **TCP** in your firewall. Put the HTTP port behind a TLS proxy if it is reachable from the internet.

## 5 Migrating from local to your own hosting

The stack is plain containers, so every step is the same stack on a bigger machine.

**Phones in the same Wi-Fi.** Set `CURITOR_service__relayPublicHost` to the LAN address of the computer before `docker compose up` (PowerShell: `$env:CURITOR_service__relayPublicHost = '192.168.0.12'`), allow TCP 8080 and UDP 7778 (and 7777 for the game server) in the firewall, and point the game at `http://<that address>:8080`. The default `127.0.0.1` only works on the same computer, because the lobby hands this address to every client.

**VPS.** Install Docker, copy this folder and your `build`, set `CURITOR_service__relayPublicHost` to the public name or IP, open the ports (TCP 8080 behind a TLS proxy, UDP 7778 and 7777), run `docker compose up -d --build`.

**Container hosts.** Run the two images (`curitor-session-service`, `curitor-game-server`) as services. Mount or inject `server-config.json`. Expose the relay and game ports as UDP. Use `/health` as the health check; the images already declare one.

**Orchestrators and game server fleets.** The session service asks an allocation port (`IGameServerAllocator`) for a game server. The skeleton ships a static pool (`service.allocationPool`). To use a fleet, implement the interface (`AllocateAsync`, `ReleaseAsync`) against your orchestrator's API and pass it to `ServiceHost.StartAsync`. The game and the HTTP API do not change.

## 6 Updating

Clients and servers must run the same protocol and the same catalog. After each game update rebuild the game server, set the new `catalogHash`, and restart with `docker compose up -d --build`. A client with another version or catalog is refused at join with a clear reason, so a forgotten update never causes silent desyncs.

## 7 What you operate yourself

You run the stack, so you are responsible for:

- the machine or container host, its operating system updates and its backups;
- the firewall, TLS for the HTTP port, and protection against floods of traffic (choose a hoster that offers it; the relay limits traffic per member but cannot absorb a network attack);
- restarts and monitoring: check `/health` and `/metrics` and the logs regularly;
- player data protection: IP addresses and names pass through your servers; you decide retention and inform players;
- costs of the machines and traffic: the relay carries the traffic of every relayed match;
- keeping server and clients on the same version.

The skeleton does not include accounts, rankings, purchases, fleet management or client-side anti-cheat. Fairness relies on the server being the authority.

## 8 Checks

Once the stack runs, `powershell -File smoke/smoke.ps1` is the check of the whole service side (section 1, step 4). Section 9 adds the check from a real game client.

## 9 Check a running stack from Unity (diagnostics mode)

`smoke.ps1` checks the service side. This check proves the **whole path from a real game client**: lobby and join with the version/catalog handshake, allocation of the game server, an NGO connection to the allocated server, the module's handshake on that connection, intents up, snapshots down.

The game server has a game-neutral **diagnostics mode**, off by default. When it is on, the server registers one intent type (`mp.diag.ping`, a counter) through the same admission path real games use (type registry, size, rate limit, sequence; the sender comes from the transport), answers every accepted ping with the counter so the client can measure the round trip, and sends snapshots of synthetic moving entities (default 300, walking pace) at the tick rate of `server-config.json`, encoded per client against the last acknowledged state.

Switch it on with any of these (an argument or the environment variable overrides the config file):

| Way | Setting |
| --- | --- |
| `server-config.json` | `"diagnostics": { "enabled": true, "entities": 300 }` |
| Environment of the game server | `CURITOR_DIAGNOSTICS=1` (the compose file passes it through) |
| Argument of the server executable | `-curitor-diagnostics`, entity count with `-curitor-diagnostics-entities 500` |

Run the check (Windows PowerShell, Docker and the Unity editor of your project installed, Linux server build in `build`):

```
powershell -File smoke/e2e.ps1 -ProjectPath "<your Unity project>" -Down
```

The script starts the stack with `CURITOR_DIAGNOSTICS=1`, runs `smoke.ps1`, starts Unity in batch mode with the PlayMode test `ContainerEndToEndTests` (category `Container`) and prints one line of numbers, for example the entity count, snapshots per second, KB/s per client against the 40 KB/s profile budget, and the ping round trip (min, mean, max). `-Down` stops the containers afterwards. Without the script: start the stack yourself with `CURITOR_DIAGNOSTICS=1`, set `CURITOR_CONTAINER_E2E=1` and run the test from the Test Runner; it is skipped (ignored with a message) when the variable is missing or `/health` does not answer, so it never fails a normal test run.

Settings of the test (environment variables): `CURITOR_E2E_URL` (default `http://127.0.0.1:8080`), `CURITOR_E2E_PRODUCT` and `CURITOR_E2E_CATALOG` (as in `server-config.json`), `CURITOR_E2E_ENTITIES` (as configured on the server), `CURITOR_E2E_SECONDS` (measuring time, default 10), `CURITOR_E2E_HOSTMAP` (the allocation names the game server by its container host name `game-server`; a local run maps it to `127.0.0.1`, for a remote host use `game-server=<public name>`).

Leave the diagnostics mode off in production. It adds no game rules, but it answers pings and sends synthetic data to every client that passes the handshake.


## 10 AI helper skill (optional)

This repository ships with an AI helper skill, `curitor-server-start`, that guides your coding agent (for example Claude Code) through starting the local server and checking it: it looks at what is already on your machine (Docker, .NET, free ports, an existing clone and its version), tells you its plan and asks once before it downloads, builds or starts anything, and calls the job done only when `/health` answers and the smoke test passes. It does not replace this README; it follows the same steps.

- The skill sits in `.claude/skills/curitor-server-start/` and is the same file the Unity package installs into your project (module `com.curitor.agents`), so you have one copy per project.
- The skill reads its values (ports, variable names, health path, smoke test, port block per product) from `ai/server.json` and does not hard-code them. `ai/server-check.ps1` answers its read-only questions as one JSON object (`powershell -NoProfile -File ai/server-check.ps1`, or `pwsh` on macOS and Linux); it changes nothing.
- Your own notes for the skill go into `LOCAL.md` next to its `SKILL.md`; updates never touch that file. Use your own prefix for your own skills (`curitor-` is reserved).
- Operating, updates, firewall and costs beyond a local test remain yours.
