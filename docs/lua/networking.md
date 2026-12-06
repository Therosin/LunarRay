---
title: Networking & RPCs
description: Server-authoritative Lua RPCs with Net.Expose, scoped Net.Channel messaging, server hooks, and connecting clients.
---

# Networking & RPCs

LunarRay provides a server-authoritative networking API under `Net` inspired by CryEngine's `Net.Expose`, layered alongside scoped JSON channels (`Net.Channel`) and multiplayer lifecycle helpers on `Game`.

- **Authority lives on the server.** Clients send input and invoke `ServerMethods`; the server validates actions, mutates state, replicates `ServerProperties`, and triggers `ClientMethods`.
- **Singleplayer compatibility.** On a standalone local world (`Net.IsServer() == true`, `Net.IsClient() == false`), bound entities still expose `.server` / `.allClients` / `.otherClients` / `.onClient` cleanly without a dedicated server.

---

## Environment & peer helpers (`Net.*`)

| Call | Returns | Notes |
|---|---|---|
| `Net.IsServer()` | `bool` | `true` when running as authoritative server or local host |
| `Net.IsClient()` | `bool` | `true` when connected as a remote client |
| `Net.IsDedicated()` | `bool` | `true` inside the headless `LunarRay.Server` process |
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
    key = "LunarRay:v1", -- optional; must match server --key
})
```

During remote play, `Game.GetLoadProgress()` reports `"connecting"` and `"joining"` stages prior to `"loading_world"` and terrain streaming. `Game.SaveWorld()` returns `false` on remote clients because persistence stays authoritative on the server.

### Dedicated server Lua hooks (`Scripts/Server/main.lua`)

If `package/Scripts/Server/main.lua` exists when `LunarRay.Server` boots a world, it runs in the server Lua VM (non-UI namespaces only) and receives these global callbacks:

```lua
-- Called after ServerWorldHost finishes loading/generating the world
function OnServerWorldReady(worldId)
    print("Dedicated server ready for world:", worldId)
end

-- Called when a client finishes the join handshake
function OnPlayerJoined(peerId, actorId, netId)
    print(string.format("Joined peer=%d actor=%s netId=%d", peerId, actorId, netId))
end

-- Called before a disconnecting client's session is removed
function OnPlayerLeft(peerId, actorId, netId)
    print(string.format("Left peer=%d actor=%s netId=%d", peerId, actorId, netId))
end
```

Next: [Multiplayer & dedicated server guide](/guide/multiplayer) · [Networking architecture](/engine/networking).
