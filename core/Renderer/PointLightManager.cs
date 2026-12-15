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

using LunarRay.Core.World;
using System.Numerics;
using LunarRay.Core.Entities;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Renderer;

public sealed class PointLightNode
{
    public string Id { get; }
    public Vector3 Position { get; set; }
    public Vector3 Color { get; set; } = new(1.0f, 0.88f, 0.65f);
    public float Intensity { get; set; } = 1.4f;
    public float Radius { get; set; } = 10.0f;
    public bool Enabled { get; set; } = true;
    public string? AttachedEntityId { get; internal set; }
    public Vector3 LocalOffset { get; set; }
    internal bool IsAlive { get; set; } = true;

    public PointLightNode(string id)
    {
        Id = id;
    }
}

[MoonSharpUserData]
public sealed class PointLightLuaHandle
{
    private readonly PointLightNode _light;
    private readonly PointLightManager _manager;

    [MoonSharpHidden]
    internal PointLightNode Node => _light;

    internal PointLightLuaHandle(PointLightNode light, PointLightManager manager)
    {
        _light = light;
        _manager = manager;
    }

    public string GetId() => _light.Id;
    public bool IsValid() => _light.IsAlive;
    public bool IsEnabled() => _light.IsAlive && _light.Enabled;

    public void SetEnabled(bool enabled)
    {
        if (_light.IsAlive) _light.Enabled = enabled;
    }

    public DynValue GetPosition()
        => DynValue.NewTuple(
            DynValue.NewNumber(_light.Position.X),
            DynValue.NewNumber(_light.Position.Y),
            DynValue.NewNumber(_light.Position.Z));

    public void SetPosition(double x, double y, double z)
    {
        if (_light.IsAlive)
            _light.Position = new Vector3((float)x, (float)y, (float)z);
    }

    public void SetColor(double r, double g, double b)
    {
        if (!_light.IsAlive) return;
        float rf = (float)r, gf = (float)g, bf = (float)b;
        if (rf > 1.001f || gf > 1.001f || bf > 1.001f)
        {
            rf /= 255f; gf /= 255f; bf /= 255f;
        }
        _light.Color = new Vector3(Math.Clamp(rf, 0f, 1f), Math.Clamp(gf, 0f, 1f), Math.Clamp(bf, 0f, 1f));
    }

    public double GetIntensity() => _light.Intensity;
    public void SetIntensity(double intensity)
    {
        if (_light.IsAlive) _light.Intensity = Math.Clamp((float)intensity, 0f, 16f);
    }

    public double GetRadius() => _light.Radius;
    public void SetRadius(double radius)
    {
        if (_light.IsAlive) _light.Radius = Math.Clamp((float)radius, 0.5f, 128f);
    }

    public bool Destroy() => _manager.Destroy(_light.Id);
}

/// <summary>
/// Manages dynamic local point lights (standalone or attached to entities) with distance-culled
/// nearest-N GPU selection so shader fragment cost remains strictly bounded.
/// </summary>
public sealed class PointLightManager
{
    private readonly Dictionary<string, PointLightNode> _lights = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PointLightLuaHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _entityLightMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(float DistSq, PointLightNode Light)> _sortScratch = new(32);
    private int _nextId;
    private EntityManager? _entities;

    public int Count => _lights.Count;

    public void AttachEntityManager(EntityManager entities)
    {
        _entities = entities;
        entities.PointLights = this;
        entities.OnEntityDestroying += OnEntityDestroying;
    }

    public IEnumerable<PointLightNode> GetAttachedLights(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            yield break;

        if (_entityLightMap.TryGetValue(entityId, out var lightId)
            && _lights.TryGetValue(lightId, out var mapped)
            && mapped.IsAlive)
        {
            yield return mapped;
        }
    }

