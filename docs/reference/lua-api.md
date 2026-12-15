---
title: Lua API index
description: Curated index of Lua namespaces with a link to each owning detail page. For complete signatures see the detail page (and the generated binding catalog).
---

# Lua API index

This page is a **curated index**, not the full reference: each namespace links
to its owning detail page, which carries the complete signatures and runnable
examples. (An earlier version of this page claimed to list every call; that
was not true — treat the detail pages and the generated catalog as source of
truth.)

Generate the engine binding catalog yourself (headless; see
`Bindings.cs:336-346` for the exact CLI):

```powershell
package\LunarRay.exe --lua-bindings json --out $env:TEMP\lunar-audit-bindings.json --binding-scope all
```

> **Manual supplement — runtime-installed types.** The catalog is built from
> `[LuaBinding]` attributes. A few types are installed at runtime without
> attributes and may be absent or partial in the catalog: the `Animation()`
> builder/playback and `EntityAnimationHandle`, the `EntityEquipmentLuaHandle`
> (`ent.Equipment`), and `LuaCompositeMaterial` (`Materials.*`) — installed by
> `AnimationLuaBindings.Install` / `CompositeMaterialLuaBindings.Install`
> (`EntityManager.cs:1074-1075`). Their detail pages below are authoritative.

`ServerOnly(fn)` / `ClientOnly(fn)` return side-aware wrappers (both run in
standalone). Dedicated-server control: `Server.On/Off/ClearOwner`,
`Server.GetPlayers()`, `Server.GetPlayer(actorId)`, `Server.GetPlayerByPeer`,
`Server.Dispatch(name, ctx, decision?)`, `Server.RegisterCommand(name, handler, owner?)`
— see [Networking](/lua/networking).

## Namespaces → detail pages

