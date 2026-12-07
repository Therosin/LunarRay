# Server Lua engine control

Branch: `feature/server-lua-engine-control`.

LunarRay provides authoritative engine primitives so Lua packages can implement survival,
RPG, competitive, social, automation, and custom movement games.

## Implementation and acceptance

- [x] Shared headless FS, GameKeys and Tasks bindings; VM-owned timer cancellation and queued callback suppression.
- [x] Ordered removable server event subscriptions, reload-owner cleanup, notification isolation and fail-closed decisions.
- [x] Player handles, authenticated sender lookup, admission, spawn selection, readiness, departure, safe teleport and movement configuration.
- [x] Tick/shutdown/save lifecycle, host-specific persistent game keys, world-scoped server saves and legacy migration.
- [x] Authenticated interaction and terrain action requests with reach/readiness validation, policy rejection, content callbacks and existing edit commands.
- [x] Public entity lifecycle/state replication, visibility decisions, stable replica handles, voxel grids, attachments and late joins.
- [x] Terrain snapshots, revision/mesh invalidation, interest-cache release, local generation/reload reapplication and bounded fragmented transfers.
- [x] Optional Lua gameplay module demonstrating damage/death, resource transfers and quest progression with restart persistence.
- [x] Trusted Lua console commands and bundled remote terrain/device action routing.
- [x] Remote pause menu hides save controls and skips local save requests when exiting.
- [x] API metadata and documentation reconciled with current bindings; runnable server entry package.
- [x] ServerOnly/ClientOnly function wrappers: both execute in standalone, wrong-side calls no-op with debug logging, and network teardown restores context.

## Observable evidence

- `ServerLuaControlTests`: ordered callbacks, errors/unsubscribe/owner cleanup, commands, authenticated rejection before allocation, spawn configuration, readiness, interactions, protected terrain edits, custom movement/input expiry, two-client replication, late joins, visibility, attachments, stable handles, malformed/oversized snapshots, disconnect lifecycle, timers, independent worlds and legacy key migration.
- `TerrainReplicationTests`: authoritative streamed terrain is installed after local generation and reinstalled after full local reload.
- `PlayerDataTransferTests`: invalid transfers leave balances unchanged; observers see both committed values.
- `ServerGameplayExampleTests`: the actual optional Lua package drives damage/death, inventory and quest state and restores its results after restart.
- `PauseMenuSessionTests`: switching remote/local sessions refreshes save visibility and exit semantics.
- `BindingExportTests`: exported metadata includes the new server, action, data and session APIs.
- `LuaSideWrapperTests`: role transitions, standalone parity, arguments/results, method self, errors, coroutine yields and debug-only skip logs.
- Full suite: 276 passed, 1 skipped (277 total).
- Documentation: `bun run build` passed.
- Dedicated server `--smoke-test --port 0` booted the server Lua package, saved and exited successfully.
- Phase 2 deterministic generation and phase 5 edit/undo/redo CLI validation passed.

## Runtime contracts and limits

Lua/scene mutation stays on the main thread. Notification errors log and continue;
decision errors reject. Handlers run from a registration snapshot. Player handles become
invalid after departure, including if a peer ID is reused. Network actions derive identity
from the authenticated sender. Timers use wall time; tick events expose simulation time.

Public presentation/collision snapshots exclude private Lua state and access grants. Games
can explicitly publish their own properties using Net.Expose and synchronize them on join.
Snapshots are reliable ordered, bounded to 24 MiB each, and retain the last valid client
state on capture/send failure. These are correctness-oriented snapshots with bandwidth and
capture cost proportional to changed state; high-rate player transforms keep their binary stream.

The optional gameplay package defines example schemas, not mandatory engine health/inventory
rules. PlayerData transfers are atomic in memory; world saves still span multiple files.
Basic terrain placement/removal and device interaction use authoritative requests. Other
bundled authoring tools remain local-world tools; games can build additional validated
server RPCs on the exposed primitives. Graphical singleplayer retains its existing local
world path; Server.* belongs to ServerWorldHost.
