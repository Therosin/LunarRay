# Replaying terrain movement

Run this from the repository root. The probe uses the assets in `package/Assets` and a hidden 960 × 540 Raylib window. Give it a separate test cache file.

```powershell
dotnet build tools/StreamingProbe -c Release -p:SkipPackageCopy=true
dotnet tools/StreamingProbe/bin/Release/net10.0/StreamingProbe.dll 20 0 9000 --gpu --motion --coverage --warmup --cache=artifacts/probe-terrain.bin
```

Run the second command again to measure reuse. A fresh cache filename gives a cold run. Omitting `--cache` disables disk persistence. The positional arguments are the horizontal chunk radius, flight length (unused by motion mode), and maximum setup frames.

With `--coverage`, the camera starts just above the terrain at X=24, Z=24. With `--warmup`, the probe waits for terrain publication and spawn coverage before measuring movement. A nonzero exit code indicates that the frame limit expired before readiness or the probe failed. Omit `--warmup` to draw during setup and start moving after the specified frame count regardless of coverage.

The probe makes one full turn over 240 frames, then turns again while moving 0.25 world units per frame along X. Both passes run terrain updates, visibility, opaque and translucent draws, and presentation. The frame measurement excludes the probe's pacing sleep. Compare average frame time and the 95th percentile alongside triangles, draw calls, uploads and published chunks. A low frame time with missing terrain can be misleading.

The full game also runs Lua, simulation, entities, lighting, shadow passes and UI. Use the in-game profiler to check the complete frame.
