---
title: Lua API index
description: Every bound namespace and call on one page, with links to the detailed reference.
---

# Lua API index

`ServerOnly(fn)` and `ClientOnly(fn)` return side-aware local function wrappers. Both run
in standalone singleplayer; see [side-specific functions](/lua/#side-specific-functions).

Dedicated server control: `Server.On(name, handler, owner?)`, `Server.Off(id)`,
`Server.ClearOwner(owner)`, `Server.GetPlayers()`, and `Server.GetPlayer(actorId)`.
`Server.Dispatch(name, context, decision?)` dispatches game-defined `game.*` events.
`Server.GetPlayerByPeer(peerId)` resolves authenticated senders and
`Server.RegisterCommand(name, handler, owner?)` extends the trusted server console.
Remote clients also have `Net.Interact(entityId, callback)`, `Net.EditTerrain(action, depth, blockId, callback)` for authoritative place/break, and `Net.EditTerrainOp(opts, callback)` for the full editor surface.
`PlayerData.Transfer(fromActor, toActor, section, resource, amount)` transfers resource
balances atomically before notifying observers.
See [server events and player handles](/lua/networking#server-event-subscriptions)
for callback contexts, rejection rules, player controls, and lifecycle timing.

A lookup sheet maintained against the engine's CLI binding catalog (`LunarRay --lua-bindings json --binding-scope all`, or `luals` for EmmyLua stubs). The catalog describes the combined engine binding surface; runtime availability depends on client/server context.
Detailed pages: [Lua](/lua/), [World](/lua/world), [Entities, Brushes & Access](/lua/entities),
[IO Network & Messaging](/lua/io), [Networking & RPCs](/lua/networking), [Sandbox](/lua/sandbox), [Player](/lua/player),
[Input](/lua/input), [Screen](/lua/screen), [State](/lua/state), [Timers](/lua/tasks),
[Files](/lua/files), [Events](/lua/block-events), [Commands](/lua/commands).

## Globals

```lua
print(...)                  -- log info (also the console)
LogWarning(message)
LogError(message)
LogDebug(message)
require(module)             -- scripts VFS
```

## Log

```lua
Log.OnMessage(fn(level, source, message)) -> unsubscribe
```

## Script

```lua
Script.LoadScript(path) -> value
Script.ReloadScript(path) -> value
Script.LoadScriptFolder(path, recursive?) -> { count, loaded, errors }
```

## Game Lifecycle & Settings

```lua
Game.GetState() -> "menu" | "loading" | "playing" | "paused"
Game.IsWorldLoaded() -> bool
Game.IsPaused() / Game.SetPaused(bool) / Game.TogglePause()
Game.IsEditMode() -> bool                  -- alias World.IsEditMode()
Game.ListWorlds() -> string[]
Game.LoadWorld(opts?)                      -- opts?: { world_id?, new_world?, seed? }
Game.ConnectServer(opts?)                  -- opts?: { host?, port?, player_name?, key? }
Game.SaveWorld() -> bool                   -- false when connected as a remote client
Game.ReturnToMenu()
Game.Quit()

Settings.Get(section, key) -> any
Settings.Set(section, key, value) -> bool
Settings.Save() -> bool                    -- writes <data_dir>/user.toml partial overrides
Settings.Reset() -> bool                   -- restores engine.toml defaults & clears user.toml
Settings.GetUserConfigPath() -> string
Settings.GetKeyBindings() -> table
Settings.PollPressedChord() -> string?     -- next non-modifier key/mouse chord pressed this frame
```

## Save

```lua
Save.SaveWorld() -> ok, err?
Save.LoadWorld(worldId?) -> ok, err?
Save.NewGame(worldId?) -> ok, err?
Save.GetDataDir() -> string
Save.GetWorldId() -> string
Save.HasInitialData() -> bool
Save.ListWorlds() -> string[]
Save.OnWorldLoaded(fn(worldId, isNewGame)) -> unsubscribe
```

## FS — writable `data/`

```lua
FS.Exists(path)
FS.ReadAllText(path)        FS.ReadAllBytes(path)
FS.WriteAllText(path, text) FS.WriteAllBytes(path, bytes)
FS.AppendAllText(path, text)
FS.Delete(path)             FS.EnsureDir(path)
FS.List(prefix?)            FS.GetFileInfo(path)
FS.SetRoot(path)
FS.MountVFS(name, { folderPath?, zipPath?, zips?, mode? }) -> bool
FS.UseVFS(name) -> vfs?
-- vfs: Exists, ReadAllText, ReadAllBytes, GetFileInfo, EnumerateFiles, List
```

## Assets — read-only `Assets/`

```lua
Assets.List(prefix?)
Assets.ReadAllText(path)
Assets.LoadYaml(path) / LoadJson(path) / LoadToml(path)
Assets.LoadYamlInto(path, globalName) / LoadJsonInto / LoadTomlInto
Assets.ToLua(value)
Assets.SetVFS(name)
```

## World

```lua
World.Biomes.GetAt(x, z) -> biomeName
World.GetTerrainHeight(x, z) -> y
World.GetHeight() -> int
World.GetSeaLevel() -> number
World.GetActiveChunkCount() -> int
World.GetTriangleCount() -> int
World.GetDrawCallCount() -> int
World.GetAtlasTileCount() -> int
World.GetRenderDistance() -> int
World.SetRenderDistance(radius)          -- 2..24
World.IsChunkLoaded(x, y, z) -> bool
World.GetWorldTime() -> number
World.SetWorldTime(seconds)
World.GetOfflineElapsedSeconds() -> number
World.GetAppliedOfflineCatchupSeconds() -> number
World.OnChunkLoaded(fn(cx, cy, cz)) -> unsubscribe
World.OnChunkUnloaded(fn(cx, cy, cz)) -> unsubscribe
World.Anchors.Set(id, x, y, z, radiusChunks?, opts?) -> table -- opts?: { owner?, persist? }
World.Anchors.Remove(id) -> bool / Clear(owner?) -> int / Has(id) -> bool / Get(id) -> table? / List() -> table[]
World.SetMaterialTint(material, r, g, b)
World.ClearMaterialTint(material)
World.Raycast(ox, oy, oz, dx, dy, dz, maxDist?, opts?) -> hit?
World.RaycastFromCamera(maxDist?, opts?) -> hit?
World.IsEditMode() -> bool
World.SetEditMode(active)
World.Edit.IsAvailable() / IsLocalAuthority() -> bool
World.Edit.GetReach() / GetGridSize(depth) / GetChunkWorldSize() / GetSculptStep() -> number
World.Edit.GetDefaultGridDepth() / GetGridDepthRange() / GetHistory() -> table
World.Edit.Select(hit, depth) -> selection?
World.Edit.Inspect(hitOrSelection) -> table?
World.Edit.Carve(hit, depth) / Place(hit, depth, block, res?, cover?, effect?) -> bool
World.Edit.Paint(hit, depth, block, singleFace, res?, cover?) -> bool
World.Edit.CycleCover(hit, depth) / CycleEffect(hit, depth) -> bool
World.Edit.PushFace(hit, depth, delta, fallback?) -> bool
World.Edit.PushCorner(hit, depth, corner, dx, dy, dz, fallback?) -> bool
World.Edit.Undo() / Redo() -> bool        -- local authority only
World.Props.IsEnabled() / SetEnabled(enabled)
World.Props.GetRenderDistance() / SetRenderDistance(units)  -- 24..320
World.Props.GetRemovedCount() / GetActiveChunkCount() / GetVisibleCount() -> int
World.Props.GetInChunk(cx, cz) -> array
World.Props.QueryRadius(x, y, z, radius) -> array
World.Props.Raycast(ox, oy, oz, dx, dy, dz, maxDist?) -> hit?
World.Props.Remove(propId) / Restore(propId) -> bool
World.Props.ConvertToEntity(propId, ownerId?) -> entity?
World.Preview.SetBox(opts) / SetGridCell(e, cx, cy, cz, opts?) / Clear() / IsVisible() / GetState()
World.Preview.SetSelection(selection, { mode = "default" | "face" | "corner" })
```

## Atmosphere & Lighting

```lua
Atmosphere.GetTimeOfDay() / SetTimeOfDay(hours)
Atmosphere.GetTimeScale() / SetTimeScale(hoursPerSec)
Atmosphere.SetSun(opts) / SetSky(opts) / SetFog(opts) / ResetOverrides()
Atmosphere.IsShadowsEnabled() / SetShadowsEnabled(bool)
Atmosphere.GetShadowMapSize() / SetShadowMapSize(512..4096)
Atmosphere.GetShadowDistance() / SetShadowDistance(units)
Atmosphere.GetShadowStrength() / SetShadowStrength(0..1)
Atmosphere.GetMaxPointLights() / SetMaxPointLights(0..16)
Atmosphere.GetPointLightDistance() / SetPointLightDistance(units)
Atmosphere.GetState() -> table

Lighting.CreatePointLight(opts) -> light
Lighting.Get(id) / GetAll() / Count() / Clear()
-- light: GetId, IsValid, IsEnabled, SetEnabled, GetPosition, SetPosition,
--        SetColor, GetIntensity, SetIntensity, GetRadius, SetRadius, Destroy
-- entity: ent:SetLight(opts) / ClearLight() / HasLight()
```

## Audio

```lua
Audio.Play(vfsPath, opts?) -> bool         -- opts: { volume?, pitch?, pitchJitter?, bus?, pan? }
Audio.Play3D(vfsPath, x, y, z, opts?) -> bool -- + { minDistance?, maxDistance? }
Audio.PlayMusic(vfsPath, opts?) -> bool    -- opts: { volume?, loop?, fade? }
Audio.StopMusic(fadeSeconds?)
Audio.PlayAmbient(channelId, vfsPath, opts?) -> bool -- opts: { volume?, fade? }
Audio.StopAmbient(channelId, fadeSeconds?) -> bool
Audio.SetBusVolume(bus, vol) / GetBusVolume(bus) -- master | sfx | music | ambient | ui
Audio.SetMuted(bus, bool) / IsMuted(bus)
Audio.Preload(vfsPath) -> bool
Audio.StopAll()
Audio.GetState() -> table
```

## PlayerData

```lua
PlayerData.Get(actorId, section?) -> value
PlayerData.Set(actorId, section, value) -> bool
PlayerData.Patch(actorId, section, patchTable) -> table
PlayerData.Delete(actorId, section?) -> bool
PlayerData.Has(actorId, section?) -> bool
PlayerData.ListActors() -> string[]
PlayerData.ListSections(actorId) -> string[]
PlayerData.OnChanged(fn(actor, section, new, old)) -> unsubscribe
```

## Entities

```lua
Entities.Spawn(prefabId, x, y, z, opts?) -> entity
Entities.SpawnBuildableGrid(brushSpec, x, y, z, opts?) -> entity
Entities.SpawnModelYaml(yamlText, x, y, z, opts?) -> entity
Entities.AttachToGrid(child, grid, sx, sy, sz, opts?) -> bool
Entities.Destroy(entityOrId) -> bool
Entities.Get(entityId) -> entity?
Entities.Count() -> int
Entities.GetAll() / QueryRadius(x, y, z, r) / FindByPrefab(id) / FindByTag(tag)
Entities.Interact(entityOrId, actorId?) -> ok, err?
Entities.SnapToGrid(x, y, z, nx?, ny?, nz?) -> gx, gy, gz
Entities.GetPrefabIds() -> string[]
-- EntityLuaHandle visual & Texture Mode overrides:
--   ent:SetColor(r, g, b, a?) / SetEmissive(bool) / SetVisualLabel(label?)
--   ent:SetVisualTexture(tex?, activeTex?) / SetVisualScale(sx,sy,sz) / SetVisualOffset(ox,oy,oz)
--   ent:SetSurfaceOverride(slot, tex, offU?, offV?, scaleU?, scaleV?, rotDeg?)
--   ent:GetSurfaceOverride(slot) -> table? | ent:ResolveSurfaceOverride(face) -> table?
--   ent:ClearSurfaceOverride(slot?) -> bool | ent:ResolveLocalFace(nx, ny, nz) -> string
```

## Brushes

```lua
Brushes.Count() -> int
Brushes.GetAll() / Brushes.GetQuickSlots()
Brushes.Resolve(spec) -> table
Brushes.Register(label, spec?) -> table
```

## Access

```lua
Access.Can(actorId, entityOrId, perm) -> bool
Access.GetOwner(e) / SetOwner(e, actorId?)
Access.GetGroup(e) / SetGroup(e, group?)
Access.Grant(e, actorId, perm) / Revoke(e, actorId, perm) / SetDefault(e, perm?)
Access.SetPolicy(fn(actorId, entity, perm)) / ClearPolicy()
```

## IO & WireOverlay

```lua
IO.Connect(src, srcPort, dst, dstPort, actorId?) -> wireId?, err?
IO.Disconnect(src, srcPort, dst, dstPort, actorId?) -> ok, err?
IO.DisconnectWire(wireId, actorId?) -> ok, err?
IO.GetPorts(e) / AddPort(e, dir, spec) / RemovePort(e, dir, name)
IO.GetWires(e) / GetConnectedNetwork(e, actorId?) / GetMinDistanceToNetwork(ids, x, y, z)
IO.GetWireCount() / GetTickCount() / StepTick()
IO.Subscribe(e, ch) / Unsubscribe(e, ch) / UnsubscribeAll(e) / GetSubscriptions(e)
IO.Publish(e, ch, payload?, opts?) -> bool
IO.SilenceChannel(ch) / UnsilenceChannel(ch) / IsChannelSilenced(ch)
IO.WireOverlay.Show(ids) / Clear() / IsVisible() / Contains(e) / GetVisibleEntities()
IO.WireOverlay.SetSelectedSource(e?) / GetSelectedSource()
```

## Sandbox

```lua
Sandbox.Create(opts?) -> vm
Sandbox.Get(id) -> vm?
Sandbox.Destroy(id) -> bool
Sandbox.Count() -> int
Sandbox.TickAll() -> int
-- vm: IsValid, GetId, GetStatus, GetLastError, GetSource, Load, Call, Step,
--     Stop, Reset, GetLogs, ClearLogs, GetMemoryKeys, GetMemoryValue,
--     ClearMemory, AttachEntityIO, SetCapability, Destroy
```

## Player

```lua
-- fields: x y z vx vy vz yaw pitch radius height eye_height
--         walk_speed sprint_multiplier fly_speed jump_height gravity step_height
--         ground_accel ground_friction air_accel air_wish_ratio
--         bhop_max_speed bhop_forward_gain
--         is_grounded hit_wall hit_ceiling is_in_fluid is_head_in_fluid
--         submersion fluid_id fluid_viscosity fluid_damage
--         is_flying is_crouching is_sprinting mode_label id
Player:move_and_slide(dt, step?)
Player:move_noclip(dx, dy, dz)
Player:sample_ground_y(x, z)
Player:snap_to_ground()
Player:log(message)
```

## Input / KeyBindingManager

```lua
Input.RegisterBinding(action, chord) -> bool
Input.UnregisterBinding(action) -> bool
Input.IsDown(actionOrChord) -> bool
Input.WasPressed(actionOrChord) -> bool      -- alias IsPressed
Input.WasReleased(actionOrChord) -> bool
Input.GetMouseWheel() -> number
Input.GetBinding(actionOrChord) -> string?
Input.HandledAny() -> bool
Input.GetRawKeyState(chord) -> table

Input.RegisterPressAction(action, fn, priority?, opts?) -> unsubscribe
Input.RegisterHoldAction(action, fn, priority?, opts?) -> unsubscribe
Input.RegisterReleaseAction(action, fn, priority?, opts?) -> unsubscribe
Input.RegisterAction(action, fn, priority?, opts?) -> unsubscribe
Input.UnregisterPressAction(action)
Input.UnregisterHoldAction(action)
Input.UnregisterReleaseAction(action)
Input.UnregisterAll()

Input.BindKeyPress(chord, fn) -> action
Input.BindKeyHold(chord, fn) -> action
Input.BindKeyRelease(chord, fn) -> action

Input.Suppress.BindToken(tokenOrName) / UnbindToken / IsActive / GetActiveTokens / OnChanged
```

Every call above also exists as `KeyBindingManager.*`.

`opts` is optional: `opts.suppressible = false` keeps a handler running while the
`Input.Suppress` gate is claimed (the default is suppressed — the handler is skipped and
claims nothing). `KeyBindingManager.Update()` still runs while the gate is claimed; pause
is the only hard stop. The window toggles (`toggle_build`, `toggle_inventory`,
`toggle_console`) use this to close their own windows.

## Screen

```lua
Screen.GetWidth() / GetHeight()
Screen.GetSize() -> w, h
Screen.WorldToScreen(x, y, z) -> sx, sy, visible
Screen.GetClipboard() / SetClipboard(text)
Screen.OnDraw(fn, afterUI?) -> unsubscribe
Screen.SetCursorUnlocked(bool)
Screen.IsCursorUnlocked() / IsPointerOverUI() / IsKeyboardCaptured() / IsTextInputActive()
Screen.AddRoot(root) / RemoveRoot(root) / ClearRoots()
Screen.Focus(element) / ClearFocus()
Screen.RootCount()
Screen.PushDismissCapture(fn, owner?) -> unsubscribe -- consumes ui_dismiss before window dismissal

Screen.Cursor.BindToken / UnbindToken / IsActive / GetActiveTokens / OnChanged

Screen.Draw.Rect(x, y, w, h, color)
Screen.Draw.RectangleRec(rect, color)
Screen.Draw.RectLines(x, y, w, h, thickness, color)
Screen.Draw.RectangleLinesEx(rect, thickness, color)
Screen.Draw.Line(x1, y1, x2, y2, thickness, color)
Screen.Draw.Circle(cx, cy, r, color)
Screen.Draw.CircleLines(cx, cy, r, color)
Screen.Draw.Text(text, x, y, size, color)
Screen.Draw.Texture(spec, x, y, w, h, tint) -- supports #col,row@colsxrows atlas slices
Screen.Draw.MeasureText(text, size) -> width
Screen.Draw.PushScissor(x, y, w, h) -> bool / PopScissor()
Screen.Draw.BeginScissor(x, y, w, h) / BeginScissorMode
Screen.Draw.EndScissor() / EndScissorMode
```

## Tasks

```lua
Tasks.set_timeout(fn, ms) -> id
Tasks.set_interval(fn, ms) -> id
Tasks.on_frame(fn(dt)) -> id
Tasks.cancel(id)
```

## Conditions

```lua
Conditions.Observe(name, predicate)
Conditions.On(event, fn) -> unsubscribe
Conditions.Once(event, fn) -> unsubscribe
Conditions.Remove(name) / Clear()
Conditions.Is(name) / Has(name) / Changed(name) / Reset(name)
Conditions.EvaluateNow(name) -> bool
Conditions.HandlerCount(event) -> int
Conditions.Snapshot() -> table
Conditions.Count() -> int
Conditions.GetInterval() / SetInterval(ms)
Conditions.Create(intervalMs?) -> observer
-- observer: Observe, On, Once, Remove, Is, Has, Changed, Reset, Clear,
--           EvaluateNow, HandlerCount, Snapshot, Advance, IntervalMs, Count, Dispose
```

## GameKeys

```lua
GameKeys.Create(name, initialValue?, opts?) -> key
GameKeys.Get(name) / GetById(id) -> key?
GameKeys.Has(name) -> bool
GameKeys.List() -> array

key:GetId() / GetName() / GetDescription() / GetState()
key:IsNormal() / IsBurned() / IsConsumed() / IsReserved()
key:GetValue()
key:SetValue(value) -> true | false, error
key:Burn(callback?) -> true, result? | false, error
key:Consume(callback?) -> true, payload | false, error
key:OnChanged(fn(new, old, key)) / OnBurned(fn(value, key)) / OnConsumed(fn(key))
```

## Tokens

```lua
Tokens.Create(name, opts?) -> token
Tokens.Get(name) -> token?
Tokens.Has(name) -> bool
Tokens.List() -> array

token.name / token.description
token:IsActive() / GetCount()
token:Acquire(opts?) -> release
token:Use(fn, ...) -> result
token:ReleaseAll()
token:GetClaims() -> array
token:OnAcquire(fn) / OnRelease(fn) / OnChanged(fn(active, count))
```

## Content script context

```lua
-- Block/cover/resource/effect callbacks:
--   on_before_place, on_place, on_before_destroy, on_destroy, on_update (cellular sim)
ctx.EventName, ctx.BlockId, ctx.ResourceId, ctx.CoverId, ctx.EffectId
ctx.WorldX, ctx.WorldY, ctx.WorldZ, ctx.CellX, ctx.CellY, ctx.CellZ
ctx.Face, ctx.FluidLevel, ctx.SubmergedFluidId
ctx.Cancel = true
ctx:Log(message)
ctx:GetNeighbor(dx, dy, dz) -> neighborTable?
ctx:SetBlock(dx, dy, dz, blockId, fluidLevel?) / Clear(dx, dy, dz)
ctx:SetCover(dx, dy, dz, coverId?) / SetEffect(dx, dy, dz, effectId?)
ctx:Schedule(dx, dy, dz, delaySeconds) / ScheduleSelf(delaySeconds)
ctx:StepFluid(maxSpreadDist?, minFalloff?)
```

## Net

```lua
-- Constants (also exposed as Lua globals)
-- Delivery: RELIABLE_ORDERED, RELIABLE_UNORDERED, SEQUENCED, UNRELIABLE
-- Attach:   PRE_ATTACH, POST_ATTACH
-- Types:    BOOL, INT, FLOAT, STRING, VEC3, ENTITYID, JSON

Net.IsServer() / Net.IsClient() / Net.IsDedicated() -> bool
Net.Interact(entityId, callback)
Net.EditTerrain(action, depth, blockId?, callback)
Net.EditTerrainOp(opts, callback)         -- full editor op; server-validated
Net.GetLocalPeerId() / Net.GetServerPeerId() / Net.GetSender() -> integer
Net.GetConnectedPeers() -> integer[]
Net.Expose(spec) -> classTable             -- ServerMethods, ClientMethods, ServerProperties
Net.BindEntity(entityId, instance, classOrName) -> instance
Net.UnbindEntity(entityId) -> bool
Net.SetProperty(entityId, key, value)      -- server only
Net.GetProperty(entityId, key) -> any
Net.SyncProperties(entityId, targetPeerId?) -- server only
local ch = Net.Channel(name, owner?)       -- ch:On, Handle, Emit, Request, Off
```

## Bundled Lua libraries

```lua
require("lib.LunarUI")              -- UI, Color, Theme, Element, Panel, Label, Image, Button,
                                    -- Toggle, Slider, Input, TextBox, TextArea, ScrollView, Window
require("lib.EventManager")         -- EventManager.New() host pub/sub bus
require("lib.ParseArgs")            -- parseArgs(str) -> ArgParser
require("lib.Predicates")           -- all, any, never, state, ...
require("lib.Inspect")              -- Inspect(value) -> string
require("Core.Command")             -- Command { ... }
require("Core.Command.Manager")
require("Core.Inventory")           -- Persisted inventory & equipment
require("Core.Items")               -- Item definitions
require("Core.Containers")          -- Slots, transfers and reservations
require("Core.Progression")         -- XP tracks and level conditions
require("Core.Hotbar")              -- Persisted 9-slot hotbar
require("Core.HotbarSystem")        -- Shared hotbar arbiter for opt-in systems
require("Core.Stats")               -- Persisted actor stats + equipment modifiers
require("Core.Build")               -- Opt-in Build pack (Catalog, GridBuilder, TextureMode)
require("Core.BuildSystem")         -- Public entry point for Core.Build
require("Core.Build.TextureMode")   -- Cube 2-style live per-face texturing mode
require("Core.WorldEditor")         -- Opt-in terrain editor (lifecycle, tools, selection)
require("Core.Devices")             -- Opt-in devices & StarMade wiring UX
require("GUI.Console")
require("GUI.Hotbar")
require("GUI.Inventory")             -- Inventory & character window (used by Core.Inventory)
require("GUI.BuildCatalog")
require("GUI.TextureModeHud")
require("GUI.WorldEditor")          -- Terrain editor panel (used by Core.WorldEditor)
require("GUI.MainMenu") / LoadingScreen / PauseMenu / SettingsMenu
require("GUI.DeviceEditor")          -- PortPicker and CodeTerminal
```

See [LunarUI](/lua/screen#lunarui) and [Commands](/lua/commands).
