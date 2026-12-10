---
title: Networking & dedicated server
description: Two-binary architecture, INetTransport/LiteNetLib UDP framing, NetChannelBus, BinarySyncStream, and NetExposeRuntime.
---

# Networking & dedicated server

LunarRay uses a **shared-core, two-target** architecture. Dedicated servers own authoritative simulation and persistence; graphical clients apply replicated world/entity state. Both share world generation and collision implementations. Lua bindings are context-specific: server control is headless, while rendering, input and UI remain client-side.

```text
LunarRay.sln
├─ LunarRay.csproj          → graphical Raylib client + local/remote session host (Program.cs)
├─ LunarRay.Server/         → headless dedicated server binary (LunarRay.Server/Program.cs)
└─ core/Networking/         → shared transport, framing, sync, RPCs & ServerWorldHost
```

---

## Transport & framing (`core/Networking/`)

| File | Role |
|---|---|
| `INetTransport.cs` | Common async request/send/poll contract (`NetDelivery`: `ReliableOrdered`, `ReliableUnordered`, `Sequenced`, `Unreliable`) |
| `NetEnvelopeCodec.cs` | Binary envelope codec + `TransportEndpointCore` shared request/reply correlation & channel dispatch |
| `LiteNetTransport.cs` | Live UDP transport powered by LiteNetLib (4 channels mapped directly to `NetDelivery`, configurable connection key & max peers) |
| `LoopbackTransport.cs` | Deterministic in-memory multi-peer transport (`LoopbackNetwork`) for fast unit/integration tests without sockets |

Every incoming packet routes through `NetEnvelopeCodec` onto `(Channel, EventName)` with either fire-and-forget notification semantics or correlated request/response futures (`RequestAsync`).

---

## Three-layer runtime

### 1. Scoped channel bus (`NetChannelBus.cs`)

`NetChannelBus` owns `NetScope` instances that isolate subscriptions (`OnJson`, `HandleJson`) and request callbacks (`EmitJson`, `RequestJson`). Callbacks collected by transport polling are queued and marshalled onto the owning thread during `Pump()`. Disposing a `NetScope` automatically detaches listeners.

### 2. High-rate binary transform sync (`BinarySyncStream.cs`)

Avoids JSON overhead on per-tick replication. `BinarySyncStream` encodes `SyncEntityState` records (`NetId`, optional `X`, `Y`, `Z`, `Yaw`, `Pitch`, `Flags`) using a per-entity 6-bit change mask (`FullFieldMask = 0x3F`) into versioned big-endian binary frames (`FrameVersion = 1`, `MaxFrameBytes = 256 KiB`).

### 3. CryEngine-style Lua RPCs & properties (`NetExpose.cs`)

`NetExposeRuntime` wires `NetChannelBus` + `BinarySyncStream` + low-level `INetTransport` into MoonSharp under the `Net` global table:

- Validates every `ServerMethod` / `ClientMethod` invocation against its declared argument signature and checks sender authority (`_transport.IsServer`).
- Queues `POST_ATTACH` RPCs arriving before `Net.BindEntity(entityId, ...)` and flushes them in order once bound.
- Replicates declared `ServerProperties` reliably from server to clients and invokes `OnPropertyChanged(key, value)` on the bound Lua table.

---

## Host, client session, and renderer lifecycle

```text
[LunarRay client]                                  [LunarRay.Server]
PlayerIdentity.LoadOrCreate(dataDir)               LiteNetTransport.StartServer(port, key, maxPeers)
LiteNetTransport.ConnectClient(host, port, key)    IncomingPeerFilter allows only auth_challenge/join until joined
  │                                                  │
  ▼ (wait ConnectedPeers.Count > 0)                  ▼
MultiplayerClientSession.JoinAsync(playerName) ──▶ auth_challenge (issue 32B nonce)
  └─ sign nonce + send signed WorldJoinRequest ──▶ ServerWorldHost.HandleJoinRequest
                                                     ├─ IPlayerIdentityProvider.TryVerifyChallenge → uid_<64hex>
                                                     ├─ allocate NetId + PlayerNode (`player:uid_<64hex>`)
                                                     ├─ peer now passes IncomingPeerFilter for RPC/channel/sync
                                                     ├─ restore saved transform from PlayerDataStore
                                                     ├─ emit "player_joined" + SyncEntityState backfill
                                                     └─ return WorldJoinResponse (seed, biomes, height, spawn...)
  │
  ▼ WorldSession.Create(..., remoteJoin, remoteTransport, remoteClient)
  ├─ disable local chunk persistence loader/saver & local Save.* mutations
  ├─ warmup local octree chunks around remoteJoin spawn
  └─ per-frame loop:
       ClientSession.Pump() (disconnect → return cleanly to Main Menu)
       SendInput(forward, strafe, yaw, pitch, ...) ─▶ HandleInputNotification → StepPlayers(serverDt)
       reconcile Player.Position ◀───────────────── BinarySyncStream delta + periodic 1s full sync
       RemotePlayerRenderer.SyncFromSession/Draw3D/DrawNametags2D
```

