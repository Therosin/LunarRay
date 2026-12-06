---
title: Networking & dedicated server
description: Two-binary architecture, INetTransport/LiteNetLib UDP framing, NetChannelBus, BinarySyncStream, and NetExposeRuntime.
---

# Networking & dedicated server

LunarRay uses a **shared-core, two-target** architecture so dedicated servers and graphical clients execute identical world generation, octree collision, entity logic, persistence, and Lua APIs:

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
LiteNetTransport.ConnectClient(host, port, key)    LiteNetTransport.StartServer(port, key, maxPeers)
  │                                                  │
  ▼ (wait ConnectedPeers.Count > 0)                  ▼
MultiplayerClientSession.JoinAsync(playerName) ───▶ ServerWorldHost.HandleJoinRequest
                                                     ├─ allocate NetId + PlayerNode
                                                     ├─ restore saved transform from PlayerDataStore
                                                     ├─ emit "player_joined" + SyncEntityState backfill
                                                     └─ return WorldJoinResponse (seed, height, spawn...)
  │
  ▼ WorldSession.Create(..., remoteJoin, remoteTransport, remoteClient)
  ├─ skip local NewGame/LoadWorld & autosave
  ├─ warmup local octree chunks around remoteJoin spawn
  └─ per-frame loop:
       ClientSession.Pump()
       SendInput(forward, strafe, yaw, pitch, ...) ─▶ ServerWorldHost.HandleInputNotification
       reconcile Player.Position ◀───────────────── BinarySyncStream delta broadcast
       RemotePlayerRenderer.SyncFromSession/Draw3D/DrawNametags2D
```

### Key classes

- **`ServerWorldHost`** (`core/Networking/ServerWorldHost.cs`): Wraps headless `GameSceneTree` (`GameScenePreset.HeadlessServer`), `OctreeChunkStreamer` (round-robin focus across connected peers), `EntityManager`, `IONetworkManager`, `SandboxManager`, `PlayerDataStore`, and `WorldPersistenceService`. Handles join/input/disconnect, runs `Scripts/Server/main.lua` if present, and persists per-player state (`player:<displayName>`).
- **`MultiplayerClientSession`** (`core/Networking/MultiplayerClientSession.cs`): Manages `"player_joined"` / `"player_left"` roster state (`PlayerNames`), `BinarySyncStream` transform merging (`PlayerStates`), `JoinAsync(...)`, `SendInput(...)`, and `Pump()`.
- **`RemotePlayerRenderer`** (`core/Rendering/RemotePlayerRenderer.cs`): Maintains interpolated `RemotePlayerAvatarState` records keyed by `NetId`, advances walk-cycle phase (`WalkPhase`), snaps across teleports (>8 units), draws articulated blocky humanoid limbs/torso/head inside `BeginMode3D`, and renders distance-culled 2D overhead nametags after `EndMode3D`.
- **`Program.cs` client loading state machine**: Transitions `Menu -> Loading` (`connecting` → `joining` → `loading_world` → `scripts` → `streaming`) asynchronously while keeping the UI responsive, then transfers `LiteNetTransport` and `MultiplayerClientSession` ownership into `WorldSession` (`IsRemoteClient = true`).

---

## Automated tests

`LunarRay.Tests/ServerWorldHostTests.cs` verifies:

- Two-client loopback join, authoritative movement, disconnect save, and reconnect position restoration.
- Real UDP (`LiteNetTransport`) handshake and initial player sync frame delivery.
- Live `"player_joined"` broadcast, late-joiner roster backfill, and `"player_left"` pruning (`PlayerNames` + `PlayerStates`).
- `RemotePlayerRenderer.SyncFromSession` interpolation, walk-phase advance, >8-unit snap, and disconnect pruning.
- `MainMenu.lua` Multiplayer UI layout/bounds and `Game.ConnectServer` invocation.
