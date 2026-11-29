# BingoApp: Architecture Design Document

> **Status:** describes the code as of commit `7bc995b` (main, 2026-11-29).
> **Diagrams:** Mermaid. The built-in VS Code Markdown preview does **not** render Mermaid on its own; install the
> *Markdown Preview Mermaid Support* extension (`bierner.markdown-mermaid`), then open the preview with
> `Ctrl+Shift+V`. GitHub renders these diagrams with no setup.

## Contents

1. [System overview](#1-system-overview)
2. [Deployment topology](#2-deployment-topology)
3. [Critical user journeys](#3-critical-user-journeys)
4. [How the SSE live updates work (tutorial)](#4-how-the-sse-live-updates-work-tutorial)
5. [Component cohesion](#5-component-cohesion)
6. [Database entities](#6-database-entities)
7. [Architectural decisions](#7-architectural-decisions)
8. [Performance estimates](#8-performance-estimates)
9. [Known risks and follow-ups](#9-known-risks-and-follow-ups)

---

## 1. System overview

BingoApp is a bingo caller. A **dealer** draws balls from a web page. **Viewers** (players) scan a QR code and watch
the game update live on their phones. The game is read-only for them.

| Layer | Technology | Where |
|---|---|---|
| UI | Static HTML and vanilla JS (no build step), served by nginx | `src/UI/` |
| API | ASP.NET Core 10 (controllers), EF Core with Npgsql | `src/BingoBongo/` |
| Database | PostgreSQL 17 | `src/compose.yaml` (`db`) |
| Live push | Server-Sent Events, fanned out with Postgres `LISTEN/NOTIFY` | `src/BingoBongo/Live/` |
| Public access | ngrok tunnel with HTTP basic auth (viewer paths exempt) | `src/ngrok/` |

```mermaid
flowchart LR
    Dealer["Dealer browser<br/>index.html"]
    Viewer["Viewer phone<br/>watch.html"]
    subgraph Edge["Edge"]
        Ngrok["ngrok tunnel<br/>basic auth policy"]
        Nginx["nginx<br/>static files + /api proxy"]
    end
    subgraph App["API process"]
        Ctl["Controllers"]
        Store["GameStore"]
        Live["SSE: SseStream,<br/>GameEventHub,<br/>PgNotificationListener"]
    end
    DB[("PostgreSQL<br/>games, draws, viewers")]

    Dealer -->|"HTTPS"| Ngrok
    Viewer -->|"HTTPS"| Ngrok
    Ngrok --> Nginx
    Nginx -->|"/api/* proxied"| Ctl
    Ctl --> Store
    Ctl --> Live
    Store -->|"SQL, pg_notify issued before COMMIT"| DB
    DB -.->|"notification delivered after COMMIT"| Live
    Live -.->|"text/event-stream"| Nginx
```

---

## 2. Deployment topology

`docker compose up` starts four containers. The API is **not** published to the host; everything goes through
nginx, so the browser only ever talks to one origin (no CORS needed in Docker).

```mermaid
flowchart TB
    Internet(["Internet"])
    LAN(["LAN device"])
    subgraph Host["Docker host"]
        subgraph net["compose network"]
            ngrok["ngrok:3<br/>public HTTPS URL"]
            ui["ui: nginx 1.30<br/>port 80 -> host 8080"]
            api["api: ASP.NET 10<br/>port 8080, internal only"]
            db[("db: postgres:17<br/>volume pgdata")]
        end
    end
    Internet --> ngrok --> ui
    LAN -->|"http://host:8080"| ui
    ui -->|"proxy_pass /api/ -> api:8080/"| api
    api -->|"EF Core pool + 1 LISTEN connection"| db
```

**Local development (no Docker for the app):** `npm run serve` serves the UI on `:8080`, and the API listens on `:5001`.
`api.js` works out the API address from the page's host. `LanCorsPolicy` allows origins on port 8080 that are
loopback or private-LAN addresses only.

**nginx settings that matter for SSE** (`src/UI/nginx.conf`):

| Setting | Why |
|---|---|
| `proxy_buffering off` | Without it nginx holds events in its buffer instead of passing them on immediately |
| `proxy_http_version 1.1` + `Connection ''` | Keeps the upstream connection open (no `Connection: close`) |
| `proxy_read_timeout 1h` | A quiet stream is not cut off. The 15 s heartbeat keeps it active anyway |
| `X-Accel-Buffering: no` (sent by the API) | Turns buffering off per response, as a backup |

---

## 3. Critical user journeys

### CUJ-1: The dealer starts a game and draws balls

The game key is created in the browser's first action. The game row is created lazily on the first draw or state
call. The key goes into the URL (`?game=`) so a page refresh keeps the game.

```mermaid
sequenceDiagram
    autonumber
    actor D as Dealer
    participant P as index.html
    participant API as BingoController
    participant S as GameStore
    participant DB as PostgreSQL

    D->>P: Click ball or press Enter
    P->>API: GET /GetGameKey
    API-->>P: new GUID (nothing stored yet)
    P->>P: history.replaceState(?game=GUID)
    P->>API: GET /Events?GameKey=GUID (opens SSE, see section 4)
    P->>API: GET /Get?GameKey=GUID
    API->>S: DrawAsync(gameKey)
    S->>DB: BEGIN
    S->>DB: INSERT games ... ON CONFLICT DO NOTHING
    S->>DB: SELECT * FROM games WHERE id=... FOR UPDATE
    S->>DB: SELECT ball FROM draws ORDER BY seq
    S->>S: BallPicker.Next (balanced across B-I-N-G-O)
    S->>DB: INSERT draws, UPDATE games
    S->>DB: SELECT pg_notify('game_events', gameId) (issued, held)
    S->>DB: COMMIT
    Note right of DB: notification delivered to listeners now
    API-->>P: currentNumber, history
    P->>P: render board and history track
```

### CUJ-2: A viewer joins through the QR code and watches

```mermaid
sequenceDiagram
    autonumber
    actor V as Viewer
    participant W as watch.html
    participant API as ViewerController
    participant DB as PostgreSQL

    V->>W: Scan QR, opens watch.html?join=JoinCode
    W->>API: POST /viewers?join=JoinCode
    API->>DB: find game by join_code, INSERT viewers
    API-->>W: viewerId
    W->>W: replaceState(?v=viewerId), drops ?join
    W->>API: GET /watch/viewerId/state
    alt unknown viewer
        API-->>W: 404
        W->>V: Game not found
    else known viewer
        API-->>W: snapshot (no joinCode, no GameKey)
        W->>API: GET /watch/viewerId/events (SSE)
        API->>DB: UPDATE viewers SET last_seen_at (commits on its own)
        API->>DB: pg_notify (separate statement, delivered at once)
        API-->>W: event: state (snapshot)
        Note over W,API: The dealer's stream also gets a new snapshot,<br/>so the viewer count goes up
    end
```

The viewer never learns the **GameKey**, so they cannot draw, reset or turn on auto pilot. Reloading `?v=` resumes as the same viewer.

### CUJ-3: Auto pilot (hands-free drawing)

Auto pilot runs **in the dealer's browser**. The server only stores *when* the next draw is due.

```mermaid
sequenceDiagram
    autonumber
    participant T1 as Dealer tab 1
    participant T2 as Dealer tab 2
    participant API as API
    participant DB as PostgreSQL

    T1->>API: POST /AutoPilot?on=true
    API->>DB: BEGIN, next_draw_at = now + 10s, pg_notify (held), COMMIT
    API-->>T1: 204
    API-->>T1: SSE snapshot with autoPilot.nextDrawAt = X
    API-->>T2: SSE snapshot with autoPilot.nextDrawAt = X
    Note over T1,T2: Both tabs set setTimeout until X
    par both timers fire
        T1->>API: GET /Get?due=X
    and
        T2->>API: GET /Get?due=X
    end
    API->>DB: tab 1 wins the row lock: X is still scheduled, so it draws and sets next = X+10s
    API->>DB: tab 2 gets the lock next: scheduled is now X+10s, not X, so it is skipped
    API-->>T1: new ball
    API-->>T2: current state (Skipped, no ball drawn)
    Note over T1,T2: Exactly one ball per tick
```

`AutoPilotSchedule.IsDue` compares times at microsecond precision because that is what Postgres stores. Auto pilot
turns itself off after 75 draws and on reset. If a draw fails, `autopilot.js` reloads the state after 2 s and reschedules.

### CUJ-4: Reset mid-game

`POST /Reset` deletes the draws, adds 1 to `round` and clears auto pilot in a single locked transaction. It issues
the `pg_notify` just before `COMMIT`, and the notification is delivered after it. Viewer streams **stay open** and receive the cleared board as an ordinary snapshot. No special
"reset" event is needed.

### CUJ-5: Recovery (refresh, network drop, API restart)

```mermaid
flowchart TD
    A["Page loads with ?game= or ?v="] --> B["GET state snapshot"]
    B --> C["Open EventSource"]
    C --> D{"Stream status"}
    D -->|"open"| E["Apply each 'state' event"]
    D -->|"error, readyState CONNECTING"| F["Browser retries by itself<br/>(server sends a fresh snapshot on reconnect)"]
    F --> D
    D -->|"error, readyState CLOSED<br/>(e.g. proxy 502 while the API restarts)"| G["close, wait 3 s"]
    G --> B
    E --> D
```

A full snapshot is sent on every (re)connect, so a client that reconnects always catches up without any replay logic.

---

## 4. How the SSE live updates work (tutorial)

### 4.1 What SSE is

Server-Sent Events is a plain HTTP response that **never finishes**. The server keeps writing text frames to it,
and the browser's `EventSource` API parses them and fires events. It is one-way (server to client), and the
browser reconnects automatically.

A real stream from `GET /api/watch/{viewerId}/events` looks like this:

```text
HTTP/1.1 200 OK
Content-Type: text/event-stream
Cache-Control: no-cache
X-Accel-Buffering: no

event: state
data: {"round":1,"numberOfDrew":2,"currentNumber":"N31","history":{"0":"B7","1":"N31"},"autoPilot":{"on":false,"nextDrawAt":null},"serverTime":"2026-11-29T18:00:00Z","viewerCount":3,"joinCode":null}

: ping

event: state
data: {"round":1,"numberOfDrew":3,"currentNumber":"G50", ...}

```

* `event: state` plus a `data:` line plus a **blank line** makes one event. The page listens with
  `events.addEventListener('state', ...)`.
* `: ping` is an SSE **comment**. The browser ignores it, but it keeps proxies (nginx, ngrok) from treating the
  connection as idle and drives viewer presence.
* Every `state` event is a **full snapshot**, never a diff.

### 4.2 Where an event comes from: the five hops

> **Wording used throughout this document.** A notification has two moments:
> * **Issued:** `GameStore` runs `SELECT pg_notify(...)`. For draws, resets and auto pilot this happens **before
>   `COMMIT`**, inside the write transaction.
> * **Delivered:** Postgres hands the notification to the listening connections. This happens only **after the
>   transaction commits**, and never if it rolls back.
>
> So "issued before commit" and "delivered after commit" both describe the same notification.

```mermaid
flowchart LR
    subgraph Write["1. Write path (any API instance)"]
        GS["GameStore<br/>DrawAsync / ResetAsync /<br/>SetAutoPilotAsync /<br/>UpdatePresenceAsync"]
    end
    subgraph PG["2. PostgreSQL"]
        N["pg_notify('game_events', gameId)<br/>issued before COMMIT,<br/>delivered after COMMIT"]
    end
    subgraph Inst["Every API instance"]
        L["3. PgNotificationListener<br/>LISTEN game_events<br/>(1 dedicated connection)"]
        H["4. GameEventHub<br/>gameId -> subscriptions"]
        S1["5. SseStream (dealer)"]
        S2["5. SseStream (viewer A)"]
        S3["5. SseStream (viewer B)"]
    end
    GS --> N
    N --> L
    L -->|"Publish(gameId)"| H
    H -->|"Signal()"| S1
    H -->|"Signal()"| S2
    H -->|"Signal()"| S3
    S1 -->|"load snapshot, write frame"| B1["Dealer browser"]
    S2 --> B2["Viewer A"]
    S3 --> B3["Viewer B"]
```

What crosses each hop:

| Hop | Carries | Code |
|---|---|---|
| GameStore to Postgres | `pg_notify` with the **game id only**, issued before `COMMIT` | `Games/GameStore.cs` `NotifyAsync` |
| Postgres to listener | the same notification, delivered after `COMMIT` | `Live/PgNotificationListener.cs` |
| Listener to hub | `hub.Publish(gameId)` | `OnNotification` |
| Hub to stream | one `true` written into a 1-slot channel ("something changed") | `Live/GameEventHub.cs` |
| Stream to browser | a fresh snapshot **read from the DB**, serialized as `event: state` | `Live/SseStream.cs` |

The key idea is that **notifications are doorbells, not packages.** Nothing about the change itself is passed
along. Each stream reads the current truth from the database, so it can never apply a change out of order or
miss one.

### 4.3 The full journey of one ball

```mermaid
sequenceDiagram
    autonumber
    participant DP as Dealer page
    participant C as BingoController
    participant GS as GameStore
    participant PG as PostgreSQL
    participant L as PgNotificationListener
    participant H as GameEventHub
    participant SS as SseStream (viewer)
    participant VP as Viewer page

    Note over SS,VP: Already connected. SseStream waits on<br/>WhenAny(heartbeat tick, hub change)
    DP->>C: GET /Get?GameKey=K
    C->>GS: DrawAsync(K)
    GS->>PG: BEGIN, lock row, INSERT draw
    GS->>PG: SELECT pg_notify('game_events', K) (issued)
    Note right of PG: held by Postgres, NOT delivered yet
    GS->>PG: COMMIT
    PG-->>L: notification delivered, payload K
    C-->>DP: HTTP 200 with the ball
    L->>H: Publish(K)
    H->>SS: Signal() (1-slot channel)
    SS->>SS: change task completes, TryRead
    SS->>PG: new DI scope: load viewer snapshot (3 queries)
    PG-->>SS: committed state incl. new ball
    SS-->>VP: event: state, data: {...}
    VP->>VP: applySnapshot: board, track, countdown
```

Why `pg_notify` is issued **before** `COMMIT`: Postgres holds the notification and delivers it *only after* the
transaction commits. A rolled-back draw therefore never rings the doorbell, and a listener that wakes up is
guaranteed to see the committed row. `FailedCommitNotifyTests` checks this: it makes Postgres reject the
`COMMIT` of a draw, a reset and an auto pilot toggle, and asserts that no notification arrives.

**The presence writes are the exception.** `UpdatePresenceAsync` does not open a transaction. Its `UPDATE viewers`
commits on its own, and the `pg_notify` that follows is a separate statement that is delivered as soon as it
runs. The end result is the same: the change is committed before the notification is delivered.

```mermaid
sequenceDiagram
    participant GS as GameStore
    participant PG as PostgreSQL
    participant L as Listener
    Note over GS,L: Draw, reset, auto pilot (one transaction)
    GS->>PG: BEGIN
    GS->>PG: write rows
    GS->>PG: pg_notify (issued, held)
    GS->>PG: COMMIT
    PG-->>L: delivered
    Note over GS,L: Viewer connect or disconnect (no transaction)
    GS->>PG: UPDATE viewers (commits on its own)
    GS->>PG: pg_notify (issued)
    PG-->>L: delivered at once
```

### 4.4 Inside one SSE connection: the `SseStream.RunAsync` loop

```mermaid
flowchart TD
    Start(["GET .../events"]) --> H1["Set headers:<br/>text/event-stream, no-cache,<br/>X-Accel-Buffering: no"]
    H1 --> P1{"Viewer stream?"}
    P1 -->|"yes"| PC["presence(Connected):<br/>last_seen_at = now, NOTIFY"]
    P1 -->|"no (dealer)"| Sub
    PC --> Sub["hub.Subscribe(gameId)"]
    Sub --> SA["response.StartAsync"]
    SA --> First["Load snapshot, write 'event: state'"]
    First --> Wait["await WhenAny(<br/>timer tick, channel has item)"]
    Wait -->|"change"| Chg{"channel still open?"}
    Chg -->|"yes"| Rd["TryRead, then load snapshot<br/>and write 'event: state'"]
    Rd --> Wait
    Chg -->|"no"| Fin
    Wait -->|"tick (15 s)"| Ping["write ': ping', flush"]
    Ping --> P2{"Viewer stream?"}
    P2 -->|"yes"| HB["presence(Heartbeat):<br/>last_seen_at = now, no NOTIFY"]
    P2 -->|"no"| Wait
    HB --> Wait
    Wait -->|"client disconnects<br/>(RequestAborted)"| Fin["finally"]
    Fin --> P3{"Viewer stream?"}
    P3 -->|"yes"| PD["presence(Disconnected):<br/>last_seen_at = NULL, NOTIFY"]
    P3 -->|"no"| Done(["unsubscribe, end"])
    PD --> Done
```

Two details worth knowing:

* **Subscribe before the first load.** If the order were reversed, a change that happened between loading and
  subscribing would be missed until the next change:

```mermaid
sequenceDiagram
    participant S as SseStream
    participant H as Hub
    participant DB as DB
    Note over S,DB: Wrong order (not what the code does)
    S->>DB: load snapshot (no ball 5 yet)
    DB-->>H: ball 5 committed, notification delivered, nobody subscribed, lost
    S->>H: subscribe
    Note over S: client shows a stale board until the next change
    Note over S,DB: Actual order
    S->>H: subscribe
    DB-->>H: ball 5 committed, notification delivered, signal stored in channel
    S->>DB: load snapshot (may already include ball 5)
    S->>S: channel has a signal, so reload again (harmless)
```

* **The `tick ??=` / `change ??=` pattern** keeps the task that did not win `WhenAny` waiting for the next round,
  so a heartbeat never cancels a pending change, and the reverse.

### 4.5 Coalescing: why a burst becomes one reload

Each subscription is a `Channel` bounded to **1** item with `DropOldest`. A second signal that arrives before the
stream has read the first one replaces it instead of queuing.

```mermaid
sequenceDiagram
    participant H as GameEventHub
    participant Ch as Channel (capacity 1)
    participant S as SseStream
    H->>Ch: Signal #1 (slot full)
    Note over S: busy writing a previous frame
    H->>Ch: Signal #2, drops #1, slot still full
    H->>Ch: Signal #3, drops #2
    S->>Ch: TryRead, gets 1 item
    S->>S: ONE snapshot load reflects all 3 changes
```

Because every event is a full snapshot, losing the intermediate signals loses no information. A slow client
can never cause an unbounded queue on the server.

### 4.6 Scaling out: many API instances

```mermaid
flowchart TB
    D["Dealer, connected to instance A"] -->|"GET /Get"| A
    subgraph A["API instance A"]
        AL["Listener"] --> AH["Hub"] --> AS["Dealer stream"]
    end
    subgraph B["API instance B"]
        BL["Listener"] --> BH["Hub"] --> BS["Viewer streams"]
    end
    A -->|"pg_notify issued before COMMIT"| PG[("PostgreSQL<br/>channel game_events")]
    PG -->|"delivered after COMMIT"| AL
    PG -->|"delivered after COMMIT"| BL
    BS --> V["Viewers, connected to instance B"]
```

Every instance `LISTEN`s, so a change made on A reaches viewers on B with no Redis or message broker. After the
listener (re)connects, it calls `hub.PublishAll()`. Anything that changed while it was not listening produced no
notification for it, so every local stream reloads once.

### 4.7 The browser side

```mermaid
stateDiagram-v2
    [*] --> CONNECTING: new EventSource(url)
    CONNECTING --> OPEN: 200 + text/event-stream
    OPEN --> OPEN: 'state' event, applySnapshot()
    OPEN --> CONNECTING: network drop (browser retries by itself)
    CONNECTING --> CLOSED: non-200 response (e.g. 502, 404)
    CLOSED --> Reload: page code, after 3 s
    Reload --> CONNECTING: GET state, then a new EventSource
    note right of CLOSED
        The browser gives up on a non-200.
        index.html and watch.html reopen it themselves.
        watch.html shows "Game not found" on 404.
    end note
```

The page shows "Live" or "Reconnecting…" from `readyState` (`live.js` `statusText`). The countdown corrects for
clock skew between phone and server using `serverTime`: `offset = serverTime - Date.now()`.

### 4.8 Viewer presence over SSE

```mermaid
sequenceDiagram
    participant V as Viewer stream
    participant DB as viewers table
    participant Dealer as Dealer stream
    V->>DB: Connected: last_seen_at = now, NOTIFY
    DB-->>Dealer: snapshot, viewerCount + 1
    loop every 15 s
        V->>DB: Heartbeat: last_seen_at = now (no NOTIFY)
    end
    V->>DB: Disconnected: last_seen_at = NULL, NOTIFY
    DB-->>Dealer: snapshot, viewerCount - 1
    Note over DB: A viewer counts as watching while<br/>last_seen_at > now - 2 x heartbeat (30 s).<br/>A crashed instance's viewers age out in 30 s.
```

---

## 5. Component cohesion

### 5.1 Backend modules

```mermaid
flowchart TB
    subgraph Web["Web layer (HTTP shape and validation only)"]
        BC["BingoController<br/>dealer: Get, State, Reset,<br/>AutoPilot, Events, GetGameKey"]
        VC["ViewerController<br/>public: viewers, watch/state,<br/>watch/events"]
        CORS["LanCorsPolicy"]
    end
    subgraph Games["Games: domain"]
        GS["GameStore<br/>(imperative shell: transactions,<br/>locking, notify)"]
        BP["BallPicker"]
        APS["AutoPilotSchedule"]
        GSF["GameSnapshotFactory"]
        VPr["ViewerPresence"]
        Opt["AutoPilotOptions, LiveOptions"]
    end
    subgraph LiveNS["Live: real-time transport"]
        SSE["SseStream"]
        HUB["GameEventHub"]
        PGL["PgNotificationListener"]
    end
    subgraph Data["Data: persistence"]
        CTX["BingoDbContext"]
        ENT["Entities"]
        MIG["Migrations"]
    end
    BC --> GS
    VC --> GS
    BC --> SSE
    VC --> SSE
    SSE --> HUB
    PGL --> HUB
    GS --> BP
    GS --> APS
    GS --> GSF
    GS --> VPr
    GS --> CTX
    CTX --> ENT
    GS -.->|"SsePresence enum"| SSE
    SSE -.->|"GameSnapshot record"| GSF
```

| Component | Responsibility (single reason to change) | Cohesion | Notes |
|---|---|---|---|
| `BallPicker` | Choose the next ball, balanced across letters | **Functional**, pure static | Takes a `Random` so tests are deterministic |
| `AutoPilotSchedule` | When the next automatic draw is due, and is a given tick still due | **Functional**, pure static | Holds the idempotency rule for multiple tabs |
| `GameSnapshotFactory` | Map entities to the client-facing snapshot | **Functional**, pure | One shape for REST and SSE |
| `ViewerPresence` | Define "watching" (2 heartbeats) | **Functional**, pure | |
| `GameStore` | All reads and writes of game state, transactions, NOTIFY | **Communicational** (everything that touches the game rows) | The one place that knows about locking and notify ordering |
| `SseStream` | SSE framing, heartbeat loop, presence callbacks | **Functional** | Knows nothing about EF. Gets `load` and `presence` as delegates |
| `GameEventHub` | In-process pub/sub keyed by game id, with coalescing | **Functional** | Has no Postgres dependency, so it is unit testable |
| `PgNotificationListener` | Bridge Postgres NOTIFY into the hub, reconnect | **Functional** | One `BackgroundService` per instance |
| `BingoController` / `ViewerController` | HTTP contract, split by **trust boundary** (dealer vs public) | **Logical**, grouped by audience | The split matches the ngrok auth policy |
| `BingoDbContext` | Table and column mapping, indexes | **Functional** | |

**Design pattern:** a *functional core with an imperative shell*. The rules (`BallPicker`, `AutoPilotSchedule`,
`GameSnapshotFactory`, `ViewerPresence`) are pure and mutation-tested. `GameStore` and the `Live` classes handle the
I/O. The SSE classes are built from delegates (`load`, `presence`), so the transport is reused unchanged by the
dealer and viewer endpoints.

**Coupling notes:**
* There is a small two-way namespace dependency: `Games.GameStore` uses `Live.SsePresence`, and `Live.SseStream`
  uses `Games.GameSnapshot`. It is harmless today. Moving `SsePresence` into `Games` would make the dependency
  point one way (Live depends on Games).
* `WeatherForecast.cs` is left over from the project template and is excluded from coverage.

### 5.2 Frontend modules

```mermaid
flowchart LR
    subgraph Pages
        IDX["index.html<br/>dealer page script"]
        WCH["watch.html<br/>viewer page script"]
    end
    subgraph Shared["Shared UMD modules (window.* or module.exports)"]
        BRD["board.js<br/>render board and track"]
        LIV["live.js<br/>URL params, countdown,<br/>clock offset, status"]
        API["api.js<br/>API base URL"]
        CFG["config.js<br/>BINGO_API_BASE"]
    end
    AP["autopilot.js<br/>dealer-only scheduler"]
    QR["vendor/qrcode.js"]
    IDX --> BRD
    IDX --> LIV
    IDX --> API
    IDX --> CFG
    IDX --> AP
    IDX --> QR
    WCH --> BRD
    WCH --> LIV
    WCH --> API
    WCH --> CFG
```

The shared modules are pure functions written as UMD wrappers, so the same file runs in the browser and in Node
unit tests (with c8 coverage and Stryker mutation testing) without a bundler. `autopilot.js` receives its timers
and clock as arguments (`setTimer`, `now`), so it can be tested deterministically. The page scripts inside the
HTML files hold the DOM wiring and are covered by Playwright.

---

## 6. Database entities

```mermaid
erDiagram
    GAMES ||--o{ DRAWS : "has called"
    GAMES ||--o{ VIEWERS : "is watched by"

    GAMES {
        uuid id PK "GameKey, dealer secret"
        uuid join_code UK "public, encoded in QR"
        int round "plus 1 on every reset"
        timestamptz auto_pilot_next_draw_at "NULL means auto pilot off"
        timestamptz created_at
        timestamptz updated_at
    }
    DRAWS {
        uuid game_id PK, FK "ON DELETE CASCADE"
        int seq PK "0-based call order"
        text ball "e.g. N42, unique per game"
    }
    VIEWERS {
        uuid id PK "ViewerId, in the viewer URL"
        uuid game_id "no FK constraint"
        timestamptz created_at
        timestamptz last_seen_at "NULL when disconnected"
    }
```

| Table | Keys and indexes | Purpose of each index |
|---|---|---|
| `games` | PK `id`; unique `ix_games_join_code` | Join lookup by public code |
| `draws` | PK `(game_id, seq)`; unique `ix_draws_game_id_ball` | Ordered history scan. Unique ball is a **backstop** against duplicate draws |
| `viewers` | PK `id`; `ix_viewers_game_id_last_seen_at` | `COUNT(*) WHERE game_id=? AND last_seen_at > ?` for the viewer count |

**Lifecycle:**
* A `games` row is created lazily with `INSERT ... ON CONFLICT (id) DO NOTHING` on the first draw, state call or
  auto pilot toggle. `/GetGameKey` writes nothing.
* There are at most 75 `draws` rows per game. A reset deletes them.
* A `viewers` row is created per `POST /viewers` (per QR scan). A refresh with `?v=` reuses it.
* The application never deletes `games` or `viewers` rows (see [risks](#9-known-risks-and-follow-ups)).
* There is no `FOREIGN KEY` on `viewers.game_id` (`BingoDbContext` does not configure one). Integrity rests on
  `JoinAsync` looking the game up first.

---

## 7. Architectural decisions

Each entry follows the usual ADR layout: context, decision, consequences.

### ADR-01: Server-Sent Events for live updates

* **Context:** viewers only need to receive data, and the dealer page sends its commands as ordinary HTTP requests.
* **Decision:** use SSE (`text/event-stream`), not WebSockets, SignalR or polling.
* **Consequences:** + Plain HTTP that passes through nginx and ngrok with three proxy settings. + Built-in browser
  reconnect. + No client library. − Server to client only, which is all that is needed. − HTTP/1.1 limits a
  browser to 6 connections per origin, which only matters for a dealer with many tabs on plain-HTTP LAN.
  Through ngrok (HTTP/2) it does not apply.

### ADR-02: Every event is a full snapshot

* **Decision:** each `state` event carries the whole game (at most 75 balls, about 1.5 KB). There are no deltas
  and no event ids.
* **Consequences:** + Reconnect, reset and missed events all need no special code. The latest snapshot is the
  truth. + Coalescing is safe (ADR-05). − More bytes than deltas, which is irrelevant at this size.

### ADR-03: Postgres LISTEN/NOTIFY for fan-out across instances

* **Context:** state moved from `IMemoryCache` into Postgres, and more than one API instance must work.
* **Decision:** writers issue `pg_notify('game_events', gameId)` inside the write transaction, before `COMMIT`.
  Presence writes, which use no transaction, issue it right after their `UPDATE`. Each instance runs one `LISTEN`
  connection that feeds an in-process hub.
* **Consequences:** + No Redis or broker to run. + Notifications are delivered only after the commit, so they are
  never ahead of the data. − NOTIFY takes a global lock during commit, which limits very high write rates (far above
  this app's needs). − Delivery happens at most once while connected, hence `PublishAll()` on reconnect.

### ADR-04: The notification carries only the game id, and subscribers re-read the DB

* **Consequences:** + A single source of truth. + Payloads stay tiny. + The same `load` delegate serves the
  dealer (with `joinCode`) and viewers (without it). − Each change costs one snapshot query set per connected
  stream (see section 8).

### ADR-05: A one-slot `DropOldest` channel per subscriber

* **Consequences:** + Bursts collapse into a single reload. + A slow or stalled client cannot grow server memory.
  − A stream never sees intermediate states, which is acceptable because of ADR-02.

### ADR-06: Serialize writes with `SELECT ... FOR UPDATE` on the game row

* **Context:** the old code read, picked and wrote with nothing stopping concurrent requests, so a ball could be
  duplicated or lost.
* **Decision:** every write runs in one transaction that locks the game row. The unique `(game_id, ball)` index
  backs this up.
* **Consequences:** + Correct across instances. − Writes to the *same* game run one at a time, which is fine
  because a person draws about once every few seconds.

### ADR-07: Auto pilot runs in the dealer's browser, with a `due` idempotency token

* **Decision:** the server stores `auto_pilot_next_draw_at`, and the dealer page sets a timer and calls
  `/Get?due=<that time>`. The server draws only if `due` still equals the scheduled time.
* **Consequences:** + No server-side scheduler or background job, and no leader election across instances.
  + Two dealer tabs draw one ball per tick. − If every dealer tab closes or sleeps, auto pilot stalls. Viewers see
  "Waiting for dealer…" after 5 s overdue.

### ADR-08: Three identities with different trust levels

| Identity | Who holds it | Can do |
|---|---|---|
| `GameKey` (`games.id`) | Dealer only, in `?game=` | Everything |
| `JoinCode` | Anyone who sees the QR | Create a viewer |
| `ViewerId` | One viewer, in `?v=` | Read that game's state and stream |

* **Consequences:** + A leaked viewer link cannot control the game. + Viewers are counted individually. − There
  are no accounts: the GameKey is a bearer secret, so anyone with the dealer URL is the dealer.

### ADR-09: Presence from SSE heartbeats

* **Decision:** connect and disconnect update `last_seen_at` and send a NOTIFY. Each heartbeat updates
  `last_seen_at` only. "Watching" means seen within 2 heartbeats (30 s).
* **Consequences:** + The count is correct across instances and recovers from crashed instances within 30 s.
  − Every connect or disconnect makes every stream of that game reload (see 8.3).

### ADR-10: A fresh DI scope for each snapshot load

* **Context:** an SSE request lives for hours, but a `DbContext` is meant to be short-lived and is not thread-safe.
* **Decision:** `load` and `presence` each create a new scope and a new `GameStore`.
* **Consequences:** + No long-lived change tracker and no stale cache. − A small allocation per event.

### ADR-11: The edge: nginx single origin, ngrok basic auth, LAN-only CORS

* nginx serves the UI and proxies `/api`, so Docker deployments need no CORS.
* ngrok requires basic auth on everything except the viewer files and `^/api/watch/<guid>/(state|events)$` plus
  `/api/viewers`. The regex is anchored because nginx normalizes `..` *after* ngrok checks the raw path.
  `test:docker` checks that `/api/watch/..%2fGetGameKey` is rejected with 401.
* For direct LAN development, `LanCorsPolicy` allows only loopback or private-network origins on port 8080.

### ADR-12: Vanilla JS without a build step, as UMD modules

* **Consequences:** + Nothing to compile. nginx serves the files as they are. + The same files are unit-tested
  in Node. − No type checking and no module bundling, which is acceptable for about 300 lines of shared logic.

### ADR-13: Migrations run on API startup

* **Consequences:** + Zero-step deploys for one instance. − With several replicas, migrations must run as a
  separate step (documented in the README and in `compose.yaml`).

### ADR-14: Legacy `/Get` contract kept

* `GET /Get` *draws a ball* (a GET with side effects). It returns the old `ResponseDto`, including
  `OrderedDrawHistory` and `OrderedBingo`, and the string `"Game Over!"` with HTTP 200. These were kept so existing
  callers keep working. A future version could add `POST /draws` and move to it.

---

## 8. Performance estimates

> These are **back-of-the-envelope estimates** from reading the code, not measurements. They assume one API
> instance on a modern 4–8 core machine, Postgres on the same host or LAN, and default settings (Npgsql
> `Max Pool Size = 100`, Postgres `max_connections = 100`, nginx `worker_connections = 1024`). Load-test before
> relying on them.

### 8.1 Cost per operation

| Operation | DB work | Estimated latency (server side) |
|---|---|---|
| Draw (`/Get`) | 1 transaction: insert-if-missing, lock, read draws, insert, update, notify, commit (about 6 statements) | 2–6 ms |
| Snapshot load, viewer stream | 3 queries (viewer-to-game, draws, viewer count) | 0.5–2 ms |
| Snapshot load, dealer stream | 4 queries (adds insert-if-missing) | 0.7–2.5 ms |
| Heartbeat (viewer) | 1 `UPDATE viewers` | < 1 ms |
| Connect or disconnect (viewer) | `UPDATE` + lookup + `NOTIFY` | 1–2 ms, **plus a reload of every stream in the game** |
| Snapshot size on the wire | about 0.3 KB empty, up to about 1.5 KB at 75 balls | |

### 8.2 Fan-out for one draw to N viewers

```mermaid
flowchart LR
    D["1 draw"] --> N["1 NOTIFY"] --> L["1 listener"] --> H["Hub signals N+1 streams"]
    H --> Q["(N+1) x 3-4 queries<br/>at most about 99 in parallel (pool limit)"]
    Q --> W["(N+1) frames x 1.5 KB"]
```

| Viewers in one game | Queries per draw | DB time per draw (≈1 ms per load, at most 99 in parallel) | Draw-to-screen latency (LAN) | Bandwidth per draw |
|---|---|---|---|---|
| 10 | about 35 | < 5 ms | about 10–30 ms | 15 KB |
| 100 | about 300 | about 5–10 ms | about 20–50 ms | 150 KB |
| 500 | about 1,500 | about 15–40 ms | about 50–150 ms | 750 KB |
| 1,000 | about 3,000 | about 30–80 ms | about 100–300 ms | 1.5 MB |

Over ngrok, add the tunnel round trip (often 50–150 ms). With auto pilot at a 10 s interval, even 1,000 viewers
average only about 300 queries/s and 150 KB/s, so **draws are not the bottleneck.**

### 8.3 Join storms are the real ceiling

Every viewer connect and disconnect sends a NOTIFY that makes **all** streams of that game reload (ADR-09).
Coalescing (ADR-05) only merges signals that arrive while a stream is busy, so when joins are spread over time each
join costs about N loads, and N joins cost about N²/2 loads.

| Viewers joining over | Total snapshot loads | Average queries/s |
|---|---|---|
| 100 in 60 s | about 5,000 | about 250 |
| 300 in 60 s | about 45,000 | about 2,300 |
| 1,000 in 120 s | about 500,000 | about 12,500 (heavy: Postgres CPU-bound) |

Heartbeats add N/15 small `UPDATE`s per second (67/s at 1,000 viewers), which is negligible.

### 8.4 Connection limits

| Limit | Default | Effect |
|---|---|---|
| Kestrel concurrent connections | unlimited | Each idle SSE stream costs only a socket and a few KB of state. Thousands per instance are fine |
| nginx `worker_connections` | 1024 per worker, `worker_processes auto` | Each proxied stream uses 2 connections, so about 512 streams per CPU core |
| Npgsql pool | 100 per instance | Bounds parallel snapshot loads. Extra loads queue (15 s timeout) |
| Postgres `max_connections` | 100 | **1 listener + up to 100 pooled per instance can exceed this** in a burst. See risk R1 |
| Browser over HTTP/1.1 | 6 per origin | A dealer with 6 or more tabs on plain `http://` LAN stalls. Not an issue over HTTPS/HTTP/2 |

### 8.5 Summary estimate

| Scenario | Estimated comfortable capacity (one instance, defaults) |
|---|---|
| Concurrent games | Hundreds (each idle game costs nothing but its open streams) |
| Viewers in **one** game, steady state | about 500–1,000 (bounded by nginx and pool queuing) |
| Viewers in one game **arriving together** | about 200–300 before join-storm query load dominates |
| Total open SSE streams per host | about 2,000–4,000 (nginx-bound on 4–8 cores) |
| Draw rate per game | hundreds per second in theory (row lock). Humans draw at 0.1–1 per second |

Typical use (a room or a stream of 5–100 players) is one to two orders of magnitude below these limits.

---

## 9. Known risks and follow-ups

| # | Risk | Impact | Suggested mitigation |
|---|---|---|---|
| R1 | The Npgsql pool (100) plus the listener can exceed Postgres `max_connections` (100) during a fan-out burst of about 100 or more streams, worse with replicas | A snapshot load fails with "too many clients". That stream ends with an error and the browser reconnects | Set `Maximum Pool Size` (e.g. 40) in the connection string, raise `max_connections`, or put PgBouncer in front |
| R2 | Join and leave storms reload every stream (O(N²)) | DB CPU spike when a large crowd scans at once | Debounce presence NOTIFYs per game, or send viewer-count changes only to the dealer stream |
| R3 | `games` and `viewers` rows are never deleted | Slow table growth | A periodic cleanup of games idle for more than X days |
| R4 | No FK on `viewers.game_id` | Orphans are possible if games are ever deleted | Add the FK with `ON DELETE CASCADE` in a migration |
| R5 | Auto pilot depends on a dealer tab being open | The game stalls if the tab sleeps | Accepted (ADR-07). The UI shows "Waiting for dealer…" |
| R6 | The GameKey is a bearer secret in the URL | Anyone with the dealer link can control the game | Accepted for the scope. Basic auth guards the dealer page over ngrok |
| R7 | `GET /Get` has side effects | Prefetchers or crawlers could draw a ball | Add `POST` and deprecate the `GET` route |