### Key classes

- **`PlayerIdentity` & `IPlayerIdentityProvider`** (`core/Networking/PlayerIdentity.cs`): Generates and persists client ECDSA P-256 keypairs (`<data_dir>/player_identity.key`), derives canonical full SHA-256 `uid_<64hex>` IDs (`ShortPlayerId` for UI display) from public keys, and signs/verifies join challenges cleanly via `KeypairIdentityProvider`.
- **`INetTransport.IncomingPeerFilter`** (`core/Networking/INetTransport.cs`, `NetEnvelopeCodec.cs`): Enforces central pre-dispatch authentication filtering across both `LiteNetTransport` and `LoopbackPeer` so unauthenticated peers cannot invoke `Net.Expose` RPCs, `Net.Channel` handlers, or `BinarySyncStream` listeners.
- **`ServerWorldHost`** (`core/Networking/ServerWorldHost.cs`): Wraps headless `GameSceneTree` (`GameScenePreset.HeadlessServer`), `OctreeChunkStreamer` (multi-player focus union via `SetFocusPositions`), `EntityManager`, `IONetworkManager`, `SandboxManager`, `PlayerDataStore`, and `WorldPersistenceService`. Handles signed join, server-tick player stepping, disconnect cleanup, runs `Scripts/Server/main.lua` if present, and persists per-player state (`player:uid_<64hex>`).
- **`MultiplayerClientSession`** (`core/Networking/MultiplayerClientSession.cs`): Manages `"player_joined"` / `"player_left"` roster state (`PlayerNames`), `BinarySyncStream` transform merging (`PlayerStates`), challenge-response `JoinAsync(...)`, `SendInput(...)`, and `Pump()`.
- **`RemotePlayerRenderer`** (`core/Rendering/RemotePlayerRenderer.cs`): Maintains interpolated `RemotePlayerAvatarState` records keyed by `NetId`, advances walk-cycle phase (`WalkPhase`), snaps across teleports (>8 units), draws articulated blocky humanoid limbs/torso/head inside `BeginMode3D`, and renders distance-culled 2D overhead nametags after `EndMode3D`.
- **`Program.cs` client loading state machine**: Loads `<data_dir>/player_identity.key`, transitions `Menu -> Loading` (`connecting` → `joining` → `loading_world` → `scripts` → `streaming`) asynchronously while keeping the UI responsive, then transfers `LiteNetTransport` and `MultiplayerClientSession` ownership into `WorldSession` (`IsRemoteClient = true`).

---

## Automated tests

The legacy `LunarRay.Tests` project (not registered in `LunarRay.sln`) contains networking
scenarios such as `ServerWorldHostTests.cs` and `NetworkingAndRpcTests.cs`; they are not part
of CI while that suite is retired. They cover:

- Keypair persistence across reloads and challenge verification (`PlayerIdentity`), plus rejection of forged signatures, missing challenges, and duplicate active keys.
- Two-client loopback join, server-clock-bounded movement, periodic full snapshots, multi-player distant chunk retention, disconnect save, and reconnect position restoration by keypair `PlayerId`.
- Real UDP (`LiteNetTransport`) handshake, oversized sequenced fragmentation safety, and initial player sync frame delivery.
- Live `"player_joined"` broadcast, late-joiner roster backfill, and `"player_left"` pruning (`PlayerNames` + `PlayerStates`).
- `RemotePlayerRenderer.SyncFromSession` interpolation, walk-phase advance, >8-unit snap, and disconnect pruning.
- `MainMenu.lua` Multiplayer UI layout/bounds and `Game.ConnectServer` invocation.
