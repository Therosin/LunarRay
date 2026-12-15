---
title: Networking & RPCs
description: Server-authoritative Lua RPCs with Net.Expose, scoped Net.Channel messaging, server hooks, and connecting clients.
---

# Networking & RPCs

LunarRay provides a server-authoritative networking API under `Net` inspired by CryEngine's `Net.Expose`, layered alongside scoped JSON channels (`Net.Channel`) and multiplayer lifecycle helpers on `Game`.

- **Authority lives on the server.** Clients send input and invoke `ServerMethods`; the server validates actions, mutates state, replicates `ServerProperties`, and triggers `ClientMethods`.
- **Host compatibility.** `NetExposeRuntime` supports standalone/loopback server transports as well as UDP. `Server.*` belongs to `ServerWorldHost`; the graphical singleplayer path currently retains its local-world bindings and does not run the dedicated server entry package.

---

## Environment & peer helpers (`Net.*`)

| Call | Returns | Notes |
|---|---|---|
| `Net.IsServer()` | `bool` | `true` when running as authoritative server or local host |
| `Net.IsClient()` | `bool` | `true` when connected as a remote client |
| `Net.IsDedicated()` | `bool` | `true` inside the headless `LunarRay.Server` process |
| `Net.GetLocalActorId()` | `string\|nil` | Client only. Authenticated actor ID after joining the world. |
| `Net.GetLocalPeerId()` | `int` | Peer ID assigned to this process (`1` on the server) |
| `Net.GetServerPeerId()` | `int` | Authoritative server peer ID (`1`) |
| `Net.GetConnectedPeers()` | `int[]` | Array of currently connected peer IDs |
| `Net.GetSender()` | `int` | Sender peer ID inside an active `ServerMethod` / `ClientMethod` RPC handler (`0` outside dispatch) |

---

## Constants (`Net.*` & Lua globals)

For concise CryEngine-style `Net.Expose` declarations, these constants are exposed **both** on `Net` and directly as Lua globals:

| Category | Constants |
|---|---|
| **Delivery guarantees** | `RELIABLE_ORDERED`, `RELIABLE_UNORDERED`, `SEQUENCED`, `UNRELIABLE` |
| **Attach timing** | `PRE_ATTACH`, `POST_ATTACH` |
| **Typed arguments & properties** | `BOOL`, `INT`, `FLOAT`, `STRING`, `VEC3`, `ENTITYID`, `JSON` |

`VEC3` encodes `{ x, y, z }` (or `[1], [2], [3]`) cleanly across the wire and delivers a table containing both `x, y, z` and `1, 2, 3`.

---

## CryEngine-style entity RPCs (`Net.Expose` & `Net.BindEntity`)

Register a class schema once with `Net.Expose`, then bind live instances with `Net.BindEntity(entityId, instance, classOrName)`:

```lua
local ActionDoor = {
    ClassName = "ActionDoor",
    isOpen = false,
}

Net.Expose({
    Class = ActionDoor,
    ServerMethods = {
        OnClActionPerformed = { RELIABLE_ORDERED, POST_ATTACH, ENTITYID, ENTITYID, STRING },
    },
    ClientMethods = {
        OnSvDoorToggled = { RELIABLE_ORDERED, POST_ATTACH, BOOL },
    },
    ServerProperties = {
        isOpen = BOOL,
    },
})

-- Runs on the server when a client calls door.server:OnClActionPerformed(...)
function ActionDoor:OnClActionPerformed(actorId, targetId, actionName)
    if not Net.IsServer() then return end

    local senderPeer = Net.GetSender()
    local nextOpen = not self.isOpen
    self.isOpen = nextOpen

    -- Replicate ServerProperty to clients and notify everyone
    Net.SetProperty(self.__netEntityId, "isOpen", nextOpen)
    self.allClients:OnSvDoorToggled(nextOpen)
    print("Peer", senderPeer, actorId, actionName, targetId, "->", tostring(nextOpen))
end

-- Runs on clients when the server calls allClients / otherClients / onClient
function ActionDoor:OnSvDoorToggled(opened)
    self.isOpen = opened
end

-- Optional callback fired on clients whenever a ServerProperty updates
function ActionDoor:OnPropertyChanged(key, value)
    print("Door property synced:", key, value)
end
```

### Binding an entity instance

