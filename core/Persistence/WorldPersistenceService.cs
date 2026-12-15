/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Rendering;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.Persistence;

public sealed class SavedStreamingAnchor
{
    public string Id { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public int RadiusChunks { get; set; } = 1;
    public string Owner { get; set; } = "script";
}

public sealed class SavedWorldMetadata
{
    public int FormatVersion { get; set; } = 1;
    public string WorldId { get; set; } = "default";
    public int Seed { get; set; } = 183694;
    public int WorldHeight { get; set; } = 256;
    public float SeaLevel { get; set; } = 85f;
    public int ChunkDepth { get; set; } = 4;
    public int BiomeRegionSize { get; set; } = 256;
    public bool OrganicBiomeBlending { get; set; } = true;
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
    public double WorldTimeSeconds { get; set; }
    public SavedPlayerState? Player { get; set; }
    public SavedAtmosphereState? Atmosphere { get; set; }
    public List<SavedStreamingAnchor>? Anchors { get; set; }
}

/// <summary>
/// Delta-only persistence for procedurally scattered biome props: only harvested/removed prop IDs
/// are stored, so untouched forests serialize no file at all.
/// </summary>
public sealed class SavedPropDeltas
{
    public int FormatVersion { get; set; } = 1;
    public List<string> RemovedPropIds { get; set; } = [];
}

public sealed class SavedPlayerState
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Yaw { get; set; }
    public float Pitch { get; set; }
    public bool IsFlying { get; set; }
}

public sealed class SerializedIOValue
{
    public string Kind { get; set; } = "nil";
    public bool? Bool { get; set; }
    public double? Number { get; set; }
    public string? String { get; set; }
    public List<SerializedIOTableEntry>? Entries { get; set; }

    public static SerializedIOValue FromIOValue(IOValue value)
    {
        return value.Kind switch
        {
            IOValueKind.Boolean => new SerializedIOValue { Kind = "bool", Bool = value.BoolValue },
            IOValueKind.Number => new SerializedIOValue { Kind = "number", Number = value.NumberValue },
            IOValueKind.String => new SerializedIOValue { Kind = "string", String = value.StringValue },
            IOValueKind.Table => new SerializedIOValue
            {
                Kind = "table",
                Entries = value.TableEntries?
                    .Select(static kv => new SerializedIOTableEntry
                    {
                        KeyKind = kv.Key.Kind switch
                        {
                            IOValueKind.Number => "number",
                            IOValueKind.Boolean => "bool",
                            _ => "string",
                        },
                        KeyString = kv.Key.Kind == IOValueKind.String ? kv.Key.StringKey : null,
                        KeyNumber = kv.Key.Kind == IOValueKind.Number ? kv.Key.NumberKey : null,
                        KeyBool = kv.Key.Kind == IOValueKind.Boolean ? kv.Key.BoolKey : null,
                        Value = FromIOValue(kv.Value),
                    })
                    .ToList() ?? [],
            },
            _ => new SerializedIOValue { Kind = "nil" },
        };
    }

    public IOValue ToIOValue()
    {
        return Kind switch
        {
            "bool" => IOValue.FromBool(Bool == true),
            "number" => IOValue.FromNumber(Number ?? 0.0),
            "string" => IOValue.FromString(String ?? string.Empty),
            "table" => BuildTable(),
            _ => IOValue.Nil,
        };
    }

    private IOValue BuildTable()
    {
        var dict = new Dictionary<IOTableKey, IOValue>();
        if (Entries is not null)
        {
            foreach (var e in Entries)
            {
                var key = e.KeyKind switch
                {
                    "number" => IOTableKey.FromNumber(e.KeyNumber ?? 0.0),
                    "bool" => IOTableKey.FromBool(e.KeyBool == true),
                    _ => IOTableKey.FromString(e.KeyString ?? string.Empty),
                };
                dict[key] = e.Value?.ToIOValue() ?? IOValue.Nil;
            }
        }
        return IOValue.FromTable(dict);
    }
}

public sealed class SerializedIOTableEntry
{
    public string KeyKind { get; set; } = "string";
    public string? KeyString { get; set; }
    public double? KeyNumber { get; set; }
    public bool? KeyBool { get; set; }
    public SerializedIOValue? Value { get; set; }
}

/// <summary>
/// Unified, portable persistence orchestrator for LunarRay worlds, modified chunks (.lrch),
/// entities, voxel grids, IO networks, sandboxed programmable blocks, GameKeys, and
/// immutable <c>Assets/InitialData/</c> VFS distribution.
/// </summary>
public sealed class WorldPersistenceService
{
    private static readonly Logger _logger = new("WorldPersistence");
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _chunkIoLock = new();
    private readonly string _initialDataPrefix;
    private readonly Func<VirtualFileSystem?> _assetsVfsProvider;

    private OctreeChunkStreamer? _streamer;
    private EntityManager? _entities;
    private IONetworkManager? _io;
    private WireOverlayRenderer? _wireOverlay;
    private SandboxManager? _sandboxes;
    private PlayerNode? _player;
    private PlayerDataStore? _playerData;
    private AtmosphereManager? _atmosphere;
    private PointLightManager? _pointLights;
    private BiomePropManager? _props;
    private GameKeyRegistry? _gameKeys;
    private LuaState? _lua;
    private WorldStartupOptions? _defaultWorldOptions;
    private WorldStartupOptions? _worldOptions;

    public WorldStartupOptions? ActiveWorldOptions => _worldOptions;

    public string DataDirectory { get; }
    /// <summary>
    /// Opt-in switch for the world-scoped persistent product cache. Hosts that never set it keep it
    /// off: the service must not open a default-sized cache on behalf of a host (for example a
    /// dedicated server) that never asked for one.
    /// </summary>
    public bool PersistentCacheEnabled { get; set; }
    /// <summary>Disk budget for the world-scoped cache; a non-positive budget also keeps it closed.</summary>
    public long PersistentCacheBudgetBytes { get; set; } = 1024L * 1024 * 1024;
    public string WorldId { get; private set; }
    public double OfflineCatchupMaxSeconds { get; set; } = 86400.0;
    public event Action<string, bool>? OnWorldLoaded;

    private readonly List<(long Id, Closure Callback)> _luaWorldLoadedListeners = [];
    private long _nextWorldLoadedListenerId;
    public string InitialDataPrefix => _initialDataPrefix;
    public string ActiveWorldDirectory => GetWorldDirectory(WorldId);

    public WorldPersistenceService(
        string dataDirectory,
        string worldId = "default",
        string initialDataPrefix = "InitialData",
        Func<VirtualFileSystem?>? assetsVfsProvider = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("Data directory cannot be empty.", nameof(dataDirectory));

        DataDirectory = Path.GetFullPath(dataDirectory);
        WorldId = SanitizeWorldId(worldId);
        _initialDataPrefix = NormalizePrefix(initialDataPrefix);
        _assetsVfsProvider = assetsVfsProvider ?? (() => LuaFSBinder.UseVFS("assets"));

        Directory.CreateDirectory(DataDirectory);
    }