    public PointLightNode Create(
        Vector3 position,
        Vector3 color,
        float intensity = 1.4f,
        float radius = 10.0f,
        bool enabled = true,
        string? customId = null)
    {
        string id;
        if (!string.IsNullOrWhiteSpace(customId))
        {
            id = customId.Trim();
            if (_lights.ContainsKey(id))
                throw new InvalidOperationException($"Point light '{id}' already exists.");
        }
        else
        {
            do
            {
                id = $"light_{++_nextId:D5}";
            } while (_lights.ContainsKey(id));
        }

        var node = new PointLightNode(id)
        {
            Position = position,
            Color = new Vector3(Math.Clamp(color.X, 0f, 1f), Math.Clamp(color.Y, 0f, 1f), Math.Clamp(color.Z, 0f, 1f)),
            Intensity = Math.Clamp(intensity, 0f, 16f),
            Radius = Math.Clamp(radius, 0.5f, 128f),
            Enabled = enabled,
        };
        _lights[id] = node;
        _handles[id] = new PointLightLuaHandle(node, this);
        return node;
    }

    public PointLightNode SetEntityLight(
        EntityNode entity,
        Vector3 color,
        float intensity = 1.6f,
        float radius = 10.0f,
        Vector3? localOffset = null,
        bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var offset = localOffset ?? new Vector3(0f, 0.5f, 0f);
        var worldPos = entity.TransformLocalPoint(offset);

        if (_entityLightMap.TryGetValue(entity.EntityId, out var existingId) &&
            _lights.TryGetValue(existingId, out var existing) && existing.IsAlive)
        {
            existing.Color = new Vector3(Math.Clamp(color.X, 0f, 1f), Math.Clamp(color.Y, 0f, 1f), Math.Clamp(color.Z, 0f, 1f));
            existing.Intensity = Math.Clamp(intensity, 0f, 16f);
            existing.Radius = Math.Clamp(radius, 0.5f, 128f);
            existing.LocalOffset = offset;
            existing.Position = worldPos;
            existing.Enabled = enabled;
            return existing;
        }

        var light = Create(worldPos, color, intensity, radius, enabled);
        light.AttachedEntityId = entity.EntityId;
        light.LocalOffset = offset;
        _entityLightMap[entity.EntityId] = light.Id;
        return light;
    }