```lua
local door = setmetatable({}, { __index = ActionDoor })
Net.BindEntity("door_01", door, ActionDoor) -- classOrName can be class table or class name string

-- Client -> Server RPC:
door.server:OnClActionPerformed("player:Alice", "door_01", "toggle")

-- Server -> Clients RPC routing proxies:
door.allClients:OnSvDoorToggled(true)        -- broadcast to all connected clients
door.otherClients(excludePeerId):OnSvDoorToggled(true) -- all clients except excludePeerId
door.onClient(targetPeerId):OnSvDoorToggled(true)      -- single target client peer

-- Teardown:
Net.UnbindEntity("door_01")
```

::: tip Validation & attach ordering
- Calling `.allClients`, `.otherClients`, `.onClient`, `Net.SetProperty`, or `Net.SyncProperties` from a client raises an authority violation error.
- RPC arguments are strictly validated against the declared signature count and types.
- `POST_ATTACH` RPCs targeting an `entityId` that has not yet been bound are queued and flushed automatically when `Net.BindEntity(entityId, ...)` runs.
:::

### Replicated server properties

| Call | Scope | Notes |
|---|---|---|
| `Net.SetProperty(entityId, key, value)` | Server only | Updates server state, syncs reliably to all peers, and triggers `OnPropertyChanged(key, value)` on clients |
| `Net.GetProperty(entityId, key)` | Server & Client | Reads the current replicated property value for `entityId` |
| `Net.SyncProperties(entityId, targetPeerId?)` | Server only | Pushes all declared `ServerProperties` to `targetPeerId` or all peers when omitted |

---

## Scoped channels (`Net.Channel`)

For custom chat, lobby state, chunk/UI events, or request-response RPCs outside entities, open a named channel:

```lua
local chat = Net.Channel("lobby_chat", "chat_module")

-- Fire-and-forget JSON notifications:
local subId = chat:On("say", function(senderPeerId, jsonPayload)
    print(("Peer %d: %s"):format(senderPeerId, jsonPayload))
end)

chat:Emit(Net.GetServerPeerId(), "say", '{"text":"hello world"}')

-- Request / Response RPC:
chat:Handle("ping", function(senderPeerId, jsonPayload)
    return '{"pong":true}'
end)

chat:Request(Net.GetServerPeerId(), "ping", "{}", function(err, responseJson)
    if err then
        LogWarning("Ping failed: " .. tostring(err))
    else
        print("Reply:", responseJson)
    end
end, 5000)

chat:Off(subId)
```

---

## Connecting from Lua & server lifecycle hooks

### Client connection (`Game.ConnectServer`)

From the client menu or a Lua script, initiate a UDP connection and world join handshake with `Game.ConnectServer`:

```lua
Game.ConnectServer({
    host = "127.0.0.1",
    port = 27015,
    player_name = "Alice",
    key = "LunarRay:v4", -- optional; must match server --key
})
```

During remote play, `Game.GetLoadProgress()` reports `"connecting"` and `"joining"` stages prior to `"loading_world"` and terrain streaming. `Game.SaveWorld()` returns `false` on remote clients because persistence stays authoritative on the server.

### Dedicated-server bootstrap (`Scripts/Server/main.lua`)

If `package/Scripts/Server/main.lua` exists when `LunarRay.Server` boots a world, it runs
in the server Lua VM (non-UI namespaces only). The bundled file is the canonical bootstrap:
it clears its own previous handlers, then subscribes with `Server.On` and initialises the
same `Core.*` modules singleplayer uses, so authority and gameplay share one implementation:

```lua
-- Scripts/Server/main.lua (condensed from the bundled file)
local Session = require("Core.Session")
local Stats = require("Core.Stats")
local Inventory = require("Core.Inventory")
local Fieldwork = require("Core.Fieldwork")

Server.ClearOwner("server_main")

Server.On("world.ready", function(event)
    Session.Init()
    Stats.Init()
    Inventory.Init({ starterGear = false })
    print("Lua server ready: " .. tostring(event.worldId))
end, "server_main")

Server.On("player.joined", function(event)
    local actorId = event.actorId
    if actorId then
        Inventory.EnsureActor(actorId)
        Inventory.GrantStarterGear(actorId)
        Fieldwork.GrantKit(actorId)
        Stats.EnsureDefaults(actorId)
    end
    print("Joined: " .. event.player:GetName() .. " (" .. tostring(actorId) .. ")")
end, "server_main")

Server.On("shutdown", function(event)
    local shutdowns = { Inventory.Shutdown, Stats.Shutdown, Session.Shutdown }
    for i = 1, #shutdowns do
        if type(shutdowns[i]) == "function" then pcall(shutdowns[i]) end
    end
    print("Lua server stopping: " .. tostring(event.worldId))
end, "server_main")
```

