---
title: Multiplayer & dedicated server
description: Run the LunarRay dedicated server binary and join with graphical clients over UDP.
---

# Multiplayer & dedicated server

LunarRay ships unified release archives per platform (`LunarRay-windows-x64.zip` on Windows and `LunarRay-linux-x64.zip` on Linux) containing both binaries alongside the shared `package/` content directory:

- **`LunarRay[.exe]`** — the graphical client (Raylib window, client-side terrain streaming, input capture, and UI).
- **`LunarRay.Server[.exe]`** — the headless dedicated server (authoritative world simulation, UDP transport, player physics, and disk persistence).
- **`package/`** — shared `Assets/`, `Scripts/` (loose folders or `.zip` archives), and persistent `data/` storage (saves and logs).

---

## Starting the dedicated server

Build the solution once, then launch `LunarRay.Server`:

```sh
dotnet build LunarRay.sln
dotnet run --project LunarRay.Server/LunarRay.Server.csproj -- --port 27015 --world default --seed 1337
```

Or run the compiled `LunarRay.Server` executable directly.

### Command-line options

| Flag | Default | Description |
|---|---|---|
| `--port <n>` | `27015` | UDP port to bind (`0` selects an ephemeral OS port) |
| `--world <id>` | `"default"` | World directory name under the data directory |
| `--seed <int>` | `init.lua` / `engine.toml` | Seed override when creating or configuring a world |
| `--new-world` | `false` | Force creation of a fresh world save |
| `--empty-world` | `false` | Disable procedural biome terrain generation for intentionally empty or Lua-generated worlds |
| `--data-dir <path>` | `[storage].data_dir` | Override writable save and log directory (defaults to `package/data` when `package/` exists beside the binaries) |
| `--log-level <level>` | `[engine].log_level` | Minimum log level (`debug`, `info`, `warning`, `error`) |
| `--log-file <path>` | `<data_dir>/logs/server.log` | Override base log file path (writes rolling daily logs `<name>_YYYY-MM-DD.log`) |
| `--tickrate <hz>` | `30` | Authoritative world simulation ticks per second when players are online (clamped `5..120`). Player movement runs on its own fixed `[runtime] movement_tick_hz` clock inside those world ticks |
| `--idle-tickrate <hz>` | `2` | Reduced tick rate when `0` players are connected so offline AI/timers run without busy-spinning (`0` disables throttling, clamped `0..120`) |
| `--offline-catchup-max-sec <sec>` | `86400` | Max real-world shutdown seconds auto-added to `WorldTimeSeconds` on world load (`0` pauses while stopped, `-1` uncapped; also `[simulation] offline_catchup_max_seconds` in `engine.toml`) |
| `--max-players <n>` | `16` | Maximum simultaneous UDP peers (clamped `1..128`) |
| `--key <string>` | `"LunarRay:v4"` | Connection handshake key shared with joining clients |
| `--smoke-test` | `false` | Boot the server, run 2 ticks, save cleanly, and exit `0` |

With `0` connected players, `LunarRay.Server` unloads idle chunks unless pinned by `World.Anchors` and steps at `--idle-tickrate` while preserving 20 Hz IO logic ticks, substepped NPC locomotion, cellular voxel updates inside anchored chunk columns, and real-time `World.GetWorldTime()` (including capped catch-up across server shutdowns).

Press `Ctrl+C` to trigger a graceful shutdown that runs `shutdown` hooks and saves world metadata and connected player transforms before exiting when `[storage].save_on_exit` is enabled (true by default).

### Logging & startup diagnostics

Both `LunarRay` (client) and `LunarRay.Server` emit timestamped, categorized logs (`[LEVEL] [Category]`) to stdout and to daily rolling log files under `<data_dir>/logs/` (`client_YYYY-MM-DD.log` and `server_YYYY-MM-DD.log`, retaining the 5 most recent files; configurable via `--log-level <level>` and `--log-file <path>`).

- **Content & VFS diagnostics:** Startup logs report the resolved `engine.toml`, mounted `assets` and `scripts` paths (folder, `.zip`, or `folder+zip`), loaded content counts, world seed/height/chunk size, streaming/collision mode, persistence summary, simulation tick rates, and listening UDP port.
- **Fail-fast missing-biomes invariant:** When procedural terrain generation is enabled (the default), loading `0` biome definitions from `Assets/World/Biomes/` is treated as a fatal misconfiguration: `LunarRay.Server` logs an `[ERROR] [Content]` failure and terminates with exit code `1` instead of accepting connections into an empty world. Pass `--empty-world` if you intentionally want a blank or Lua-generated world without procedural biomes.

---

## Joining from the Main Menu