    public bool ClearEntityLight(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId) || !_entityLightMap.TryGetValue(entityId, out var lightId))
            return false;
        _entityLightMap.Remove(entityId);
        return Destroy(lightId);
    }

    public bool HasEntityLight(string entityId)
        => !string.IsNullOrWhiteSpace(entityId)
        && _entityLightMap.TryGetValue(entityId, out var lid)
        && _lights.TryGetValue(lid, out var l)
        && l.IsAlive && l.Enabled;

    public bool TryGet(string id, out PointLightNode light)
        => _lights.TryGetValue(id.Trim(), out light!);

    public bool Destroy(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_lights.TryGetValue(id.Trim(), out var node))
            return false;

        node.IsAlive = false;
        _lights.Remove(node.Id);
        _handles.Remove(node.Id);
        if (!string.IsNullOrWhiteSpace(node.AttachedEntityId))
            _entityLightMap.Remove(node.AttachedEntityId);
        return true;
    }

    public void Clear()
    {
        foreach (var l in _lights.Values)
            l.IsAlive = false;
        _lights.Clear();
        _handles.Clear();
        _entityLightMap.Clear();
        _nextId = 0;
    }

    /// <summary>
    /// Updates positions of entity-attached lights and selects up to <paramref name="maxLights"/> nearest
    /// enabled point lights within <paramref name="maxDistance"/> (+ light radius) of the camera.
    /// </summary>
    public int CollectNearest(
        Vector3 cameraPos,
        int maxLights,
        float maxDistance,
        Span<Vector4> posRadiusOut,
        Span<Vector4> colorIntensityOut)
    {
        int cap = Math.Min(Math.Min(maxLights, posRadiusOut.Length), colorIntensityOut.Length);
        if (cap <= 0 || _lights.Count == 0)
            return 0;

        _sortScratch.Clear();
        foreach (var light in _lights.Values)
        {
            if (!light.IsAlive || !light.Enabled || light.Intensity <= 0.001f || light.Radius <= 0.1f)
                continue;

            if (!string.IsNullOrWhiteSpace(light.AttachedEntityId) && _entities is not null)
            {
                if (_entities.TryGet(light.AttachedEntityId, out var ent) && ent.IsAlive)
                {
                    if (!ent.Visible) continue;
                    light.Position = ent.TransformLocalPoint(light.LocalOffset);
                }
            }

            float maxReach = maxDistance + light.Radius;
            float distSq = Vector3.DistanceSquared(cameraPos, light.Position);
            if (distSq > maxReach * maxReach)
                continue;

            _sortScratch.Add((distSq, light));
        }

        if (_sortScratch.Count == 0)
            return 0;

        if (_sortScratch.Count > cap)
            _sortScratch.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));

        int count = Math.Min(cap, _sortScratch.Count);
        for (int i = 0; i < count; i++)
        {
            var l = _sortScratch[i].Light;
            posRadiusOut[i] = new Vector4(l.Position.X, l.Position.Y, l.Position.Z, l.Radius);
            colorIntensityOut[i] = new Vector4(l.Color.X, l.Color.Y, l.Color.Z, l.Intensity);
        }

        return count;
    }

    [LuaBindingGroup("Point lights")]
    [LuaBinding("Lighting.CreatePointLight", "opts:any", "PointLightLuaHandle", "create point light.")]
    [LuaBinding("Lighting.Get", "id:string", "PointLightLuaHandle|nil", "get.")]
    [LuaBinding("Lighting.Count", "", "integer", "count.")]
    [LuaBinding("Lighting.GetAll", "", "PointLightLuaHandle[]", "get all.")]
    [LuaBinding("Lighting.Clear", "", "void", "clear.")]
    [LuaBindingType(typeof(PointLightLuaHandle))]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);
        lua.RegisterType<PointLightLuaHandle>();

        lua.RegisterFunction("Lighting.CreatePointLight", new Func<DynValue, PointLightLuaHandle>(opts =>
        {
            var pos = Vector3.Zero;
            var col = new Vector3(1.0f, 0.88f, 0.65f);
            float intensity = 1.4f;
            float radius = 10.0f;
            bool enabled = true;
            string? id = null;

            if (opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var x = t.Get("x"); var y = t.Get("y"); var z = t.Get("z");
                if (x.Type == DataType.Number) pos.X = (float)x.Number;
                if (y.Type == DataType.Number) pos.Y = (float)y.Number;
                if (z.Type == DataType.Number) pos.Z = (float)z.Number;

                var c = t.Get("color");
                if (c.Type == DataType.Table && c.Table is not null)
                {
                    var ct = c.Table;
                    float r = ReadColorChannel(ct, "r", 1, 1f);
                    float g = ReadColorChannel(ct, "g", 2, 0.88f);
                    float b = ReadColorChannel(ct, "b", 3, 0.65f);
                    if (r > 1.001f || g > 1.001f || b > 1.001f) { r /= 255f; g /= 255f; b /= 255f; }
                    col = new Vector3(r, g, b);
                }

                var iv = t.Get("intensity"); if (iv.Type == DataType.Number) intensity = (float)iv.Number;
                var rv = t.Get("radius"); if (rv.Type == DataType.Number) radius = (float)rv.Number;
                var ev = t.Get("enabled"); if (!ev.IsNil()) enabled = ev.CastToBool();
                var idv = t.Get("id"); if (idv.Type == DataType.String) id = idv.String;
            }

            var node = Create(pos, col, intensity, radius, enabled, id);
            return _handles[node.Id];
        }));

        lua.RegisterFunction("Lighting.Get", new Func<string, PointLightLuaHandle?>(id =>
            !string.IsNullOrWhiteSpace(id) && _handles.TryGetValue(id.Trim(), out var h) && h.IsValid() ? h : null));

        lua.RegisterFunction("Lighting.Count", new Func<int>(() => _lights.Count));

        lua.RegisterFunction("Lighting.GetAll", new Func<DynValue>(() =>
        {
            var tbl = lua.CreateTable();
            int idx = 1;
            foreach (var h in _handles.Values)
            {
                if (h.IsValid())
                    tbl[idx++] = UserData.Create(h);
            }
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("Lighting.Clear", new Action(Clear));
    }

    private void OnEntityDestroying(EntityNode entity)
    {
        ClearEntityLight(entity.EntityId);
    }

    private static float ReadColorChannel(Table t, string name, int index, float fallback)
    {
        var v = t.Get(name);
        if (v.Type == DataType.Number) return (float)v.Number;
        var vi = t.Get(index);
        if (vi.Type == DataType.Number) return (float)vi.Number;
        return fallback;
    }
}
