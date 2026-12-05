--[[
 Copyright (C) 2025 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

local spawnBiome = World.Biomes.GetAt(24, 24)
local spawnHeight = World.GetTerrainHeight(24, 24)
print(string.format("[test.lua] Spawn biome=%s, terrainHeight=%.2f", tostring(spawnBiome), spawnHeight))

Tasks.set_timeout(function()
    local chunks = World.GetActiveChunkCount()
    local tris = World.GetTriangleCount()
    print(string.format("[test.lua] Streaming warm-up: %d active chunks, %d triangles", chunks, tris))
end, 1500)