The legacy globals `OnServerWorldReady(worldId)`, `OnPlayerJoined(peerId, actorId, netId)`
and `OnPlayerLeft(peerId, actorId, netId)` are still invoked by the host for compatibility,
but new server code should use `Server.On` (see [Server event subscriptions](#server-event-subscriptions)).

Next: [Multiplayer & dedicated server guide](/guide/multiplayer) · [Networking architecture](/engine/networking).

## Server event subscriptions

Server scripts can register multiple independent handlers in registration order:

```lua
Server.ClearOwner("my_rules") -- remove old handlers when reloading this module
Server.On("player.connecting", function(event)
    -- Authentication has succeeded; the player has not been allocated or announced.
    if MyRules and not MyRules.Allows(event.playerId) then
        event.cancel = true
        event.reason = "This server is invite-only."
    end
end, "my_rules")

Server.On("player.spawned", function(event)
    event.player:ConfigureMovement(6, 2, 1.5, 24)
end, "my_rules")
```

`Server.On(name, fn, owner?)` returns an integer subscription ID. Remove one using
`Server.Off(id)` or all belonging to a module with `Server.ClearOwner(owner)`.
`Server.GetPlayerByPeer(Net.GetSender())` resolves an authenticated RPC sender to a player
handle (or nil outside a joined session). Channel handlers can pass their sender argument.
`Server.RegisterCommand(name, handler, owner?)` registers a trusted dedicated-server console
command. The handler receives `{command,raw,args}`; `args` is a whitespace-split array.
Built-in console commands retain precedence. These commands are not remotely invokable.
Owner cleanup removes both subscriptions and commands.
Handlers run from a registration snapshot. Notification errors are logged and remaining
handlers run; decision errors reject the operation. Decision handlers set `cancel = true`
and optionally `reason`. Existing global callbacks continue to work.

Events currently wired:

| Event | Context | Timing |
|---|---|---|
| `world.ready` | `worldId` | Server entry script has executed; initial chunks may still be cold |
| `tick` | `dt` | After network polling and queued Lua callbacks, before simulation; idle rate affects cadence |
| `world.saving` | `worldId` | Before state capture; update persistent Lua state here |
| `world.saved` | `worldId`, `error=nil` | After the save completes |
| `world.save_failed` | `worldId`, `error` | Save failed; multi-file saves are not transactional |
| `player.connecting` | `playerId`, `actorId`, `peerId`, `name` | Cancellable, after identity verification, before allocation |
| `player.spawned` | `player`, `actorId`, `peerId` | Player allocated, before initial transform broadcast and join response |
| `player.joined` | same | After initial roster/transform broadcasts |
| `player.ready` | same | Client signals readiness; collision chunks may still be loading |
| `player.before_step` | player context plus `dt` | Cancellable once per fixed movement step, after collision readiness checks. `dt` is the authoritative movement step. Set `overrideVelocity=true` and finite `vx,vy,vz` for a custom controller |
| `player.stepped` | same | After the fixed movement step and collision resolution |
| `player.disconnecting` | same | Before transform capture and removal |
| `player.left` | same | After removal; handle is invalid |
| `shutdown` | `worldId` | Before teardown |
| `player.before_interact` | player context plus `entityId` | Cancellable, after readiness and reach checks |
| `player.interacted` | same | Successful `Entities.Interact`, including access checks |
| `world.before_place` / `world.before_break` | player context plus `x,y,z,size,depth,blockId` | Cancellable authoritative terrain request |
| `world.placed` / `world.broken` | same | Edit committed through existing edit commands and content callbacks |
| `entity.replicating` | player context plus `entityId` | Cancellable per recipient for the state captured this tick; deny to hide/remove a replica. Same-ID replacements require a new decision next tick |
| `entity.spawned` | `entity` handle | After entity registration, before its prefab `on_spawn`; restored entities also trigger this notification |
| `entity.destroying` | `entity` handle | Before entity teardown; recursive destruction of the same entity is ignored |

`Server.GetPlayers()` returns connected player handles; `Server.GetPlayer(actorId)` returns
a handle or nil. Handles expose `IsValid`, `GetActorId`, `GetPlayerId`, `GetName`,
`GetPeerId`, `IsReady`, `GetPosition` (a table with x/y/z), `Teleport(x,y,z)` and
`ConfigureMovement(walkSpeed,sprintMultiplier,jumpHeight,gravity)` and `Disconnect(reason)`.
Disconnect queues removal until main-thread work drains. Teleport coordinates
must be finite. Movement values must be finite and nonnegative, with positive gravity.
Handles reject state access after departure. Teleports reset velocity and force a fresh
transform sync; existing collision-readiness checks prevent movement through unloaded terrain.
Handles also expose `GetNetId()`, `IsGrounded()`, `GetVelocity()`, `GetLookDirection()`,
and `GetInput()` (`forward`, `right`, `jump`, `sprint`, `crouch`) from the last received
command. Input axes are clamped and stale input becomes neutral, including when a custom
velocity controller is active.

Handles mirror the gameplay resources the controller simulates (see
[Core gameplay modules](/lua/gameplay-systems)): `GetStamina()` / `GetMaxStamina()` read
the current values, `RefillStamina()` restores stamina to its cap (respawn), and
`ConfigureResources(maxStamina, staminaRegen, moveSpeedScale, jumpHeightScale)` sets the
caps/scales (finite values required; each is clamped — max stamina 1..10000, regen
0..1000, scales 0.1..10). The bundled `Core.Stamina` calls `ConfigureResources` from
`Core.Stats`, so stat-driven bonuses reach the authority.

For the authoritative/standalone check and actor identity helpers (`Session.IsAuthoritative()`,
`Session.GetLocalActorId()`, `Session.NormalizeActorId(...)`, scoped channels), see
[Core gameplay modules](/lua/gameplay-systems). Game-defined `game.*` events are described
under [Game-defined rules](#game-defined-rules-and-persistent-mechanics) below.

The dedicated server also binds `FS`, persistent `GameKeys`, and `Tasks` before `init.lua`.
Scheduler timers use wall time; callbacks run during the main-thread queue drain.
They are cancelled with their VM, including callbacks already queued. `Tasks.cancel` only
cancels tasks belonging to the calling VM. Use `tick` for simulation-clock work.
Use GameKeys for persistent game-wide state, PlayerData for player sections, and prefab
state/on_save/on_load for entities. Initial persistence restore precedes Server/main.lua;
`world.ready` observes restored state. Shutdown scripts run before save-on-exit.
Each server host owns its own GameKeys registry and saves it under its world directory.
Opening an existing server world imports an older data-root `game_keys.json` when the
world has no scoped key file yet; creating a new world does not import legacy progression.

To freeze a player during a round countdown, cancel `player.before_step`. To implement a
custom movement mode, set `overrideVelocity=true` and provide all three velocity components.
The engine still performs `MoveAndSlide` and replicates the resulting transform; malformed
velocities freeze the step and log an error. `ConfigureMovement` changes the standard
controller's parameters when no override is supplied.

Both events run once per fixed movement step (`[runtime] movement_tick_hz`), not once per
world tick. Steps advance even when no new input command has arrived: gravity, momentum,
collision, fluids and controller timers continue, and a missing command reuses the last held
input (neutral once stale). A step consumes at most one queued input command; overriding
velocity still advances the acknowledged input timeline.

The server sends public entity presentation/collision snapshots, including voxel grids,
with reliable ordered updates and removals. New players receive existing entities. Entity
private Lua state, inventory, and access grants are not copied to clients; explicitly expose
public game properties with `Net.Expose`. Replicas do not run authoritative prefab scripts
or AI. Entities are visible to all joined players by default; use `entity.replicating` to
implement game-specific visibility rules.
Visibility handlers decide whether to send the public state captured for the current tick.
Mutations appear on the next tick; destroying or replacing the captured entity suppresses
that send, so a replacement must pass its own visibility decision on a later tick.

Terrain snapshots use the versioned octree codec. Loaded chunks near each player are sent
initially and when edited; clients replace their generated data and rebuild affected meshes.
Snapshots received before a local chunk loads are applied when it becomes active. Client
fluid simulation is disabled on a bound remote terrain runtime. Reliable transfers split
large snapshots into bounded parts (24 MiB maximum per snapshot).
Progress receipts keep slow transfers alive. Transfers retry after 30 seconds without
progress, and application receipts prevent lost acknowledgments from applying state twice.
Each peer has a 64 MiB pending send limit; backpressure leaves updates eligible for retry.
Oversized or failed sends log an error and retain the previous client state; later valid
updates can recover. Malformed incoming snapshots are rejected without stopping polling.
Chunk snapshot caches are released when chunks leave server interest.

The C# client session binds these consumers through `BindEntities` and `BindTerrain`; the
graphical remote-world startup does both automatically.

## Requesting authoritative actions from client Lua

```lua
Net.Interact("door_01", function(ok, err)
    if not ok then print(err) end
end)
Net.EditTerrain("place", 4, "stone", function(ok, err)
    if not ok then print(err) end
end)
Net.EditTerrain("break", 4, nil, function(ok, err)
    if not ok then print(err) end
end)
```

Requests use the authenticated sender and require client readiness. Terrain selection uses
the server player's eye position and look direction, the configured edit reach, and depth
1..7. Placement requires a registered block. Remote brush placement preserves registered
resource and cover layers. The server's existing content pre-events can
still reject an edit. The engine sends committed changes through terrain replication.
Callbacks run on the Lua main thread and receive `false,error` on rejection or timeout.

### Terrain editor operations

`Net.EditTerrainOp(opts, callback)` is the generic authoritative endpoint for the full
editor. The server resolves the actor from the authenticated session, re-raycasts from
that player's eye, validates reach/depth/material ids/corner/deltas, applies the edit to
authoritative terrain, and replicates it.

```lua
Net.EditTerrainOp({ action = "paint", depth = 4, block = "stone", singleFace = true },
  function(ok, err) if not ok then print(err) end end)

Net.EditTerrainOp({ action = "push_corner", depth = 5, block = "stone",
  corner = "TopLeftFront", deltaX = 0, deltaY = 0.125, deltaZ = 0 },
  function(ok, err) if not ok then print(err) end end)
```

| Field | Meaning |
|---|---|
| `action` | `place`, `break`, `paint`, `cover`, `effect`, `push_face`, `push_corner` |
| `depth` | Grid depth 1–7 |
| `block`, `resource`, `cover`, `effect` | Layer ids (`blockId`/`resourceId`/`coverId`/`effectId` aliases accepted) |
| `singleFace` | `paint`: one face vs the whole block |
| `delta` | `push_face`: scalar offset |
| `deltaX/Y/Z` (or `dx/dy/dz`) | `push_corner`: corner displacement |
| `corner` | `push_corner`: `OctreeCorner` name |

Server events: `world.before_edit` (generic cancellable gate for editor-only operations),
then `world.before_paint`, `world.before_cover`, `world.before_effect` or
`world.before_sculpt`; successful edits emit `world.painted`, `world.covered`,
`world.effected` or `world.sculpted`. Place/break keep `world.before_place` /
`world.before_break` and `world.placed` / `world.broken`.

Undo and redo are **not** available to remote clients: the history is global to the
streamer, not actor-scoped. `World.Edit.Undo/Redo` return `false` on a remote client and
the server rejects `undo`/`redo` requests. Direct `World.Edit.*` mutations are also
blocked on remote clients; use this endpoint so authority and permission hooks run.

## Game-defined rules and persistent mechanics

`Server.Dispatch("game.name", context, decision?)` lets server modules share the same
ordered event system. Names must start with `game.`. Decision dispatch returns false on
cancellation or a handler error; notification dispatch logs errors and continues.

There is no bundled gameplay-rules module to load — build rules directly on `Server.On` /
`Server.Dispatch` plus the `Core.*` modules ([Core gameplay modules](/lua/gameplay-systems)
documents `Core.Session`, `Core.Stats`, `Core.Inventory`, `Core.Stamina`, `Core.Vitals`,
`Core.Progression`, and friends, all actor-scoped). For example, a damage-resistance rule
is just a `game.*` handler — no server-side example module is required:

```lua
Server.On("game.before_damage", function(event)
    if event.source == "fire" then event.amount = event.amount * 0.5 end
end, "resistance_rules")
```

Resolve authenticated actor IDs with `Server.GetPlayerByPeer(Net.GetSender())` inside your
RPC/channel handlers before touching actor-scoped modules.

`PlayerData.Transfer(fromActor,toActor,section,resource,amount)` atomically moves a positive
finite numeric balance between table sections. It rejects insufficient funds, malformed
balances, same-actor transfers, and unrepresentable arithmetic. Both writes happen before
change notifications, and failed validation leaves both unchanged. Persistence still occurs
at world save boundaries; this is an in-memory transaction, not a multi-file durable commit.
The debit and credit must both represent exactly the requested amount; rounded arithmetic
is rejected. Use `PlayerData.NormalizeActorId(actorId)` when indexing script-side guards
by actor identity so whitespace and case aliases share the same entry.
