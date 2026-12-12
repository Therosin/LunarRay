// Named structured Lua tables are declared here through attributes so the binding
// exporters can describe them without hand-written LuaLS definitions.
using LunarRay;

/// <summary>Options accepted by World.Raycast and World.RaycastFromCamera.</summary>
[LuaTableSchema("RaycastOptions", "Raycast filters; both are true when omitted.")]
[LuaTableField("includeTerrain", "boolean", Optional = true, Description = "Include terrain hits.")]
[LuaTableField("includeEntities", "boolean", Optional = true, Description = "Include entity hits.")]
internal static class RaycastOptionsSchema { }

/// <summary>The table returned by a successful world raycast; misses return nil.</summary>
[LuaTableSchema("RaycastHit", "A successful terrain or entity raycast hit.")]
[LuaTableField("kind", "'terrain'|'entity'", Description = "Which kind of target was hit.")]
[LuaTableField("distance", "number", Description = "Distance from the ray origin.")]
[LuaTableField("hitX", "number", Description = "World X of the hit point.")]
[LuaTableField("hitY", "number", Description = "World Y of the hit point.")]
[LuaTableField("hitZ", "number", Description = "World Z of the hit point.")]
[LuaTableField("normalX", "number", Description = "World X of the hit surface normal.")]
[LuaTableField("normalY", "number", Description = "World Y of the hit surface normal.")]
[LuaTableField("normalZ", "number", Description = "World Z of the hit surface normal.")]
[LuaTableField("entity", "EntityLuaHandle", Optional = true, Nullable = true, Description = "Hit entity; only for entity hits.")]
[LuaTableField("face", "'Top'|'Bottom'|'Left'|'Right'|'Front'|'Back'", Optional = true, Description = "Terrain face; only for terrain hits.")]
[LuaTableField("depth", "integer", Optional = true, Description = "Terrain node depth; only for terrain hits.")]
[LuaTableField("chunkX", "integer", Optional = true, Description = "Terrain chunk X; only for terrain hits.")]
[LuaTableField("chunkY", "integer", Optional = true, Description = "Terrain chunk Y; only for terrain hits.")]
[LuaTableField("chunkZ", "integer", Optional = true, Description = "Terrain chunk Z; only for terrain hits.")]
[LuaTableField("leafX", "number", Optional = true, Description = "Terrain leaf corner X; only for terrain hits.")]
[LuaTableField("leafY", "number", Optional = true, Description = "Terrain leaf corner Y; only for terrain hits.")]
[LuaTableField("leafZ", "number", Optional = true, Description = "Terrain leaf corner Z; only for terrain hits.")]
[LuaTableField("leafSize", "number", Optional = true, Description = "Terrain leaf size; only for terrain hits.")]
[LuaTableField("path", "integer[]", Optional = true, Description = "1-based terrain node path; only for terrain hits.")]
[LuaTableField("hitCellX", "integer", Optional = true, Description = "Voxel cell X; only for voxel entity hits.")]
[LuaTableField("hitCellY", "integer", Optional = true, Description = "Voxel cell Y; only for voxel entity hits.")]
[LuaTableField("hitCellZ", "integer", Optional = true, Description = "Voxel cell Z; only for voxel entity hits.")]
[LuaTableField("adjacentCellX", "integer", Optional = true, Description = "Adjacent voxel cell X; only for voxel entity hits.")]
[LuaTableField("adjacentCellY", "integer", Optional = true, Description = "Adjacent voxel cell Y; only for voxel entity hits.")]
[LuaTableField("adjacentCellZ", "integer", Optional = true, Description = "Adjacent voxel cell Z; only for voxel entity hits.")]
internal static class RaycastHitSchema { }