1. Start `LunarRay.Server` (for example on `127.0.0.1:27015`).
2. Launch one or more `LunarRay` client instances.
3. In the **Multiplayer** section of the Main Menu:
   - Enter the **Server** address (`host:port`, default `127.0.0.1:27015`).
   - Enter your **Name** (default `Player`), used for your in-world floating nametag and roster display.
   - Click **Join Server**.

You can also connect programmatically from Lua using [`Game.ConnectServer`](/lua/networking#client-connection-game-connectserver):

```lua
Game.ConnectServer({
    host = "127.0.0.1",
    port = 27015,
    player_name = "Alice",
})
```

---

## Player identity & backing up your key

On first launch, each client automatically generates a cryptographic ECDSA P-256 keypair saved at `<data_dir>/player_identity.key`. Your canonical persistent server identity (`uid_<64-hex-chars>`, full 256-bit SHA-256 public-key fingerprint, shortened in UI display) is derived from this public key and verified via challenge-response whenever you join a server.

Because your save (`player:uid_...`), inventory, and server permissions/admin roles are tied to that cryptographic key rather than your display name:

- **Renaming does not lose progress:** changing your display name keeps your saved position and account permissions.
- **Impersonation & name collisions prevented:** another player picking the same display name cannot overwrite your save or inherit your permissions.

::: warning Back up and restore `player_identity.key`
Your `<data_dir>/player_identity.key` file **is** your multiplayer account identity:
- If you reinstall LunarRay or move to another machine, copy your backed-up `player_identity.key` into the new `<data_dir>/` folder before joining servers so you retain your `uid_...` save and permissions/admin roles.
- Keep `player_identity.key` private — anyone holding the file can authenticate as your identity.
:::

---

## What is replicated today

The current multiplayer foundation includes:

- **UDP transport & signed join handshake** over LiteNetLib with cryptographic identity verification (`auth_challenge` + signature), world metadata sync (`WorldId`, `Seed`, `Biomes`, `WorldHeight`, `SeaLevel`, `ChunkDepth`, `BiomeRegionSize`, `OrganicBiomeBlending`, and spawn transform).
- **Server-authoritative player movement & persistence:** clients stream sequence-numbered movement/look inputs and predict on a fixed step. The server runs the same Lua controller against its own player node on an independent fixed clock (every step advances gravity, momentum, collision, fluids and controller timers even if no fresh input arrived), then broadcasts compact binary transform, velocity and movement-flag deltas with the last processed input sequence and a monotonic server step. The client reconciles by restoring that state and replaying unacknowledged inputs. Remote flight requires `[controls] allow_client_flight` server-side. Per-player coordinates are saved/restored on reconnect.
- **Display-name roster sync:** joined players receive `"player_joined"` notifications (including existing connected peers on join) and remove departed players on `"player_left"`.
- **Remote player avatars & nametags:** other players render in 3D as articulated blocky humanoid avatars (with walk-cycle limb swing and smooth interpolation) plus distance-culled 2D overhead nametags.
- **Lua RPC & channel runtime:** `Net.Expose` (`ServerMethods`, `ClientMethods`, `ServerProperties`) and `Net.Channel` work identically across UDP sessions and local tests.
- **Replicated animation state:** entities with skeletal animation replicate their
  current animation (active state name, clip, loop flag, speed, blend duration,
  revision counter, playing flag) so remote clients play the same clip. The clip's
  local time is excluded from snapshot equality — ticking clips do not trigger a
  re-send every tick — but late joiners still receive the server's current time on
  initial sync.
- **Replicated clothing & socketed equipment:** worn clothing parts (model, tint,
  visibility per slot) and bone-socketed equipment (bone, model, local
  offset/rotation/scale, tint, visibility) replicate with the entity and are
  re-applied on the client. Both are also persisted server-side in the entity save
  records (`entities.json`) and restored on world load — a character's outfit
  survives a server restart. See [Animation](/lua/animation) and
  [Equipment](/lua/equipment).

---

## Current scope & limitations

- **Avatar placeholder:** remote players currently use procedural blocky humanoid geometry rather than external rigged meshes.
- **World edits & entities:** authoritative entity presentation/collision state, voxel grids, attachments, and nearby terrain snapshots replicate automatically, including late joins. Private entity Lua state is kept server-side; use `Net.Expose` for explicitly public game properties. Basic remote terrain placement/removal and device interaction send server requests. Other authoring tools remain local-world tools; game-specific multiplayer actions should use validated server RPCs.
- **Client saving:** local autosave and `Game.SaveWorld()` are disabled while connected as a remote client so remote sessions never overwrite local single-player saves.

Next: [Networking & RPCs Lua API](/lua/networking) · [Engine networking architecture](/engine/networking).