| Namespace | Detail page | Headline calls |
|---|---|---|
| _(globals)_ | [Lua](/lua/) | `print`, `LogWarning/Error/Debug`, `require` |
| `Log` | [Files](/lua/files#logging) | `Log.OnMessage(fn) -> unsubscribe` |
| `Script` | [Files](/lua/files#loading-lua) | `LoadScript`, `ReloadScript`, `LoadScriptFolder(path, recursive?) -> { count, loaded, errors }` |
| `Game`, `Settings`, `Save` | [Lifecycle](/lua/lifecycle) | `Game.GetState/LoadWorld/ConnectServer/SaveWorld/ReturnToMenu`, `Settings.Get/Set/Save/Reset`, `Save.SaveWorld/LoadWorld/NewGame/OnWorldLoaded` |
| `FS`, VFS handles | [Files](/lua/files) | `FS.Exists/ReadAllText/WriteAllText/List/GetFileInfo/MountVFS/UseVFS`; VFS: `Exists/ReadAllText/ReadAllBytes/OpenRead/GetFileInfo/EnumerateFiles/List` + `Name`/`IsReadOnly`/`LoadMode` |
| `Assets` | [Files](/lua/files#packaged-assets-assets) | `List/ReadAllText/LoadYaml/LoadJson/LoadToml/*Into/ToLua/SetVFS` |
| `World`, `World.Edit`, `World.Props`, `World.Preview`, `World.Anchors` | [World](/lua/world) | terrain queries, `World.Edit.*` (note `Inspect(hit)` takes a hit table), props, preview, anchors |
| `Atmosphere`, `Lighting` | [Atmosphere](/lua/atmosphere) | time/sun/sky/fog/shadows; `Lighting.CreatePointLight/Get/GetAll/Count/Clear` |
| `Audio` | [Audio](/lua/audio) | `Play/Play3D/PlayMusic/PlayAmbient`, buses, `Audio.GetState() -> { enabled, deviceReady, … }` |
| `PlayerData` | [PlayerData](/lua/playerdata) | `Get/Set/Patch/Delete/Has/ListActors/ListSections/OnChanged`, plus `Transfer(fromActor, toActor, section, resource, amount)` and `NormalizeActorId(actorId)` |
| `Entities`, entity handle | [Entities](/lua/entities), [Animation](/lua/animation), [Equipment](/lua/equipment), [Materials](/lua/materials) | `Spawn/Destroy/Get/QueryRadius/…`; handle: visual overrides, `SetVisualMaterial/GetVisualMaterial`, `.Animation`, `.Equipment` |
| `Animation`, playback, `ent.Animation` | [Animation](/lua/animation) | builder `:tween/:moveTo/:parallel/:clip/:wait/:loop/:reverse/:call/:run(ctx, {replace})`, playback `Pause/Resume/SetSpeed/GetSpeed/GetElapsed/GetDuration/Cancel/Seek/IsPlaying`, skeletal `Play/PlayClip/Stop/StopTimelines/SetSpeed/SetBoneMap/GetState/GetClip/IsPlaying` |
| `ent.Equipment` | [Equipment](/lua/equipment) | `Wear/RemoveClothing/ClearClothing/GetClothing`, `Equip/Unequip/ClearEquipment/GetEquipped` |
| `Materials` | [Materials](/lua/materials) | `Materials.Create(options)`, `Materials.LayeredKey(layers, face?)`; material `:WithChannel/:WithTint/:WithOpacity`, `.Albedo/.Normal/.Specular/.Emissive/.Opacity/.Red/.Green/.Blue/.Alpha` |
| `Brushes` | [Entities](/lua/entities) | `Count/GetAll/GetQuickSlots/Resolve/Register`, `Brushes.GetRevision() -> int` |
| `Access` | [Entities](/lua/entities) | `Can/GetOwner/SetOwner/GetGroup/SetGroup/Grant/Revoke/SetDefault/SetPolicy/ClearPolicy` |
| `IO`, `IO.WireOverlay` | [IO](/lua/io) | ports/wires/subscriptions/publish, overlay show/clear |
| `Sandbox`, `memory.*` | [Sandbox](/lua/sandbox) | `Create/Get/Destroy/Count/TickAll`; VM memory `memory.get/set/delete/clear/count` |
| `Player` | [Player](/lua/player) | fields incl. `stamina`, `stamina_max`, `stamina_regen`; `move_and_slide`, `move_noclip`, `sample_ground_y`, `GetStamina()`, `RefillStamina()`, `ConfigureResources(...)` |
| `Input`, `KeyBindingManager` | [Input](/lua/input) | bindings, `IsDown/WasPressed/IsPressed` (alias), `WasReleased`, press/hold/release actions, `Input.UnregisterAction(action)` (all three handler kinds), `BindKey*`, `Input.Suppress.*` |
| `Screen`, `Screen.Draw`, `Screen.Cursor` | [Screen](/lua/screen) | drawing, projection, clipboard, `OnDraw`, cursor tokens, `AddRoot/RemoveRoot/ClearRoots/RootCount`, `PushDismissCapture` |
| `GUI.Components.*` | [UI components](/lua/ui-components) | `Theme/Badge/ActionBar/SelectableCard/SlotGrid/ItemSlot/ItemIcon/StatBar/Modal/TabBar/SearchList/ToastFeed/Tooltip/InteractPrompt` |
| `Tasks` | [Timers](/lua/tasks) | `set_timeout/set_interval/on_frame/cancel` |
| `Conditions`, observers | [State](/lua/state#conditions) | `Observe/On/Once/Remove/Is/Has/Changed/Reset/EvaluateNow/HandlerCount/Snapshot/Count/GetInterval/SetInterval/Create`; observer handle: `IntervalMs`/`Count` are **properties** |
| `GameKeys`, key handle | [State](/lua/state#gamekeys) | `Create/Get/GetById/Has/List`; `:GetValue/:SetValue/:Burn/:Consume/:OnChanged/…` |
| `Tokens`, token handle | [State](/lua/state#tokens) | `Create/Get/Has/List`; `:Acquire/:Use/:IsActive/:GetCount/:GetClaims/:ReleaseAll/:On*` |
| `ServerPlayerHandle` | [Networking](/lua/networking), [Gameplay systems](/lua/gameplay-systems) | `GetStamina()`, `GetMaxStamina()`, `RefillStamina()`, `ConfigureResources(maxStamina, staminaRegen, moveSpeedScale, jumpHeightScale)` |
| Net | [Networking](/lua/networking) | `IsServer/IsClient/IsDedicated`, `Interact`, `EditTerrain/EditTerrainOp`, channels, `Expose/BindEntity` |
| `Server` | [Networking](/lua/networking#server-event-subscriptions) | `On/Off/ClearOwner/GetPlayers/GetPlayer/GetPlayerByPeer/Dispatch/RegisterCommand` |
| `Core.*` (Lua modules) | [Gameplay systems](/lua/gameplay-systems), [Progression](/lua/progression) | `Core.Session/Stats/Vitals/StatusEffects/Stamina/Interaction/Harvesting/Crafting/Containers/Loot/Items/Inventory/Hotbar/Progression/Engineering/Fieldwork/Build*/WorldEditor/Devices/Command*` |
| `Commands` (`Core.Command*`) | [Commands](/lua/commands) | `Command {…}`, `Manager.Register/Unregister/Find/List/Execute`, `GUI.Console` |
| Content script context | [Block events](/lua/block-events) | `ctx.*` fields, `:Log/:GetNeighbor/:SetBlock/:SetCover/:Schedule/…` |

## New-page entries (added in this restructure)

- `Materials.Create(options)` / `Materials.LayeredKey(layers, face?)` — [Materials](/lua/materials)
- `Brushes.GetRevision()` — revision counter that changes when the palette changes
- `PlayerData.Transfer(fromActor, toActor, section, resource, amount)`,
  `PlayerData.NormalizeActorId(actorId)` — [PlayerData](/lua/playerdata)
- `Input.UnregisterAction(action)`, `Input.IsPressed(...)` (alias of `WasPressed`) — [Input](/lua/input)
- `memory.count()` (with `memory.get/set/delete/clear`) — [Sandbox](/lua/sandbox)
- VFS members `OpenRead`, `IsReadOnly`, `LoadMode` (plus `Name`) — [Files](/lua/files)
- `EntityLuaHandle`: `.Animation` / `.Equipment` handles, `SetVisualMaterial/GetVisualMaterial` — [Animation](/lua/animation), [Equipment](/lua/equipment), [Materials](/lua/materials)
- Player stamina fields `Player.stamina/stamina_max/stamina_regen` and methods — [Player](/lua/player)
- `ServerPlayerHandle` stamina: `GetStamina/GetMaxStamina/RefillStamina/ConfigureResources` — [Gameplay systems](/lua/gameplay-systems)
- New detail pages: [Animation](/lua/animation), [Equipment](/lua/equipment),
  [Materials](/lua/materials), [Gameplay systems](/lua/gameplay-systems),
  [UI components](/lua/ui-components)

See also [Screen & LunarUI](/lua/screen) and [Commands](/lua/commands).
