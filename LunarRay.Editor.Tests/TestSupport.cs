using System.IO;
using System.Numerics;
using LunarRay.Core.World;
using LunarRay.Core.World.Editor;
using LunarRay.Core.World.Streaming;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

internal static class TestLua
{
    public static string ScriptsRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                string candidate = Path.Combine(directory.FullName, "package", "Scripts");
                if (Directory.Exists(candidate))
                    return candidate;
                directory = directory.Parent;
            }
            throw new DirectoryNotFoundException("Unable to locate package/Scripts.");
        }
    }

    public static string AssetsRoot
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                string candidate = Path.Combine(directory.FullName, "package", "Assets");
                if (Directory.Exists(candidate))
                    return candidate;
                directory = directory.Parent;
            }
            throw new DirectoryNotFoundException("Unable to locate package/Assets.");
        }
    }

    public static string ReadScript(string relativePath)
        => File.ReadAllText(Path.Combine(ScriptsRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    public static Script LoadModule(string relativePath, string globalName)
    {
        var script = new Script();
        script.DoString(ReadScript("common.lua"));
        script.Globals.Set(globalName, script.DoString(ReadScript(relativePath)));
        return script;
    }

    /// <summary>Plain MoonSharp script with a filesystem-backed require() for package/Scripts.</summary>
    public static Script CreateScript()
    {
        var script = new Script();
        script.DoString(ReadScript("common.lua"));
        var cache = new Dictionary<string, DynValue>(StringComparer.Ordinal);
        script.Globals["require"] = (Func<string, DynValue>)(name =>
        {
            if (cache.TryGetValue(name, out var cached))
                return cached;

            string relative = name.Replace('.', '/');
            string path = Path.Combine(ScriptsRoot, relative + ".lua");
            if (!File.Exists(path))
                path = Path.Combine(ScriptsRoot, relative, "init.lua");
            if (!File.Exists(path))
                throw new ScriptRuntimeException($"module '{name}' not found.");

            var result = script.DoString(File.ReadAllText(path), script.Globals, "require:" + name);
            if (result.IsNil()) result = DynValue.True;
            cache[name] = result;
            return result;
        });
        return script;
    }

    public const string HitTable = """
        local hit = {
            kind = 'terrain',
            face = 'Top',
            path = { 1, 2, 3, 4 },
            leafX = 1, leafY = 2, leafZ = 3, leafSize = 4,
            hitX = 2, hitY = 3, hitZ = 4, distance = 10,
            chunkX = 0, chunkY = 0, chunkZ = 0,
        }
        """;
}

internal sealed class FakeWorldEditHost : IWorldEditHost
{
    public float ChunkWorldSize { get; set; } = 16f;
    public int UndoCount { get; set; }
    public int RedoCount { get; set; }
    public GridEditSelection? Selection { get; set; }
    public List<string> Calls { get; } = new();

    public FakeWorldEditHost()
    {
        Selection = new GridEditSelection(
            new OctreeChunkCoord(0, 0, 0),
            new OctreeNodePath(new byte[] { 1, 2, 3, 4 }),
            OctreeFace.Top,
            new Vector3(1, 2, 3),
            1f,
            4,
            OctreeCorner.TopLeftFront,
            new Vector3(1, 2, 3));
    }

    public bool TryGetGridSelection(OctreeRaycastHit hit, int targetDepth, bool stepOutward, out GridEditSelection selection)
    {
        _ = hit;
        _ = targetDepth;
        _ = stepOutward;
        selection = Selection ?? default;
        return Selection.HasValue;
    }

    public bool TryInspectHitLeaf(OctreeRaycastHit hit, out string? blockId, out string? resourceId, out string? coverId, out string? effectId)
    {
        _ = hit;
        blockId = "stone";
        resourceId = "copper";
        coverId = "grass";
        effectId = null;
        return true;
    }

    public bool TryCarveAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add("carve");
        return true;
    }

    public bool TryPlaceBlockAtGrid(OctreeRaycastHit hit, int targetDepth, string blockId, string? resourceId = null,
        string? coverId = null, string? effectId = null)
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add($"place:{blockId}:{resourceId}:{coverId}:{effectId}");
        return true;
    }

    public bool TryPaintAtGrid(OctreeRaycastHit hit, int targetDepth, string blockId, bool singleFaceOnly,
        string? resourceId = null, string? coverId = null)
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add($"paint:{blockId}:{singleFaceOnly}:{resourceId}:{coverId}");
        return true;
    }

    public bool TryCycleCoverAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add("cover");
        return true;
    }

    public bool TryCycleEffectAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add("effect");
        return true;
    }

    public bool TryPushPullFaceAtGrid(OctreeRaycastHit hit, int targetDepth, float delta, string fallbackMaterial = "stone")
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add($"face:{delta}:{fallbackMaterial}");
        return true;
    }

    public bool TryPushPullCornerAtGrid(OctreeRaycastHit hit, int targetDepth, OctreeCorner corner, Vector3 delta,
        string fallbackMaterial = "stone")
    {
        _ = hit;
        _ = targetDepth;
        Calls.Add($"corner:{corner}:{delta.X},{delta.Y},{delta.Z}:{fallbackMaterial}");
        return true;
    }

    public bool UndoEdit()
    {
        Calls.Add("undo");
        return true;
    }

    public bool RedoEdit()
    {
        Calls.Add("redo");
        return true;
    }
}