    public static string SanitizeWorldId(string? worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId))
            return "default";

        var cleaned = new string(worldId.Trim().Where(static c =>
            char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.').ToArray());

        cleaned = cleaned.Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Contains("..", StringComparison.Ordinal))
            return "default";

        return cleaned;
    }

    public string GetWorldDirectory(string worldId)
        => Path.Combine(DataDirectory, "worlds", SanitizeWorldId(worldId));

    private string GetPersistentCachePath(string worldId)
        => Path.Combine(GetWorldDirectory(worldId), "cache.bin");

    public string GetWorldMetadataPath(string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "world.json");

    public string GetChunkFilePath(OctreeChunkCoord coord, string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "chunks", $"c_{coord.X}_{coord.Y}_{coord.Z}.lrch");

    public string GetGridFilePath(string entityId, string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "grids", $"{SanitizeFileSegment(entityId)}.lrch");

    public string GetEntitiesPath(string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "entities.json");

    public string GetIOPath(string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "io.json");

    public string GetSandboxesPath(string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "sandboxes.json");

    public string GetPropDeltasPath(string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "prop_deltas.json");

    public bool ScopeGameKeysToWorld { get; set; }

    public string GetGameKeysPath()
        => Path.Combine(ScopeGameKeysToWorld ? GetWorldDirectory(WorldId) : DataDirectory, "game_keys.json");

    /// <summary>Preserve legacy dedicated-server keys when opening an existing world for the first time.</summary>
    public void ImportLegacyGameKeys(string? worldId = null)
    {
        string targetWorldId = worldId ?? WorldId;
        string legacy = Path.Combine(DataDirectory, "game_keys.json");
        string target = Path.Combine(ScopeGameKeysToWorld ? GetWorldDirectory(targetWorldId) : DataDirectory, "game_keys.json");
        if (ScopeGameKeysToWorld && File.Exists(GetWorldMetadataPath(targetWorldId)) && !File.Exists(target) && File.Exists(legacy))
            OctreeBinaryCodec.WriteBytesAtomic(target, File.ReadAllBytes(legacy));
    }

    public string GetPlayersDirectory(string? worldId = null)
        => Path.Combine(GetWorldDirectory(worldId ?? WorldId), "players");

    public void BindRuntime(
        OctreeChunkStreamer? streamer,
        EntityManager? entities,
        IONetworkManager? io,
        SandboxManager? sandboxes,
        PlayerNode? player,
        GameKeyRegistry? gameKeys,
        LuaState? lua,
        WireOverlayRenderer? wireOverlay = null,
        WorldStartupOptions? worldOptions = null,
        PlayerDataStore? playerData = null,
        AtmosphereManager? atmosphere = null,
        PointLightManager? pointLights = null,
        BiomePropManager? props = null)
    {
        _streamer = streamer;
        _entities = entities;
        _io = io;
        _sandboxes = sandboxes;
        _player = player;
        _gameKeys = gameKeys;
        _lua = lua;
        _wireOverlay = wireOverlay;
        _playerData = playerData;
        _atmosphere = atmosphere;
        _pointLights = pointLights;
        _props = props;
        _defaultWorldOptions ??= worldOptions;
        _worldOptions = worldOptions;

        if (_streamer is not null)
        {
            _streamer.ChunkPersistenceLoader = TryLoadChunk;
            _streamer.ChunkPersistenceSaver = SaveChunk;
        }
    }

    public void SetWorldStartupOptions(WorldStartupOptions options)
    {
        _defaultWorldOptions ??= options;
        _worldOptions = options;
    }

    // ==================== Assets/InitialData Materialization ====================

    public bool HasInitialData()
    {
        var vfs = _assetsVfsProvider();
        if (vfs is null || string.IsNullOrEmpty(_initialDataPrefix))
            return false;

        string prefix = _initialDataPrefix + "/";
        return vfs.EnumerateFiles(prefix).Any();
    }

    /// <summary>
    /// Materializes files from <c>Assets/InitialData/</c> (loose or Assets.zip) into <see cref="DataDirectory"/>.
    /// When <paramref name="overwriteExisting"/> is false, existing files in <see cref="DataDirectory"/> are never overwritten.
    /// When <paramref name="scopedWorldId"/> is specified, only files belonging to <c>worlds/&lt;scopedWorldId&gt;/</c>
    /// and non-world root files are overwritten so other saved worlds are never clobbered.
    /// </summary>
    public int MaterializeInitialData(bool overwriteExisting = false, string? scopedWorldId = null)
    {
        var vfs = _assetsVfsProvider();
        if (vfs is null || string.IsNullOrEmpty(_initialDataPrefix))
            return 0;

        string prefix = _initialDataPrefix + "/";
        string? allowedWorldPrefix = string.IsNullOrWhiteSpace(scopedWorldId)
            ? null
            : $"worlds/{SanitizeWorldId(scopedWorldId)}/";
        int copied = 0;

        foreach (var vpath in vfs.EnumerateFiles(prefix))
        {
            string normalized = vpath.Replace('\\', '/');
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string relPath = normalized.Substring(prefix.Length).TrimStart('/');
            if (string.IsNullOrWhiteSpace(relPath) || relPath.Contains("..", StringComparison.Ordinal))
                continue;

            string targetPath = Path.GetFullPath(Path.Combine(DataDirectory, relPath.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsInsideDirectory(targetPath, DataDirectory))
                continue;

            bool isOtherWorldFile = allowedWorldPrefix is not null
                && relPath.StartsWith("worlds/", StringComparison.OrdinalIgnoreCase)
                && !relPath.StartsWith(allowedWorldPrefix, StringComparison.OrdinalIgnoreCase);

            bool allowOverwrite = overwriteExisting && !isOtherWorldFile;
            if (!allowOverwrite && File.Exists(targetPath))
                continue;

            byte[] bytes = vfs.ReadAllBytes(vpath);
            OctreeBinaryCodec.WriteBytesAtomic(targetPath, bytes);
            copied++;
        }

        if (copied > 0)
            _logger.LogInfo($"Materialized {copied} file(s) from Assets/{_initialDataPrefix}/ into '{DataDirectory}' (overwrite={overwriteExisting}).");

        return copied;
    }

    /// <summary>
    /// Ensures <c>Assets/InitialData/</c> is materialized once on first boot into an uninitialized world
    /// (when <c>world.json</c> does not yet exist). Never overwrites an existing player save.
    /// </summary>
    public int EnsureInitialDataOnFirstBoot()
    {
        if (File.Exists(GetWorldMetadataPath()))
            return 0;

        return MaterializeInitialData(overwriteExisting: false);
    }

    // ==================== World Metadata ====================

    public SavedWorldMetadata? TryReadWorldMetadata(string? worldId = null)
    {
        string path = GetWorldMetadataPath(worldId);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<SavedWorldMetadata>(File.ReadAllText(path), JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to read world metadata '{path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Applies persisted world generation parameters from <c>world.json</c> (if present) so
    /// untouched procedural chunks always match saved modified chunks.
    /// </summary>
    public WorldStartupOptions ApplySavedWorldMetadata(WorldStartupOptions defaults)
    {
        var meta = TryReadWorldMetadata();
        if (meta is null)
            return defaults;

        int chunkDepth = Math.Clamp(meta.ChunkDepth, 2, 6);
        int chunkRes = 1 << chunkDepth;
        int worldHeight = GameBootConfig.NormalizeWorldHeight(meta.WorldHeight, chunkRes);
        float seaLevel = Math.Clamp(meta.SeaLevel, 4f, worldHeight - 32f);

        return new WorldStartupOptions
        {
            Biomes = defaults.Biomes,
            BiomeSeed = meta.Seed,
            BiomeRegionSize = Math.Clamp(meta.BiomeRegionSize, 64, 1024),
            WorldHeight = worldHeight,
            SeaLevel = seaLevel,
            ChunkDepth = chunkDepth,
            ChunkResolution = chunkRes,
            CellSize = defaults.CellSize,
            LoadRadius = defaults.LoadRadius,
            MinStreamChunkY = defaults.MinStreamChunkY,
            MaxStreamChunkY = Math.Max(3, (worldHeight / chunkRes) - 1),
            TerrainQuantizationLevel = defaults.TerrainQuantizationLevel,
            UseOrganicBiomeBlending = meta.OrganicBiomeBlending,
            EnableMultiChunkStreaming = defaults.EnableMultiChunkStreaming,
            EnableBiomeGenerationScaffold = defaults.EnableBiomeGenerationScaffold,
        };
    }

    public IReadOnlyList<string> ListWorlds()
    {
        string worldsRoot = Path.Combine(DataDirectory, "worlds");
        if (!Directory.Exists(worldsRoot))
            return [];

        return Directory.EnumerateDirectories(worldsRoot)
            .Select(Path.GetFileName)
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n!)
            .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // ==================== Chunk Persistence ====================

    public EditableOctreeWorld? TryLoadChunk(OctreeChunkCoord coord)
    {
        string path = GetChunkFilePath(coord);
        lock (_chunkIoLock)
        {
            if (!File.Exists(path))
                return null;

            try
            {
                return OctreeBinaryCodec.LoadFromFile(path);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Failed to load persisted chunk {coord} from '{path}': {ex.Message}");
                return null;
            }
        }
    }

    public void SaveChunk(OctreeChunkCoord coord, EditableOctreeWorld world)
    {
        if (world is null)
            return;

        string path = GetChunkFilePath(coord);
        lock (_chunkIoLock)
        {
            OctreeBinaryCodec.SaveToFileAtomic(path, world);
        }
    }

    // ==================== GameKeys Persistence ====================

    public void SaveGameKeys(GameKeyRegistry? registry = null)
    {
        var reg = registry ?? _gameKeys;
        if (reg is null)
            return;

        var snapshots = reg.ExportSnapshots();
        var doc = new SavedGameKeysFile
        {
            FormatVersion = 1,
            Keys = snapshots.Select(static s => new SavedGameKeyEntry
            {
                Id = s.Id,
                Name = s.Name,
                Description = s.Description,
                State = s.State.ToString(),
                Value = s.State == GameKeyState.Consumed ? null : s.Value,
            }).ToList(),
        };

        OctreeBinaryCodec.WriteTextAtomic(GetGameKeysPath(), JsonSerializer.Serialize(doc, JsonOpts));
    }

    public int LoadGameKeys(GameKeyRegistry? registry = null)
    {
        var reg = registry ?? _gameKeys;
        if (reg is null)
            return 0;

        string path = GetGameKeysPath();
        if (!File.Exists(path))
            return 0;

        try
        {
            var doc = JsonSerializer.Deserialize<SavedGameKeysFile>(File.ReadAllText(path), JsonOpts);
            if (doc?.Keys is null)
                return 0;

            int count = 0;
            foreach (var entry in doc.Keys)
            {
                if (string.IsNullOrWhiteSpace(entry.Name))
                    continue;

                var state = Enum.TryParse<GameKeyState>(entry.State, ignoreCase: true, out var parsed)
                    ? parsed
                    : GameKeyState.Normal;
                object? val = state == GameKeyState.Consumed ? null : ConvertJsonElementToPlainObject(entry.Value);
                reg.RestoreSnapshot(new GameKeySnapshot(
                    entry.Id ?? GameKey.ComputeDeterministicId(entry.Name),
                    entry.Name,
                    entry.Description ?? string.Empty,
                    state,
                    val));
                count++;
            }
            return count;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to load GameKeys from '{path}': {ex.Message}");
            return 0;
        }
    }

    // ==================== Full World Save / Load / NewGame ====================

    /// <summary>Raised right before capturing world metadata/player state and flushing chunks to disk.</summary>
    public event Action? BeforeSave;
    public event Action<bool, string?>? AfterSave;
    private bool _saving;

    public bool SaveWorld(out string? error)
    {
        error = null;
        if (_saving)
        {
            error = "A world save is already in progress.";
            return false;
        }
        _saving = true;
        try
        {
            BeforeSave?.Invoke();
            Directory.CreateDirectory(ActiveWorldDirectory);

            // 1. Flush unsaved edited chunks
            int savedChunks = _streamer?.FlushUnsavedChunks(SaveChunk) ?? 0;

            // 2. Save world metadata + player snapshot
            var existingMeta = TryReadWorldMetadata();
            var opts = _worldOptions;
            var meta = new SavedWorldMetadata
            {
                FormatVersion = 1,
                WorldId = WorldId,
                Seed = opts?.BiomeSeed ?? existingMeta?.Seed ?? 183694,
                WorldHeight = opts?.WorldHeight ?? existingMeta?.WorldHeight ?? 256,
                SeaLevel = opts?.SeaLevel ?? existingMeta?.SeaLevel ?? 85f,
                ChunkDepth = opts?.ChunkDepth ?? existingMeta?.ChunkDepth ?? 4,
                BiomeRegionSize = opts?.BiomeRegionSize ?? existingMeta?.BiomeRegionSize ?? 256,
                OrganicBiomeBlending = opts?.UseOrganicBiomeBlending ?? existingMeta?.OrganicBiomeBlending ?? true,
                SavedUtc = DateTime.UtcNow,
                Player = _player is not null
                    ? new SavedPlayerState
                    {
                        X = _player.Position.X,
                        Y = _player.Position.Y,
                        Z = _player.Position.Z,
                        Yaw = _player.Yaw,
                        Pitch = _player.Pitch,
                        IsFlying = _player.ScriptContext?.is_flying ?? false,
                    }
                    : existingMeta?.Player,
                WorldTimeSeconds = _streamer?.WorldTimeSeconds ?? existingMeta?.WorldTimeSeconds ?? 0.0,
                Atmosphere = _atmosphere?.ExportState() ?? existingMeta?.Atmosphere,
                Anchors = _streamer?.GetPersistentAnchors()
                    .Select(static a => new SavedStreamingAnchor
                    {
                        Id = a.Id,
                        X = a.Position.X,
                        Y = a.Position.Y,
                        Z = a.Position.Z,
                        RadiusChunks = a.RadiusChunks,
                        Owner = a.Owner,
                    })
                    .ToList(),
            };
            OctreeBinaryCodec.WriteTextAtomic(GetWorldMetadataPath(), JsonSerializer.Serialize(meta, JsonOpts));

            // 3. Save entities + voxel grids
            int savedEntities = SaveEntitiesInternal();

            // 3b. Save delta-only biome prop edits (harvested/removed procedural props)
            int savedProps = SavePropDeltasInternal();

            // 4. Save IO ports, latched outputs, wires, subscriptions, silenced channels
            int savedWires = SaveIOInternal();

            // 5. Save sandboxes (source, budgets, persistent memory)
            int savedSandboxes = SaveSandboxesInternal();

            // 6. Save per-actor PlayerData (inventory, stats, hotbar, equipment, custom Lua sections)
            int savedProfiles = SavePlayerDataInternal();

            // 7. Save GameKeys
            SaveGameKeys();

            _logger.LogInfo($"Saved world '{WorldId}' (chunks={savedChunks}, entities={savedEntities}, props={savedProps}, wires={savedWires}, sandboxes={savedSandboxes}, actorProfiles={savedProfiles}).");
            AfterSave?.Invoke(true, null);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError($"SaveWorld('{WorldId}') failed: {ex.Message}");
            AfterSave?.Invoke(false, error);
            return false;
        }
        finally { _saving = false; }
    }

    public bool LoadWorld(string? worldId, out string? error, bool reloadChunks = true)
        => LoadWorldCore(worldId, out error, reloadChunks, isNewGame: false);

    /// <summary>
    /// Persists only harvested/removed procedural prop IDs. Deletes the file entirely when no deltas exist
    /// so untouched forests cost zero bytes on disk.
    /// </summary>
    private int SavePropDeltasInternal()
    {
        if (_props is null)
            return 0;

        var ids = _props.ExportRemovedPropIds();
        string path = GetPropDeltasPath();
        if (ids.Count == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return 0;
        }

        var doc = new SavedPropDeltas { RemovedPropIds = ids };
        OctreeBinaryCodec.WriteTextAtomic(path, JsonSerializer.Serialize(doc, JsonOpts));
        return ids.Count;
    }

    /// <summary>
    /// Entities converted from procedural props carry a <c>prop_delta:&lt;id&gt;</c> tag. Re-applying
    /// those removals on load keeps entities.json and prop_deltas.json recoverable as one logical
    /// commit even if the delta file write failed after the entity write.
    /// </summary>
    private void ReconcilePropConversionTags()
    {
        if (_props is null || _entities is null)
            return;

        foreach (var ent in _entities.GetAll())
        {
            foreach (var tag in ent.Tags)
            {
                if (!tag.StartsWith(BiomePropManager.ConversionTagPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                string propId = tag[BiomePropManager.ConversionTagPrefix.Length..];
                if (!string.IsNullOrWhiteSpace(propId))
                    _props.RemoveProp(propId);
            }
        }
    }

    private bool TryReadPropDeltas(string worldId, out List<string> removedIds, out string? error)
    {
        removedIds = [];
        error = null;
        if (_props is null)
            return true;

        string path = GetPropDeltasPath(worldId);
        if (!File.Exists(path))
            return true;

        try
        {
            var doc = JsonSerializer.Deserialize<SavedPropDeltas>(File.ReadAllText(path), JsonOpts);
            if (doc?.RemovedPropIds is { Count: > 0 })
                removedIds = doc.RemovedPropIds.Where(static id => !string.IsNullOrWhiteSpace(id)).ToList();
            return true;
        }
        catch (Exception ex)
        {
            // Never treat an unreadable delta file as "no removals": a later autosave would
            // delete it and harvested props would regenerate over their conversion entities.
            _logger.LogError($"Failed to load prop deltas '{path}': {ex.Message}");
            error = $"prop_deltas.json for world '{worldId}' could not be read; load aborted to avoid losing harvested-prop deltas.";
            return false;
        }
    }

    private bool LoadWorldCore(string? worldId, out string? error, bool reloadChunks, bool isNewGame)
    {
        error = null;
        if (_saving) { error = "Cannot switch worlds during a save."; return false; }
        try
        {
            string targetWorldId = string.IsNullOrWhiteSpace(worldId) ? WorldId : SanitizeWorldId(worldId);

            // Validate prop deltas before clearing or mutating any runtime state, so a failed
            // read leaves the previous world (and WorldId) intact for autosave.
            if (!TryReadPropDeltas(targetWorldId, out var propDeltas, out var deltaError))
            {
                error = deltaError;
                return false;
            }

            // Stage the legacy key import for the target world before committing WorldId, so a
            // failed import leaves the previous world (and WorldId) intact for autosave.
            if (!isNewGame)
                ImportLegacyGameKeys(targetWorldId);

            // The cache handle is intentionally left open until this load commits: a load that fails
            // validation must not leave the session running without persistence. It is detached at
            // the commit point below, before the new world's cache is requested.

            WorldId = targetWorldId;

            // Clear transient runtime state cleanly before restoring
            _wireOverlay?.Clear();
            _sandboxes?.ClearAll();
            _io?.ClearAll();
            _entities?.ClearAll();
            _pointLights?.Clear();
            _playerData?.ClearAll();

            // Reset cached procedural props and apply this world's validated delta-only prop edits
            _props?.InvalidateChunkCache();
            _props?.RestoreRemovedPropIds(propDeltas);

            // Restore GameKeys
            if (_gameKeys is not null && (ScopeGameKeysToWorld || File.Exists(GetGameKeysPath())))
            {
                _gameKeys.ClearAll();
                LoadGameKeys(_gameKeys);
            }

            // Restore per-actor PlayerData
            LoadPlayerDataInternal();

            // Resolve and apply the target world's full generation configuration (seed, height, sea level,
            // chunk depth, biome region size, organic blending) so untouched terrain and subsequent autosaves
            // match the target world rather than retaining the startup world's settings.
            var meta = TryReadWorldMetadata();
            var resolvedOptions = ApplySavedWorldMetadata(_defaultWorldOptions ?? _worldOptions ?? new WorldStartupOptions());
            _worldOptions = resolvedOptions;

            // The world change is committed: WorldId and the generation options now describe the
            // target world. Detach the previous world's cache before any chunk is regenerated or any
            // product requested, so nothing produced for the new world can still be appended to the
            // previous world's cache.bin.
            _streamer?.ClosePersistentProductStore();

            // Reload terrain chunks from disk / generator (invalidating any in-flight jobs via epoch bump)
            if (reloadChunks)
                _streamer?.ReloadAllChunksFromPersistence(resolvedOptions);

            if (meta?.Player is not null && _player is not null)
            {
                _player.Position = new Vector3(meta.Player.X, meta.Player.Y, meta.Player.Z);
                _player.Yaw = meta.Player.Yaw;
                _player.Pitch = meta.Player.Pitch;
                if (_player.ScriptContext is not null)
                    _player.ScriptContext.is_flying = meta.Player.IsFlying;
            }
            if (_atmosphere is not null)
            {
                _atmosphere.RestoreState(meta?.Atmosphere);
            }
            if (_streamer is not null)
            {
                double rawOffline = !isNewGame && meta is not null && meta.SavedUtc != default
                    ? Math.Max(0.0, (DateTime.UtcNow - meta.SavedUtc.ToUniversalTime()).TotalSeconds)
                    : 0.0;
                double cap = OfflineCatchupMaxSeconds;
                double appliedCatchup = !isNewGame
                    ? (cap < 0.0 ? rawOffline : (cap == 0.0 ? 0.0 : Math.Min(rawOffline, cap)))
                    : 0.0;
                _streamer.OfflineElapsedSeconds = rawOffline;
                _streamer.AppliedOfflineCatchupSeconds = appliedCatchup;
                _streamer.WorldTimeSeconds = !isNewGame
                    ? (Math.Max(0.0, meta?.WorldTimeSeconds ?? 0.0) + appliedCatchup)
                    : 0.0;
                _streamer.ClearAnchors();
                if (!isNewGame && meta?.Anchors is { Count: > 0 })
                {
                    foreach (var anchor in meta.Anchors)
                    {
                        if (string.IsNullOrWhiteSpace(anchor.Id))
                            continue;
                        if (!float.IsFinite(anchor.X) || !float.IsFinite(anchor.Y) || !float.IsFinite(anchor.Z))
                            continue;
                        _streamer.SetAnchor(
                            anchor.Id,
                            new Vector3(anchor.X, anchor.Y, anchor.Z),
                            anchor.RadiusChunks,
                            anchor.Owner,
                            persist: true);
                    }
                }
            }

            // Restore entities + voxel grids + parent-grid attachments (without firing on_spawn)
            var customLoadData = LoadEntitiesInternal();
            ReconcilePropConversionTags();

            // Restore IO dynamic ports, outputs, wires, subscriptions, silenced channels
            LoadIOInternal();

            // Restore sandboxes (memory before source, AttachEntityIO)
            LoadSandboxesInternal();

            // Invoke optional on_load(ctx, customData) callbacks now that entities, IO, and sandboxes are all live
            if (_entities is not null)
            {
                foreach (var ent in _entities.GetAll())
                {
                    DynValue? custom = null;
                    if (_lua is not null && customLoadData.TryGetValue(ent.EntityId, out var savedCustom) && savedCustom is not null)
                        custom = savedCustom.ToIOValue().ToDynValue(_lua.Global.Script);
                    _entities.InvokeOnLoad(ent, custom);
                }
            }

            // Only a host that opted in gets a cache. The enabled flag alone is not enough: an unset
            // budget still defaults to 1 GiB, which a host such as a dedicated server must not open
            // on its behalf. LoadWorldCore only ever serves local worlds (remote sessions unbind the
            // streamer), so the local check is the enabled-and-budget guard.
            bool cacheOptedIn = PersistentCacheEnabled && PersistentCacheBudgetBytes > 0;
            _streamer?.OpenPersistentProductStore(
                GetPersistentCachePath(WorldId),
                PersistentCacheBudgetBytes,
                cacheOptedIn);

            _logger.LogInfo($"Loaded world '{WorldId}' (entities={_entities?.Count ?? 0}, wires={_io?.WireCount ?? 0}, sandboxes={_sandboxes?.Count ?? 0}, isNewGame={isNewGame}).");
            NotifyWorldLoaded(WorldId, isNewGame);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError($"LoadWorld('{WorldId}') failed: {ex.Message}");
            return false;
        }
    }

    private void NotifyWorldLoaded(string worldId, bool isNewGame)
    {
        OnWorldLoaded?.Invoke(worldId, isNewGame);
        if (_luaWorldLoadedListeners.Count == 0)
            return;

        var snapshot = _luaWorldLoadedListeners.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i].Callback.Call(DynValue.NewString(worldId), DynValue.NewBoolean(isNewGame));
            }
            catch (Exception ex)
            {
                _logger.LogError($"Save.OnWorldLoaded listener error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Starts a clean new game for <paramref name="worldId"/> (or current world):
    /// wipes the target world directory (and <c>game_keys.json</c>), materializes <c>Assets/InitialData/</c>
    /// if present, and reloads the runtime cleanly.
    /// </summary>
    public bool NewGame(string? worldId, out string? error)
    {
        error = null;
        if (_saving) { error = "Cannot create a world during a save."; return false; }
        try
        {
            string targetWorldId = string.IsNullOrWhiteSpace(worldId) ? WorldId : SanitizeWorldId(worldId);
            string worldDir = GetWorldDirectory(targetWorldId);

            // The world directory cannot be deleted while its cache file is still mapped. Detach and
            // drain the cache before clearing runtime state, so a drain that is still pending aborts
            // the reset with a retryable error instead of leaving a half-wiped session behind.
            _streamer?.ClosePersistentProductStore();
            if (!OctreeChunkStreamer.WaitForPersistentStoreDrain(GetPersistentCachePath(targetWorldId)) ||
                _streamer?.WaitForPersistentStoreDrain() == false)
            {
                error = "The persistent terrain cache is still flushing to disk; retry the new game.";
                _logger.LogWarning($"NewGame('{targetWorldId}') aborted: persistent cache drain still pending.");
                return false;
            }

            WorldId = targetWorldId;

            _wireOverlay?.Clear();
            _sandboxes?.ClearAll();
            _io?.ClearAll();
            _entities?.ClearAll();
            _pointLights?.Clear();
            _playerData?.ClearAll();
            _atmosphere?.ResetOverrides();
            _gameKeys?.ClearAll();

            if (Directory.Exists(worldDir))
                Directory.Delete(worldDir, recursive: true);

            string keysPath = GetGameKeysPath();
            if (File.Exists(keysPath))
                File.Delete(keysPath);

            // Re-materialize Assets/InitialData/ cleanly into writable data/ without clobbering other worlds
            MaterializeInitialData(overwriteExisting: true, scopedWorldId: WorldId);

            // If GameKeys are scoped per world, ensure authored Assets/InitialData/game_keys.json is seeded for the new world.
            if (ScopeGameKeysToWorld && !File.Exists(keysPath) && !string.IsNullOrEmpty(_initialDataPrefix))
            {
                var vfs = _assetsVfsProvider();
                string authoredKeysPath = $"{_initialDataPrefix.Trim('/')}/game_keys.json";
                if (vfs is not null && vfs.Exists(authoredKeysPath))
                    OctreeBinaryCodec.WriteBytesAtomic(keysPath, vfs.ReadAllBytes(authoredKeysPath));
            }

            // Reload world state (chunks + any InitialData entities/IO/sandboxes/GameKeys)
            return LoadWorldCore(WorldId, out error, reloadChunks: true, isNewGame: true);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.LogError($"NewGame('{WorldId}') failed: {ex.Message}");
            return false;
        }
    }

    // ==================== Lua Bindings (`Save.*`) ====================

    private bool _luaAllowMutations = true;

    [LuaBindingGroup("World persistence")]
    [LuaBinding("Save.SaveWorld", "", "boolean, string|nil", "save world.")]
    [LuaBinding("Save.LoadWorld", "worldId?:string|nil", "boolean, string|nil", "load world.")]
    [LuaBinding("Save.NewGame", "worldId?:string|nil", "boolean, string|nil", "new game.")]
    [LuaBinding("Save.GetDataDir", "", "string", "get data dir.")]
    [LuaBinding("Save.GetWorldId", "", "string", "get world id.")]
    [LuaBinding("Save.HasInitialData", "", "boolean", "has initial data.")]
    [LuaBinding("Save.ListWorlds", "", "string[]", "list worlds.")]
    [LuaBinding("Save.OnWorldLoaded", "fn:function", "function", "on world loaded.")]
    public void BindLua(LuaState lua, bool allowMutations = true)
    {
        ArgumentNullException.ThrowIfNull(lua);
        _luaAllowMutations = allowMutations;

        lua.RegisterFunction("Save.SaveWorld", new Func<DynValue>(() =>
        {
            if (!_luaAllowMutations)
                return DynValue.NewTuple(DynValue.False, DynValue.NewString("Local world saves are disabled while connected to a remote server."));
            bool ok = SaveWorld(out var err);
            return ok
                ? DynValue.NewTuple(DynValue.True, DynValue.Nil)
                : DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Save failed."));
        }));

        lua.RegisterFunction("Save.LoadWorld", new Func<string?, DynValue>(worldId =>
        {
            if (!_luaAllowMutations)
                return DynValue.NewTuple(DynValue.False, DynValue.NewString("Local world saves are disabled while connected to a remote server."));
            bool ok = LoadWorld(worldId, out var err, reloadChunks: true);
            return ok
                ? DynValue.NewTuple(DynValue.True, DynValue.Nil)
                : DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Load failed."));
        }));

        lua.RegisterFunction("Save.NewGame", new Func<string?, DynValue>(worldId =>
        {
            if (!_luaAllowMutations)
                return DynValue.NewTuple(DynValue.False, DynValue.NewString("Local world saves are disabled while connected to a remote server."));
            bool ok = NewGame(worldId, out var err);
            return ok
                ? DynValue.NewTuple(DynValue.True, DynValue.Nil)
                : DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "NewGame failed."));
        }));

        lua.RegisterFunction("Save.GetDataDir", new Func<string>(() => DataDirectory));
        lua.RegisterFunction("Save.GetWorldId", new Func<string>(() => WorldId));
        lua.RegisterFunction("Save.HasInitialData", new Func<bool>(HasInitialData));
        lua.RegisterFunction("Save.ListWorlds", new Func<DynValue>(() =>
        {
            var list = ListWorlds();
            var tbl = lua.CreateTable();
            for (int i = 0; i < list.Count; i++)
                tbl[i + 1] = list[i];
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("Save.OnWorldLoaded", new Func<DynValue, DynValue>(fn =>
        {
            if (fn.Type != DataType.Function || fn.Function is null)
                throw new ScriptRuntimeException("Save.OnWorldLoaded requires a function callback.");

            long id = ++_nextWorldLoadedListenerId;
            _luaWorldLoadedListeners.Add((id, fn.Function));
            return DynValue.NewCallback((_, _) =>
            {
                _luaWorldLoadedListeners.RemoveAll(e => e.Id == id);
                return DynValue.True;
            });
        }));
    }

    // ==================== Internal Entity / IO / Sandbox Serialization ====================

    private int SaveEntitiesInternal()
    {
        if (_entities is null)
            return 0;

        // Run on_save callbacks first: they may spawn replacements (e.g. World.Props.ConvertToEntity),
        // and the entity snapshot below must include anything created before deltas are written.
        var onSaveData = new Dictionary<string, SerializedIOValue?>(StringComparer.OrdinalIgnoreCase);
        foreach (var ent in _entities.GetAll().ToArray())
        {
            SerializedIOValue? data = null;
            var onSaveRes = _entities.InvokeOnSave(ent);
            if (!onSaveRes.IsNil())
            {
                try
                {
                    data = SerializedIOValue.FromIOValue(IOValue.FromDynValue(onSaveRes));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Entity '{ent.EntityId}' on_save returned non-serializable value: {ex.Message}");
                }
            }
            onSaveData[ent.EntityId] = data;
        }

        var all = _entities.GetAll().OrderBy(static e => e.EntityId, StringComparer.OrdinalIgnoreCase).ToArray();
        string gridsDir = Path.Combine(ActiveWorldDirectory, "grids");
        var activeGridFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var file = new SavedEntitiesFile { FormatVersion = 1 };

        foreach (var ent in all)
        {
            SavedVoxelGridMeta? gridMeta = null;
            if (ent.VoxelGrid is not null)
            {
                string gridPath = GetGridFilePath(ent.EntityId);
                OctreeBinaryCodec.SaveToFileAtomic(gridPath, ent.VoxelGrid.World);
                activeGridFiles.Add(Path.GetFileName(gridPath));

                gridMeta = new SavedVoxelGridMeta
                {
                    FileName = Path.GetFileName(gridPath),
                    RootSize = ent.VoxelGrid.RootSize,
                    BaseDepth = ent.VoxelGrid.BaseDepth,
                    VoxelScale = ent.VoxelGrid.VoxelScale,
                    ModelOriginOffset = ToArr(ent.VoxelGrid.ModelOriginOffset),
                    AnchorCell = [ent.VoxelGrid.AnchorCell.X, ent.VoxelGrid.AnchorCell.Y, ent.VoxelGrid.AnchorCell.Z],
                    EnforceConnectivity = ent.VoxelGrid.EnforceConnectivity,
                    ContentMin = ToArr(ent.VoxelGrid.ContentMinVoxel),
                    ContentMax = ToArr(ent.VoxelGrid.ContentMaxVoxel),
                };
            }

            Dictionary<string, SerializedIOValue>? serializedState = null;
            if (ent.StateTable is not null)
            {
                serializedState = SerializeSafeStateTable(ent.StateTable);
                if (serializedState.Count == 0)
                    serializedState = null;
            }

            SerializedIOValue? customSaveData = onSaveData.GetValueOrDefault(ent.EntityId);

            Dictionary<string, SavedSurfaceOverride>? savedSurfaces = null;
            if (ent.SurfaceOverrides is { Count: > 0 })
            {
                savedSurfaces = new Dictionary<string, SavedSurfaceOverride>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in ent.SurfaceOverrides)
                {
                    savedSurfaces[kv.Key] = new SavedSurfaceOverride
                    {
                        Texture = kv.Value.Texture,
                        OffsetU = kv.Value.OffsetU,
                        OffsetV = kv.Value.OffsetV,
                        ScaleU = kv.Value.ScaleU,
                        ScaleV = kv.Value.ScaleV,
                        RotationDeg = kv.Value.RotationDeg,
                    };
                }
            }

            Dictionary<string, SavedClothingPart>? savedClothing = null;
            Dictionary<string, SavedSocketEquipment>? savedEquipment = null;
            if (ent.Equipment is { } eq)
            {
                savedClothing = new Dictionary<string, SavedClothingPart>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in eq.Clothing)
                {
                    savedClothing[kv.Key] = new SavedClothingPart
                    {
                        Model = kv.Value.ModelPath,
                        Tint = kv.Value.Tint is { } c ? [c.R, c.G, c.B, c.A] : null,
                        Visible = kv.Value.Visible,
                    };
                }

                savedEquipment = new Dictionary<string, SavedSocketEquipment>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in eq.Equipment)
                {
                    savedEquipment[kv.Key] = new SavedSocketEquipment
                    {
                        Bone = kv.Value.BoneName,
                        Model = kv.Value.ModelPath,
                        Offset = ToArr(kv.Value.LocalOffset),
                        Rotation = ToArr(kv.Value.LocalRotationDeg),
                        Scale = ToArr(kv.Value.LocalScale),
                        Tint = kv.Value.Tint is { } c ? [c.R, c.G, c.B, c.A] : null,
                        Visible = kv.Value.Visible,
                    };
                }
            }

            file.Entities.Add(new SavedEntityEntry
            {
                Id = ent.EntityId,
                PrefabId = ent.PrefabId,
                Name = ent.DisplayName,
                Position = ToArr(ent.Position),
                Yaw = ent.GetYaw(),
                Scale = ToArr(ent.Scale),
                LocalSize = ToArr(ent.LocalSize),
                LocalOffset = ToArr(ent.LocalOffset),
                IsSolid = ent.IsSolid,
                Visible = ent.Visible,
                Color = [ent.Color.R, ent.Color.G, ent.Color.B, ent.Color.A],
                IsEmissive = ent.IsEmissive,
                VisualShape = ent.VisualShape,
                VisualModel = ent.VisualModel,
                VisualMtlOverride = ent.VisualMtlOverride,
                SurfaceOverrides = savedSurfaces,
                Clothing = savedClothing,
                Equipment = savedEquipment,
                VisualScale = ToArr(ent.VisualScale),
                VisualOffset = ToArr(ent.VisualOffset),
                Tags = ent.Tags.Count > 0 ? ent.Tags.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase).ToList() : null,
                OwnerId = ent.Access.OwnerId,
                AccessGroup = ent.Access.AccessGroup,
                DefaultPermissions = ent.Access.DefaultPermissions.HasValue
                    ? (int)ent.Access.DefaultPermissions.Value
                    : null,
                Grants = ent.Access.Grants.Count > 0
                    ? ent.Access.Grants.ToDictionary(static kv => kv.Key, static kv => (int)kv.Value)
                    : null,
                Revokes = ent.Access.Revokes.Count > 0
                    ? ent.Access.Revokes.ToDictionary(static kv => kv.Key, static kv => (int)kv.Value)
                    : null,
                State = serializedState,
                CustomSaveData = customSaveData,
                VoxelGrid = gridMeta,
                ParentGridId = ent.ParentGrid is not null && ent.ParentGrid.IsAlive ? ent.ParentGrid.EntityId : null,
                AttachedSupportCell = ent.AttachedSupportCell.HasValue
                    ? [ent.AttachedSupportCell.Value.X, ent.AttachedSupportCell.Value.Y, ent.AttachedSupportCell.Value.Z]
                    : null,
                AttachedLocalOffset = ent.ParentGrid is not null ? ToArr(ent.AttachedLocalOffset) : null,
                AttachedLocalYawDeg = ent.ParentGrid is not null ? ent.AttachedLocalYawDeg : null,
                CustomAffordances = ent.CustomAffordances?.Clone(),
                Ai = ent.Ai is null ? null : CreateSavedAiMeta(ent.Ai),
            });
        }

        // Remove stale grid files belonging to destroyed entities
        if (Directory.Exists(gridsDir))
        {
            foreach (var f in Directory.EnumerateFiles(gridsDir, "*.lrch"))
            {
                if (!activeGridFiles.Contains(Path.GetFileName(f)))
                    File.Delete(f);
            }
        }

        OctreeBinaryCodec.WriteTextAtomic(GetEntitiesPath(), JsonSerializer.Serialize(file, JsonOpts));
        return file.Entities.Count;
    }

    private Dictionary<string, SerializedIOValue?> LoadEntitiesInternal()
    {
        var customData = new Dictionary<string, SerializedIOValue?>(StringComparer.OrdinalIgnoreCase);
        if (_entities is null)
            return customData;

        string path = GetEntitiesPath();
        if (!File.Exists(path))
            return customData;

        var doc = JsonSerializer.Deserialize<SavedEntitiesFile>(File.ReadAllText(path), JsonOpts);
        if (doc?.Entities is null)
            return customData;

        var pendingAttachments = new List<(string ChildId, string ParentId, VoxelGridCell Cell, Vector3? Offset, float Yaw)>();

        foreach (var e in doc.Entities)
        {
            if (string.IsNullOrWhiteSpace(e.Id))
                continue;

            VoxelGridComponent? voxelGrid = null;
            if (e.VoxelGrid is not null && !string.IsNullOrWhiteSpace(e.VoxelGrid.FileName))
            {
                string gridPath = Path.Combine(ActiveWorldDirectory, "grids", Path.GetFileName(e.VoxelGrid.FileName));
                if (File.Exists(gridPath))
                {
                    var octree = OctreeBinaryCodec.LoadFromFile(gridPath);
                    var anchor = e.VoxelGrid.AnchorCell is { Length: 3 }
                        ? new VoxelGridCell(e.VoxelGrid.AnchorCell[0], e.VoxelGrid.AnchorCell[1], e.VoxelGrid.AnchorCell[2])
                        : new VoxelGridCell(0, 0, 0);
                    voxelGrid = new VoxelGridComponent(
                        octree,
                        e.VoxelGrid.RootSize,
                        e.VoxelGrid.BaseDepth,
                        e.VoxelGrid.VoxelScale,
                        FromArr(e.VoxelGrid.ModelOriginOffset, Vector3.Zero),
                        anchor,
                        e.VoxelGrid.EnforceConnectivity,
                        FromArr(e.VoxelGrid.ContentMin, Vector3.Zero),
                        FromArr(e.VoxelGrid.ContentMax, Vector3.One));
                }
            }

            var color = e.Color is { Length: 4 }
                ? new Color(e.Color[0], e.Color[1], e.Color[2], e.Color[3])
                : new Color(165, 175, 190, 255);

            var grants = e.Grants?.ToDictionary(static kv => kv.Key, static kv => (ActorPermission)kv.Value, StringComparer.OrdinalIgnoreCase);
            var revokes = e.Revokes?.ToDictionary(static kv => kv.Key, static kv => (ActorPermission)kv.Value, StringComparer.OrdinalIgnoreCase);

            var restored = _entities.RestoreEntity(
                entityId: e.Id,
                prefabId: e.PrefabId ?? "__entity",
                displayName: e.Name ?? e.PrefabId ?? e.Id,
                position: FromArr(e.Position, Vector3.Zero),
                yawDeg: e.Yaw,
                scale: FromArr(e.Scale, Vector3.One),
                localSize: FromArr(e.LocalSize, Vector3.One),
                localOffset: FromArr(e.LocalOffset, new Vector3(0f, 0.5f, 0f)),
                isSolid: e.IsSolid,
                isVisible: e.Visible,
                color: color,
                isEmissive: e.IsEmissive,
                visualShape: e.VisualShape ?? "box",
                visualScale: FromArr(e.VisualScale, Vector3.One),
                visualOffset: FromArr(e.VisualOffset, Vector3.Zero),
                tags: e.Tags,
                ownerId: e.OwnerId,
                accessGroup: e.AccessGroup,
                defaultPermissions: e.DefaultPermissions.HasValue ? (ActorPermission)e.DefaultPermissions.Value : null,
                grants: grants,
                revokes: revokes,
                voxelGrid: voxelGrid);

            if (restored.StateTable is not null && e.State is not null && _lua is not null)
            {
                foreach (var kv in e.State)
                    restored.StateTable[kv.Key] = kv.Value.ToIOValue().ToDynValue(_lua.Global.Script);
            }

            if (e.CustomSaveData is not null)
                customData[restored.EntityId] = e.CustomSaveData;

            if (e.CustomAffordances is not null)
                restored.CustomAffordances = e.CustomAffordances.Clone();

            if (!string.IsNullOrWhiteSpace(e.VisualModel))
            {
                restored.VisualModel = e.VisualModel.Trim();
                restored.DrawWireframeBorder = false;
            }
            if (!string.IsNullOrWhiteSpace(e.VisualMtlOverride))
                restored.VisualMtlOverride = e.VisualMtlOverride.Trim();

            if (e.SurfaceOverrides is { Count: > 0 })
            {
                foreach (var kv in e.SurfaceOverrides)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value.Texture))
                    {
                        restored.SetSurfaceOverride(kv.Key, new SurfaceTextureOverride(
                            kv.Value.Texture,
                            kv.Value.OffsetU,
                            kv.Value.OffsetV,
                            kv.Value.ScaleU,
                            kv.Value.ScaleV,
                            kv.Value.RotationDeg));
                    }
                }
            }

            if (e.Clothing is not null)
            {
                var eq = restored.EnsureEquipment();
                eq.ClearClothing();
                foreach (var kv in e.Clothing)
                {
                    var part = kv.Value;
                    if (string.IsNullOrWhiteSpace(kv.Key) || part is null
                        || !ModelAssetCache.TryValidateAssetPath(part.Model, out string normModel, requireSupportedModelExtension: true))
                        continue;
                    Color? tint = part.Tint is { Length: 4 } t ? new Color(t[0], t[1], t[2], t[3]) : null;
                    eq.Wear(kv.Key, normModel, tint, part.Visible);
                }
            }

            if (e.Equipment is not null)
            {
                var eq = restored.EnsureEquipment();
                eq.ClearEquipment();
                foreach (var kv in e.Equipment)
                {
                    var item = kv.Value;
                    if (string.IsNullOrWhiteSpace(kv.Key) || item is null
                        || string.IsNullOrWhiteSpace(item.Bone)
                        || !ModelAssetCache.TryValidateAssetPath(item.Model, out string normModel, requireSupportedModelExtension: true))
                        continue;
                    var offset = FromArrFinite(item.Offset, Vector3.Zero);
                    var rot = FromArrFinite(item.Rotation, Vector3.Zero);
                    var scale = FromArrFinite(item.Scale, Vector3.One);
                    Color? tint = item.Tint is { Length: 4 } t ? new Color(t[0], t[1], t[2], t[3]) : null;
                    eq.Equip(kv.Key, item.Bone, normModel, offset, rot, scale, tint, item.Visible);
                }
            }

            if (e.Ai is not null)
                RestoreNpcAi(restored, e.Ai, _entities.Ai.ElapsedSec);

            if (!string.IsNullOrWhiteSpace(e.ParentGridId) && e.AttachedSupportCell is { Length: 3 })
            {
                pendingAttachments.Add((
                    restored.EntityId,
                    e.ParentGridId,
                    new VoxelGridCell(e.AttachedSupportCell[0], e.AttachedSupportCell[1], e.AttachedSupportCell[2]),
                    e.AttachedLocalOffset is { Length: 3 } ? FromArr(e.AttachedLocalOffset, Vector3.Zero) : null,
                    e.AttachedLocalYawDeg ?? 0f));
            }
        }

        // Second pass: link attached children onto parent grids
        foreach (var att in pendingAttachments)
        {
            if (_entities.TryGet(att.ChildId, out var child) && _entities.TryGet(att.ParentId, out var parent))
                _entities.AttachToGrid(child, parent, att.Cell, att.Offset, att.Yaw);
        }

        return customData;
    }

    private int SaveIOInternal()
    {
        if (_io is null || _entities is null)
            return 0;

        var doc = new SavedIOFile { FormatVersion = 1 };

        foreach (var ent in _entities.GetAll().OrderBy(static e => e.EntityId, StringComparer.OrdinalIgnoreCase))
        {
            if (ent.IO is null || !ent.IO.HasAnyPorts)
                continue;

            var ep = new SavedEntityIOState { EntityId = ent.EntityId };
            foreach (var p in ent.IO.Inputs.Values.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                ep.Ports.Add(new SavedIOPortSpec
                {
                    Name = p.Name,
                    Direction = "input",
                    Type = IOPortUtility.ToTypeName(p.Type),
                    Mode = IOPortUtility.ToModeName(p.Mode),
                    DefaultValue = SerializedIOValue.FromIOValue(p.DefaultValue),
                });
            }
            foreach (var p in ent.IO.Outputs.Values.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                ep.Ports.Add(new SavedIOPortSpec
                {
                    Name = p.Name,
                    Direction = "output",
                    Type = IOPortUtility.ToTypeName(p.Type),
                    Mode = IOPortUtility.ToModeName(p.Mode),
                    DefaultValue = SerializedIOValue.FromIOValue(p.DefaultValue),
                });
                ep.OutputValues[p.Name] = SerializedIOValue.FromIOValue(ent.IO.GetLatestOutput(p.Name));
            }

            doc.EntityStates.Add(ep);
        }

        foreach (var w in _io.GetAllWires().OrderBy(static x => x.WireId, StringComparer.OrdinalIgnoreCase))
        {
            doc.Wires.Add(new SavedIOWire
            {
                WireId = w.WireId,
                SourceEntityId = w.SourceEntityId,
                SourcePort = w.SourcePort,
                TargetEntityId = w.TargetEntityId,
                TargetPort = w.TargetPort,
            });
        }

        foreach (var kv in _io.ExportSubscriptionsByEntity())
            doc.Subscriptions[kv.Key] = kv.Value.ToList();

        doc.SilencedChannels = _io.ExportSilencedChannels().ToList();

        OctreeBinaryCodec.WriteTextAtomic(GetIOPath(), JsonSerializer.Serialize(doc, JsonOpts));
        return doc.Wires.Count;
    }

    private void LoadIOInternal()
    {
        if (_io is null || _entities is null)
            return;

        string path = GetIOPath();
        if (!File.Exists(path))
            return;

        var doc = JsonSerializer.Deserialize<SavedIOFile>(File.ReadAllText(path), JsonOpts);
        if (doc is null)
            return;

        if (doc.EntityStates is not null)
        {
            foreach (var es in doc.EntityStates)
            {
                if (string.IsNullOrWhiteSpace(es.EntityId) || !_entities.TryGet(es.EntityId, out var ent))
                    continue;

                // Ensure any dynamic ports added at runtime exist
                if (es.Ports is not null)
                {
                    foreach (var p in es.Ports)
                    {
                        var dir = string.Equals(p.Direction, "output", StringComparison.OrdinalIgnoreCase)
                            ? IOPortDirection.Output
                            : IOPortDirection.Input;
                        bool exists = ent.IO is not null && (dir == IOPortDirection.Input
                            ? ent.IO.TryGetInputPort(p.Name, out _)
                            : ent.IO.TryGetOutputPort(p.Name, out _));
                        if (!exists)
                        {
                            _io.AddPort(ent, new IOPortDefinition(
                                p.Name,
                                dir,
                                IOPortUtility.ParseType(p.Type),
                                IOPortUtility.ParseMode(p.Mode),
                                p.DefaultValue?.ToIOValue() ?? IOValue.Nil));
                        }
                    }
                }

                if (es.OutputValues is not null)
                {
                    foreach (var kv in es.OutputValues)
                        _io.RestoreCommittedOutput(ent.EntityId, kv.Key, kv.Value.ToIOValue());
                }
            }
        }

        if (doc.Wires is not null)
        {
            foreach (var w in doc.Wires)
                _io.RestoreWire(w.WireId, w.SourceEntityId, w.SourcePort, w.TargetEntityId, w.TargetPort);
        }

        if (doc.Subscriptions is not null)
        {
            foreach (var kv in doc.Subscriptions)
            {
                foreach (var ch in kv.Value)
                    _io.Subscribe(kv.Key, ch);
            }
        }

        if (doc.SilencedChannels is not null)
        {
            foreach (var ch in doc.SilencedChannels)
                _io.SilenceChannel(ch);
        }
    }

    private int SaveSandboxesInternal()
    {
        if (_sandboxes is null)
            return 0;

        var doc = new SavedSandboxesFile { FormatVersion = 1 };
        foreach (var vm in _sandboxes.GetAll())
        {
            var mem = vm.ExportMemory();
            doc.Sandboxes.Add(new SavedSandboxEntry
            {
                Id = vm.Id,
                OwnerEntityId = vm.OwnerEntityId,
                SourceCode = vm.SourceCode,
                AttachEntityIO = vm.HasAttachedEntityIO,
                AutoDispatchIOEvents = vm.AutoDispatchIOEvents,
                InstructionsPerSlice = vm.Budget.InstructionsPerSlice,
                MaxInstructionsPerCall = vm.Budget.MaxInstructionsPerCall,
                MaxSliceMilliseconds = vm.Budget.MaxSliceMilliseconds,
                MaxMemoryEntries = vm.Budget.MaxMemoryEntries,
                MaxMemoryValueBytes = vm.Budget.MaxMemoryValueBytes,
                MaxLogLines = vm.Budget.MaxLogLines,
                MaxLineLength = vm.Budget.MaxLineLength,
                CooperativePreemption = vm.Budget.CooperativePreemption,
                Memory = mem.Count > 0
                    ? mem.ToDictionary(static kv => kv.Key, static kv => SerializedIOValue.FromIOValue(kv.Value))
                    : null,
            });
        }

        OctreeBinaryCodec.WriteTextAtomic(GetSandboxesPath(), JsonSerializer.Serialize(doc, JsonOpts));
        return doc.Sandboxes.Count;
    }

    private void LoadSandboxesInternal()
    {
        if (_sandboxes is null)
            return;

        string path = GetSandboxesPath();
        if (!File.Exists(path))
            return;

        var doc = JsonSerializer.Deserialize<SavedSandboxesFile>(File.ReadAllText(path), JsonOpts);
        if (doc?.Sandboxes is null)
            return;

        foreach (var s in doc.Sandboxes)
        {
            if (string.IsNullOrWhiteSpace(s.Id))
                continue;

            var budget = new SandboxBudget(
                InstructionsPerSlice: s.InstructionsPerSlice,
                MaxInstructionsPerCall: s.MaxInstructionsPerCall,
                MaxSliceMilliseconds: s.MaxSliceMilliseconds,
                MaxMemoryEntries: s.MaxMemoryEntries,
                MaxMemoryValueBytes: s.MaxMemoryValueBytes,
                MaxLogLines: s.MaxLogLines,
                MaxLineLength: s.MaxLineLength,
                CooperativePreemption: s.CooperativePreemption);

            var memory = s.Memory?.ToDictionary(
                static kv => kv.Key,
                static kv => kv.Value.ToIOValue(),
                StringComparer.Ordinal);

            _sandboxes.RestoreSandbox(
                s.Id,
                budget,
                s.OwnerEntityId,
                s.SourceCode ?? string.Empty,
                memory,
                s.AttachEntityIO,
                s.AutoDispatchIOEvents);
        }
    }

    private int SavePlayerDataInternal()
    {
        if (_playerData is null)
            return 0;

        string playersDir = GetPlayersDirectory();
        var exported = _playerData.ExportAll();
        var activeFiles = new HashSet<string>(StringComparer.Ordinal);

        foreach (var kv in exported)
        {
            string fileName = BuildPlayerDataFileName(kv.Key);
            activeFiles.Add(fileName);

            var doc = new SavedPlayerDataFile
            {
                FormatVersion = 1,
                ActorId = kv.Key,
                Sections = kv.Value.ToDictionary(
                    static s => s.Key,
                    static s => SerializedIOValue.FromIOValue(s.Value),
                    StringComparer.OrdinalIgnoreCase),
            };

            string path = Path.Combine(playersDir, fileName);
            OctreeBinaryCodec.WriteTextAtomic(path, JsonSerializer.Serialize(doc, JsonOpts));
        }

        if (Directory.Exists(playersDir))
        {
            foreach (var f in Directory.EnumerateFiles(playersDir, "*.json"))
            {
                if (!activeFiles.Contains(Path.GetFileName(f)))
                    File.Delete(f);
            }
        }

        return exported.Count;
    }

    private void LoadPlayerDataInternal()
    {
        if (_playerData is null)
            return;

        string playersDir = GetPlayersDirectory();
        if (!Directory.Exists(playersDir))
            return;

        foreach (var filePath in Directory.EnumerateFiles(playersDir, "*.json").OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<SavedPlayerDataFile>(File.ReadAllText(filePath), JsonOpts);
                if (doc is null || string.IsNullOrWhiteSpace(doc.ActorId) || doc.Sections is null)
                    continue;

                var restored = doc.Sections.ToDictionary(
                    static kv => kv.Key,
                    static kv => kv.Value.ToIOValue(),
                    StringComparer.OrdinalIgnoreCase);
                _playerData.RestoreActor(doc.ActorId, restored);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Failed to load PlayerData file '{filePath}': {ex.Message}");
            }
        }
    }

    private static string BuildPlayerDataFileName(string actorId)
    {
        // Canonical lowercase sanitized actorId + deterministic FNV-1a suffix so case-variant actor IDs
        // map to a single stable filename on both case-sensitive and case-insensitive filesystems.
        string safe = SanitizeFileSegment(actorId.Replace(':', '_')).ToLowerInvariant();
        string hash = GameKey.ComputeDeterministicId(actorId)[..8];
        return $"{safe}_{hash}.json";
    }

    // ==================== Helpers ====================

    private static Dictionary<string, SerializedIOValue> SerializeSafeStateTable(Table table)
    {
        var result = new Dictionary<string, SerializedIOValue>(StringComparer.Ordinal);
        foreach (var pair in table.Pairs)
        {
            if (pair.Key.Type != DataType.String || string.IsNullOrEmpty(pair.Key.String) || pair.Value.IsNil())
                continue;

            // Skip functions, userdata, coroutines cleanly so arbitrary Lua runtime handles in ctx.state never fail saves
            if (pair.Value.Type is not (DataType.Boolean or DataType.Number or DataType.String or DataType.Table))
                continue;

            try
            {
                result[pair.Key.String] = SerializedIOValue.FromIOValue(IOValue.FromDynValue(pair.Value));
            }
            catch
            {
                // Skip non-serializable nested tables (e.g. tables holding closures/userdata)
            }
        }
        return result;
    }

    private static object? ConvertJsonElementToPlainObject(object? value)
    {
        if (value is not JsonElement el)
            return value;

        return el.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.GetDouble(),
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Array => el.EnumerateArray().Select(e => ConvertJsonElementToPlainObject(e)).ToList(),
            JsonValueKind.Object => el.EnumerateObject().ToDictionary(
                static p => p.Name,
                p => ConvertJsonElementToPlainObject(p.Value),
                StringComparer.Ordinal),
            _ => null,
        };
    }

    private static string NormalizePrefix(string? prefix)
        => string.IsNullOrWhiteSpace(prefix) ? string.Empty : prefix.Replace('\\', '/').Trim().Trim('/');

    private static string SanitizeFileSegment(string raw)
    {
        var cleaned = new string(raw.Trim().Where(static c => char.IsLetterOrDigit(c) || c == '_' || c == '-').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "item" : cleaned;
    }

    private static bool IsInsideDirectory(string fullPath, string directoryRoot)
    {
        string rootWithSep = directoryRoot.EndsWith(Path.DirectorySeparatorChar)
            ? directoryRoot
            : directoryRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static float[] ToArr(Vector3 v) => [v.X, v.Y, v.Z];
    private static Vector3 FromArr(float[]? arr, Vector3 fallback)
        => arr is { Length: 3 } ? new Vector3(arr[0], arr[1], arr[2]) : fallback;
    private static Vector3 FromArrFinite(float[]? arr, Vector3 fallback)
        => arr is { Length: 3 } && float.IsFinite(arr[0]) && float.IsFinite(arr[1]) && float.IsFinite(arr[2])
            ? new Vector3(arr[0], arr[1], arr[2])
            : fallback;

    // ==================== JSON DTOs ====================

    private sealed class SavedPlayerDataFile
    {
        public int FormatVersion { get; set; } = 1;
        public string ActorId { get; set; } = string.Empty;
        public Dictionary<string, SerializedIOValue> Sections { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class SavedGameKeysFile
    {
        public int FormatVersion { get; set; } = 1;
        public List<SavedGameKeyEntry> Keys { get; set; } = [];
    }

    private sealed class SavedGameKeyEntry
    {
        public string? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string State { get; set; } = "Normal";
        public object? Value { get; set; }
    }

    private sealed class SavedEntitiesFile
    {
        public int FormatVersion { get; set; } = 1;
        public List<SavedEntityEntry> Entities { get; set; } = [];
    }

    private sealed class SavedEntityEntry
    {
        public string Id { get; set; } = string.Empty;
        public string? PrefabId { get; set; }
        public string? Name { get; set; }
        public float[]? Position { get; set; }
        public float Yaw { get; set; }
        public float[]? Scale { get; set; }
        public float[]? LocalSize { get; set; }
        public float[]? LocalOffset { get; set; }
        public bool IsSolid { get; set; } = true;
        public bool Visible { get; set; } = true;
        public byte[]? Color { get; set; }
        public bool IsEmissive { get; set; }
        public string? VisualShape { get; set; }
        public string? VisualModel { get; set; }
        public string? VisualMtlOverride { get; set; }
        public Dictionary<string, SavedSurfaceOverride>? SurfaceOverrides { get; set; }
        public Dictionary<string, SavedClothingPart>? Clothing { get; set; }
        public Dictionary<string, SavedSocketEquipment>? Equipment { get; set; }
        public float[]? VisualScale { get; set; }
        public float[]? VisualOffset { get; set; }
        public List<string>? Tags { get; set; }
        public string? OwnerId { get; set; }
        public string? AccessGroup { get; set; }
        public int? DefaultPermissions { get; set; }
        public Dictionary<string, int>? Grants { get; set; }
        public Dictionary<string, int>? Revokes { get; set; }
        public Dictionary<string, SerializedIOValue>? State { get; set; }
        public SerializedIOValue? CustomSaveData { get; set; }
        public SavedVoxelGridMeta? VoxelGrid { get; set; }
        public string? ParentGridId { get; set; }
        public int[]? AttachedSupportCell { get; set; }
        public float[]? AttachedLocalOffset { get; set; }
        public float? AttachedLocalYawDeg { get; set; }
        public EntityAffordances? CustomAffordances { get; set; }
        public SavedNpcAiMeta? Ai { get; set; }
    }

    private sealed class SavedSurfaceOverride
    {
        public string Texture { get; set; } = string.Empty;
        public float OffsetU { get; set; }
        public float OffsetV { get; set; }
        public float ScaleU { get; set; } = 1f;
        public float ScaleV { get; set; } = 1f;
        public float RotationDeg { get; set; }
    }

    private sealed class SavedClothingPart
    {
        public string Model { get; set; } = string.Empty;
        public byte[]? Tint { get; set; }
        public bool Visible { get; set; } = true;
    }

    private sealed class SavedSocketEquipment
    {
        public string Bone { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public float[]? Offset { get; set; }
        public float[]? Rotation { get; set; }
        public float[]? Scale { get; set; }
        public byte[]? Tint { get; set; }
        public bool Visible { get; set; } = true;
    }

    private sealed class SavedNpcAiMeta
    {
        public PrefabAiSpec Spec { get; set; } = new();
        public NpcTraits Traits { get; set; } = new();
        public float HpRatio { get; set; } = 1f;
        public bool UseBuiltInLocomotion { get; set; } = true;
        public EmotionState Emotion { get; set; } = new();
        public List<SavedNpcEntityMemory> Entities { get; set; } = [];
        public List<SavedNpcEpisodicMemory> Memories { get; set; } = [];
        public List<AcquaintanceEntry> Acquaintances { get; set; } = [];
        public Dictionary<string, double> SituationCooldowns { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RecentLineIds { get; set; } = [];
    }

    private sealed class SavedNpcEntityMemory
    {
        public string EntityId { get; set; } = string.Empty;
        public string PrefabId { get; set; } = string.Empty;
        public float[] LastPosition { get; set; } = [0f, 0f, 0f];
        public double LastSeenAt { get; set; }
        public int Uses { get; set; }
        public int Witnessed { get; set; }
        public bool IsAlive { get; set; } = true;
    }

    private sealed class SavedNpcEpisodicMemory
    {
        public double At { get; set; }
        public string Kind { get; set; } = string.Empty;
        public float Salience { get; set; }
        public string? EntityId { get; set; }
        public float[]? Position { get; set; }
        public List<string> Tags { get; set; } = [];
    }

    private static SavedNpcAiMeta CreateSavedAiMeta(NpcAgentComponent ai)
    {
        var snap = ai.Mind.CreateSnapshot();
        return new SavedNpcAiMeta
        {
            Spec = ai.Spec,
            Traits = ai.Traits.Clone(),
            HpRatio = ai.HpRatio,
            UseBuiltInLocomotion = ai.UseBuiltInLocomotion,
            Emotion = snap.Emotion,
            Entities = snap.Entities.Select(static m => new SavedNpcEntityMemory
            {
                EntityId = m.EntityId,
                PrefabId = m.PrefabId,
                LastPosition = ToArr(m.LastPosition),
                LastSeenAt = m.LastSeenAt,
                Uses = m.Uses,
                Witnessed = m.Witnessed,
                IsAlive = m.IsAlive,
            }).ToList(),
            Memories = snap.Memories.Select(static m => new SavedNpcEpisodicMemory
            {
                At = m.At,
                Kind = m.Kind,
                Salience = m.Salience,
                EntityId = m.EntityId,
                Position = m.Position.HasValue ? ToArr(m.Position.Value) : null,
                Tags = [.. m.Tags],
            }).ToList(),
            Acquaintances = snap.Acquaintances,
            SituationCooldowns = snap.SituationCooldowns,
            RecentLineIds = snap.RecentLineIds,
        };
    }

    private static void RestoreNpcAi(EntityNode entity, SavedNpcAiMeta meta, double now)
    {
        var ai = new NpcAgentComponent(entity.EntityId, meta.Spec, meta.Traits.Clone(), now)
        {
            HpRatio = Math.Clamp(meta.HpRatio, 0f, 1f),
            UseBuiltInLocomotion = meta.UseBuiltInLocomotion,
        };
        ai.Mind.Hydrate(new NpcMindSnapshot
        {
            Emotion = meta.Emotion,
            Entities = meta.Entities.Select(static m => new EntityMemoryEntry
            {
                EntityId = m.EntityId,
                PrefabId = m.PrefabId,
                LastPosition = FromArr(m.LastPosition, Vector3.Zero),
                LastSeenAt = m.LastSeenAt,
                Uses = m.Uses,
                Witnessed = m.Witnessed,
                IsAlive = m.IsAlive,
            }).ToList(),
            Memories = meta.Memories.Select(static m => new EpisodicMemoryEntry
            {
                At = m.At,
                Kind = m.Kind,
                Salience = m.Salience,
                EntityId = m.EntityId,
                Position = m.Position is { Length: 3 } ? FromArr(m.Position, Vector3.Zero) : null,
                Tags = [.. m.Tags],
            }).ToList(),
            Acquaintances = meta.Acquaintances,
            SituationCooldowns = meta.SituationCooldowns,
            RecentLineIds = meta.RecentLineIds,
        });
        entity.Ai = ai;
    }

    private sealed class SavedVoxelGridMeta
    {
        public string FileName { get; set; } = string.Empty;
        public int RootSize { get; set; } = 16;
        public int BaseDepth { get; set; } = 4;
        public float VoxelScale { get; set; } = 1f;
        public float[]? ModelOriginOffset { get; set; }
        public int[]? AnchorCell { get; set; }
        public bool EnforceConnectivity { get; set; }
        public float[]? ContentMin { get; set; }
        public float[]? ContentMax { get; set; }
    }

    private sealed class SavedIOFile
    {
        public int FormatVersion { get; set; } = 1;
        public List<SavedEntityIOState> EntityStates { get; set; } = [];
        public List<SavedIOWire> Wires { get; set; } = [];
        public Dictionary<string, List<string>> Subscriptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> SilencedChannels { get; set; } = [];
    }

    private sealed class SavedEntityIOState
    {
        public string EntityId { get; set; } = string.Empty;
        public List<SavedIOPortSpec> Ports { get; set; } = [];
        public Dictionary<string, SerializedIOValue> OutputValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class SavedIOPortSpec
    {
        public string Name { get; set; } = string.Empty;
        public string Direction { get; set; } = "input";
        public string Type { get; set; } = "any";
        public string Mode { get; set; } = "single";
        public SerializedIOValue? DefaultValue { get; set; }
    }

    private sealed class SavedIOWire
    {
        public string WireId { get; set; } = string.Empty;
        public string SourceEntityId { get; set; } = string.Empty;
        public string SourcePort { get; set; } = string.Empty;
        public string TargetEntityId { get; set; } = string.Empty;
        public string TargetPort { get; set; } = string.Empty;
    }

    private sealed class SavedSandboxesFile
    {
        public int FormatVersion { get; set; } = 1;
        public List<SavedSandboxEntry> Sandboxes { get; set; } = [];
    }

    private sealed class SavedSandboxEntry
    {
        public string Id { get; set; } = string.Empty;
        public string? OwnerEntityId { get; set; }
        public string? SourceCode { get; set; }
        public bool AttachEntityIO { get; set; }
        public bool AutoDispatchIOEvents { get; set; } = true;
        public long InstructionsPerSlice { get; set; } = 5_000;
        public long MaxInstructionsPerCall { get; set; } = 25_000;
        public int MaxSliceMilliseconds { get; set; } = 15;
        public int MaxMemoryEntries { get; set; } = 128;
        public int MaxMemoryValueBytes { get; set; } = 4_096;
        public int MaxLogLines { get; set; } = 200;
        public int MaxLineLength { get; set; } = 256;
        public bool CooperativePreemption { get; set; }
        public Dictionary<string, SerializedIOValue>? Memory { get; set; }
    }
}
