---
title: Audio (2D/3D SFX, Music & Ambient)
description: Play VFS-backed 2D and 3D positional sound effects, streaming music, and crossfaded ambient loops with mix buses from Lua.
---

# Audio (`Audio.*`)

LunarRay includes a VFS-backed 2D/3D audio engine (`AudioManager`) powered by Raylib's
built-in `miniaudio` backend. All audio files load through the Assets VFS (`Assets/Audio/`),
working identically from loose folders and packaged `Assets.zip` archives.

## Mix buses & `[audio]` configuration

Five buses are supported out of the box: `master`, `sfx`, `music`, `ambient`, and `ui`.
Configure defaults under `[audio]` in `engine.toml` or adjust live from Lua:

```lua
Audio.SetBusVolume("master", 0.85)
Audio.SetBusVolume("music", 0.45)
Audio.SetMuted("ambient", true)
```

## 2D & 3D sound effects

Sounds are cached per VFS path with an 8-voice alias pool so rapid footsteps, block
placements, or UI clicks overlap cleanly without cutting each other off:

```lua
-- 2D UI or global SFX
Audio.Play("Audio/ui_click.wav", { volume = 0.7, pitch = 1.05, bus = "ui" })

-- 3D positional SFX (distance rolloff + stereo pan relative to active camera)
Audio.Play3D("Audio/switch_click.wav", x, y, z, {
  volume = 0.65,
  pitch = 1.1,
  pitchJitter = 0.05,
  minDistance = 2.0,
  maxDistance = 36.0,
  bus = "sfx",
})
```

## Streaming music & named ambient loops

```lua
Audio.PlayMusic("Audio/theme.ogg", { volume = 0.6, loop = true, fade = 1.0 })
Audio.StopMusic(0.8)

-- Layer or crossfade biome ambient channels by name
Audio.PlayAmbient("wind", "Audio/wind_loop.ogg", { volume = 0.4, fade = 1.2 })
Audio.StopAmbient("wind", 1.0)
```

## Starter audio pack

LunarRay ships 5 tiny procedural starter `.wav` files under `package/Assets/Audio/`
(`ui_click.wav`, `switch_click.wav`, `block_place.wav`, `block_break.wav`, `footstep.wav`)
wired opt-in by the bundled Lua `Switch` prefab and `GridBuilder`. Replace any file in
`Assets/Audio/` with your own `.wav`, `.ogg`, or `.mp3` assets.

Console helper: `audio [vol <bus> <0..1> | mute <bus> <on|off> | play <path> | stop]`.

## Troubleshooting: nothing plays

```lua
local st = Audio.GetState()
print(st.enabled, st.deviceReady, st.loadedSounds, st.activeMusic)
```

`Audio.GetState()` (`core/Audio/AudioManager.cs:551-565`) returns
`{ enabled, deviceReady, loadedSounds, activeMusic, activeAmbients, master,
sfx, music, ambient, ui }` (bus fields are current volumes).

- `enabled == false` or `deviceReady == false` — sounds cannot load yet; check
  `[audio]` config and that the platform audio device opened. `Play*` calls
  return `false` in this state rather than erroring.
- `loadedSounds` not increasing after a `Play` — the path did not resolve.
  Paths are VFS paths relative to `Assets/` (e.g. `"Audio/ui_click.wav"`), read
  through the Assets VFS, so a loose file or the packaged zip both work; a
  wrong case or a path outside `Assets/` fails silently (returns `false`).
  `Audio.Preload(path)` returning `true` is a quick existence check.
- Bus volume `0` or muted (`Audio.IsMuted(bus)`) — check with
  `Audio.GetBusVolume(bus)`.
