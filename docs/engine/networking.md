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

Avoids JSON overhead on per-tick replication. `BinarySyncStream` encodes `SyncEntityState` records (`NetId`, optional `X`, `Y`, `Z`, `Yaw`, `Pitch`, `Flags`, `Vx`/`Vy`/`Vz`, controller-defined `Height`/`EyeHeight`, and an `AckSequence` + monotonic `ServerStep` pair) using a per-entity 16-bit change mask (`FullFieldMask = 0x03FF`, `FrameVersion = 5`, `MaxFrameBytes = 256 KiB`). Velocity components are transmitted together as 32-bit floats; collider dimensions travel as verbatim floats so custom scripted controllers never have to assume standing/crouching values; the ack pair identifies the last processed input and the authoritative movement step the state was sampled at.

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
                                                     └─ return WorldJoinResponse (seed, biomes, height, spawn, movement tick, flight permission...)
  │
  ▼ WorldSession.Create(..., remoteJoin, remoteTransport, remoteClient)
  ├─ disable local chunk persistence loader/saver & local Save.* mutations
  ├─ warmup local octree chunks around remoteJoin spawn
  └─ per-frame loop:
       ClientSession.Pump() (disconnect → return cleanly to Main Menu)
       fixed-step prediction: SendCommand(sequence, input, fixed dt) ─▶ input queue
       reconcile (ack + server step) ◀─────────────── BinarySyncStream delta + periodic 1s full sync
       restore authoritative state + controller snapshot, replay unacknowledged inputs
       RemotePlayerRenderer.SyncFromSession/Draw3D/DrawNametags2D
```

### Authoritative movement clock

Movement is not driven by packet arrival. Each server `Tick(dt)` accumulates elapsed
time and drains it in fixed `[runtime] movement_tick_hz` steps (default 60, bounded per
tick to avoid catch-up spirals), independently of `--tickrate`. Every step runs the
session's Lua controller; gravity, collision, fluids and controller timers advance even
when no fresh command is queued. A step consumes at most one queued command and otherwise
continues the last held input (neutral input once stale). The client predicts on the same
step dt and reconciles against the latest authoritative state plus the last processed
input sequence, replaying pending inputs through the same controller.
The join response includes authoritative movement settings, applied before the remote
controller initializes; missing or invalid tuning rejects the join. Protocol v5 also negotiates
native fallback when no controller can be loaded. Otherwise the client verifies the controller
source hash and compiles that same captured source. Both peers initialize from the same spawn
transform before the client applies the server's post-initialization transform. Velocity and
controller-defined collider dimensions are sent as full 32-bit floats.
The default UDP connection key is `LunarRay:v4`; a custom key must match on both ends,
and protocol versions are still checked during the join handshake.

### Key classes

- **`PlayerIdentity` & `IPlayerIdentityProvider`** (`core/Networking/PlayerIdentity.cs`): Generates and persists client ECDSA P-256 keypairs (`<data_dir>/player_identity.key`), derives canonical full SHA-256 `uid_<64hex>` IDs (`ShortPlayerId` for UI display) from public keys, and signs/verifies join challenges cleanly via `KeypairIdentityProvider`.
- **`INetTransport.IncomingPeerFilter`** (`core/Networking/INetTransport.cs`, `NetEnvelopeCodec.cs`): Enforces central pre-dispatch authentication filtering across both `LiteNetTransport` and `LoopbackPeer` so unauthenticated peers cannot invoke `Net.Expose` RPCs, `Net.Channel` handlers, or `BinarySyncStream` listeners.
- **`ServerWorldHost`** (`core/Networking/ServerWorldHost.cs`): Wraps headless `GameSceneTree` (`GameScenePreset.HeadlessServer`), `OctreeChunkStreamer` (multi-player focus union via `SetFocusPositions`), `EntityManager`, `IONetworkManager`, `SandboxManager`, `PlayerDataStore`, and `WorldPersistenceService`. Handles signed join, loads each session's trusted `[controls].player_script` into an isolated namespace, runs the fixed-rate movement clock (with an explicit logged fallback controller if the script cannot load), disconnect cleanup, runs `Scripts/Server/main.lua` if present, and persists per-player state (`player:uid_<64hex>`).
- **`MultiplayerClientSession`** (`core/Networking/MultiplayerClientSession.cs`): Manages `"player_joined"` / `"player_left"` roster state (`PlayerNames`), `BinarySyncStream` state merging (`PlayerStates`, including velocity, movement flags, ack and server step), challenge-response `JoinAsync(...)`, `SendInput`/`SendCommand`, and `Pump()`.
- **`LocalPlayerPrediction`** (`core/Networking/LocalPlayerPrediction.cs`): Fixed-step client prediction that records inputs plus controller-state snapshots, restores authoritative movement state, and replays unacknowledged inputs after reconciliation. Presentation interpolation is separate from simulation.
- **`RemotePlayerRenderer`** (`core/Rendering/RemotePlayerRenderer.cs`): Maintains interpolated `RemotePlayerAvatarState` records keyed by `NetId`, advances walk-cycle phase (`WalkPhase`), snaps across teleports (>8 units), draws articulated blocky humanoid limbs/torso/head inside `BeginMode3D`, and renders distance-culled 2D overhead nametags after `EndMode3D`.
- **`Program.cs` client loading state machine**: Loads `<data_dir>/player_identity.key`, transitions `Menu -> Loading` (`connecting` → `joining` → `loading_world` → `scripts` → `streaming`) asynchronously while keeping the UI responsive, then transfers `LiteNetTransport` and `MultiplayerClientSession` ownership into `WorldSession` (`IsRemoteClient = true`).

---

## Automated tests

Tracked CI coverage lives in `LunarRay.Editor.Tests/ServerMovementAuthorityTests.cs`: hop-chain
momentum, diagonal air-strafe, configured movement settings, per-player controller isolation,
held-vs-edge input, replacement controllers, binary sync fields, replay momentum, simulation
advancing without fresh commands, and client/server step equivalence.

The retired legacy suite is not part of the repo or CI: the tracked
`LunarRay.Tests/` directory is empty (build residue only), and the historic test
files live in the gitignored `.local/LunarRay.Tests/` folder, which is not in
`LunarRay.sln`. Where those local files exist, they contain networking scenarios
such as `ServerWorldHostTests.cs` and `NetworkingAndRpcTests.cs` covering:

- Keypair persistence across reloads and challenge verification (`PlayerIdentity`), plus rejection of forged signatures, missing challenges, and duplicate active keys.
- Two-client loopback join, server-clock-bounded movement, periodic full snapshots, multi-player distant chunk retention, disconnect save, and reconnect position restoration by keypair `PlayerId`.
- Real UDP (`LiteNetTransport`) handshake, oversized sequenced fragmentation safety, and initial player sync frame delivery.
- Live `"player_joined"` broadcast, late-joiner roster backfill, and `"player_left"` pruning (`PlayerNames` + `PlayerStates`).
- `RemotePlayerRenderer.SyncFromSession` interpolation, walk-phase advance, >8-unit snap, and disconnect pruning.
- `MainMenu/init.lua` Multiplayer UI layout/bounds and `Game.ConnectServer` invocation.
