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

using System.Numerics;
using LunarRay.Assets;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.IO;
using LunarRay.Core.Rendering;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Entities;

/// <summary>
/// Per-face or whole-entity texture override for spawned entities/models (Cube 2 Texture Mode).
/// </summary>
public sealed record SurfaceTextureOverride(
    string Texture,
    float OffsetU = 0f,
    float OffsetV = 0f,
    float ScaleU = 1f,
    float ScaleV = 1f,
    float RotationDeg = 0f);

/// <summary>
/// World-space entity instance hosted under World/Objects.
/// Uses flyweight prefab scripts paired with a per-instance Lua state table,
/// AABB collision bounds, access profile, and lightweight 3D rendering.
/// </summary>
public sealed class EntityNode : Node3D
{
    private Vector3 _localSize = Vector3.One;
    private Vector3 _localOffset = new(0f, 0.5f, 0f);
    private Vector3 _worldBoundsMin;
    private Vector3 _worldBoundsMax;
    private readonly HashSet<string> _tags = new(StringComparer.OrdinalIgnoreCase);

    public string EntityId { get; }
    public string PrefabId { get; }
    public string DisplayName { get; set; }
    public bool IsAlive { get; internal set; } = true;
    public bool IsReplica { get; internal set; }
    public bool IsSolid { get; set; } = true;

    public Color Color { get; set; } = new(165, 175, 190, 255);
    public bool IsEmissive { get; set; }
    public bool DrawWireframeBorder { get; set; } = true;
    public string VisualShape { get; set; } = "box";
    public string? VisualTexture { get; set; }
    public string? VisualActiveTexture { get; set; }
    public string? VisualEmissiveTexture { get; set; }
    public string? VisualLabel { get; set; }
    public string? VisualModel { get; set; }
    public string? VisualMtlOverride { get; set; }
    public Dictionary<string, Color>? VisualMaterialColors { get; set; }
    public Dictionary<string, SurfaceTextureOverride>? SurfaceOverrides { get; private set; }
    private int _surfaceOverrideRevision;
    private int _builtObjOverrideRevision = -1;
    private readonly List<(Mesh Mesh, Texture2D? Texture)> _objOverrideMeshes = [];
    private int _builtVoxelOverrideRevision = -1;
    private long _builtVoxelGridMeshRevision = -1;
    private readonly List<(Mesh Mesh, Texture2D? Texture)> _voxelOverrideMeshes = [];
    private readonly List<OctreeChunkStreamer.VoxelGpuMeshEntry> _voxelUnoverriddenMeshes = [];
    public Vector3 VisualScale { get; set; } = Vector3.One;
    public Vector3 VisualOffset { get; set; } = Vector3.Zero;
    public IReadOnlyList<PrefabVoxelEntry>? VoxelVisuals { get; internal set; }

    public Vector3 LocalSize => _localSize;
    public Vector3 LocalOffset => _localOffset;
    public Vector3 WorldBoundsMin => _worldBoundsMin;
    public Vector3 WorldBoundsMax => _worldBoundsMax;
    public Vector3 WorldCenter => (_worldBoundsMin + _worldBoundsMax) * 0.5f;

    public EntityAccessProfile Access { get; } = new();
    public EntityIOComponent? IO { get; internal set; }
    internal IONetworkManager? IONetwork { get; set; }
    public NpcAgentComponent? Ai { get; internal set; }
    public EntityAffordances? CustomAffordances { get; set; }
    public Table? StateTable { get; internal set; }
    public CompiledScriptBinding? PrefabScript { get; internal set; }
    public IReadOnlyCollection<string> Tags => _tags;

    public VoxelGridComponent? VoxelGrid { get; internal set; }
    internal OctreeChunkStreamer? RenderStreamer { get; set; }
    internal WorldContentRegistry? RenderContentRegistry { get; set; }

    public EntityNode? ParentGrid { get; internal set; }
    public VoxelGridCell? AttachedSupportCell { get; internal set; }
    public Vector3 AttachedLocalOffset { get; internal set; }
    public float AttachedLocalYawDeg { get; internal set; }
    internal List<EntityNode> AttachedChildren { get; } = [];

    internal Action<EntityNode>? OnBoundsChanged { get; set; }

    public EntityNode(string entityId, string prefabId, string displayName)
    {
        EntityId = entityId;
        PrefabId = prefabId;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? prefabId : displayName;
        Name = entityId;
        RecalculateWorldBounds();
    }

    public void SetTransform(Vector3 position, float? yawDeg = null)
    {
        Position = position;
        if (yawDeg.HasValue)
            RotationEulerDeg = new Vector3(RotationEulerDeg.X, NormalizeYaw(yawDeg.Value), RotationEulerDeg.Z);
        NotifyBoundsChanged();
    }

    public void SetPosition(Vector3 position)
    {
        Position = position;
        NotifyBoundsChanged();
    }

    public void SetYaw(float yawDeg)
    {
        RotationEulerDeg = new Vector3(RotationEulerDeg.X, NormalizeYaw(yawDeg), RotationEulerDeg.Z);
        NotifyBoundsChanged();
    }

    public float GetYaw() => RotationEulerDeg.Y;

    public void SetLocalBounds(Vector3 size, Vector3 offset)
    {
        _localSize = new Vector3(
            MathF.Max(0.05f, size.X),
            MathF.Max(0.05f, size.Y),
            MathF.Max(0.05f, size.Z));
        _localOffset = offset;
        NotifyBoundsChanged();
    }

    public bool AddTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        return _tags.Add(tag.Trim());
    }

    public bool RemoveTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        return _tags.Remove(tag.Trim());
    }

    public bool HasTag(string tag)
        => !string.IsNullOrWhiteSpace(tag) && _tags.Contains(tag.Trim());

    public Vector3 TransformLocalPoint(Vector3 localPoint)
    {
        float rad = RotationEulerDeg.Y * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        float rx = (localPoint.X * c) + (localPoint.Z * s);
        float rz = (-localPoint.X * s) + (localPoint.Z * c);
        return new Vector3(
            Position.X + (rx * Scale.X),
            Position.Y + (localPoint.Y * Scale.Y),
            Position.Z + (rz * Scale.Z));
    }

    public void RecalculateWorldBounds()
    {
        float rad = RotationEulerDeg.Y * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);

        var sx = MathF.Abs(Scale.X);
        var sy = MathF.Abs(Scale.Y);
        var sz = MathF.Abs(Scale.Z);

        float hx = (_localSize.X * 0.5f) * sx;
        float hy = (_localSize.Y * 0.5f) * sy;
        float hz = (_localSize.Z * 0.5f) * sz;

        // World-space rotated AABB half-extents for arbitrary yaw rotation
        float worldHx = (MathF.Abs(c) * hx) + (MathF.Abs(s) * hz);
        float worldHz = (MathF.Abs(s) * hx) + (MathF.Abs(c) * hz);

        var center = TransformLocalPoint(_localOffset);
        _worldBoundsMin = new Vector3(center.X - worldHx, center.Y - hy, center.Z - worldHz);
        _worldBoundsMax = new Vector3(center.X + worldHx, center.Y + hy, center.Z + worldHz);
    }

    public void SyncBoundsFromVoxelGrid()
    {
        if (VoxelGrid is null)
            return;
        var (size, offset) = VoxelGrid.ComputeEntityLocalBounds();
        SetLocalBounds(size, offset);
    }

    internal void SyncFromParentGrid()
    {
        if (ParentGrid is null || !ParentGrid.IsAlive)
            return;
        var worldPos = ParentGrid.TransformLocalPoint(AttachedLocalOffset);
        float worldYaw = NormalizeYaw(ParentGrid.GetYaw() + AttachedLocalYawDeg);
        SetTransform(worldPos, worldYaw);
    }

    private void NotifyBoundsChanged()
    {
        RecalculateWorldBounds();
        OnBoundsChanged?.Invoke(this);

        if (AttachedChildren.Count > 0)
        {
            for (int i = 0; i < AttachedChildren.Count; i++)
            {
                if (AttachedChildren[i].IsAlive)
                    AttachedChildren[i].SyncFromParentGrid();
            }
        }
    }

    public override void Draw3D()
    {
        if (!Visible || !IsAlive)
            return;

        // Guard for headless/unit-test execution when no Raylib OpenGL context is active
        if (!Raylib.IsWindowReady())
            return;

        if (VoxelGrid is not null && RenderStreamer is not null)
        {
            if (RenderStreamer.EntityRenderFrustum is { } frustum)
            {
                var (min, max) = VoxelGrid.GetRenderBounds(Position, RotationEulerDeg.Y, Scale);
                if (!frustum.IntersectsAabb(min, max)) return;
            }
            if (SurfaceOverrides is { Count: > 0 })
                RenderStreamer.VoxelEntityDrawCalls += DrawVoxelGridWithSurfaceOverrides(RenderStreamer, RenderContentRegistry);
            else
                RenderStreamer.VoxelEntityDrawCalls += VoxelGrid.Draw3D(RenderStreamer, RenderContentRegistry, Position, RotationEulerDeg.Y, Scale);
            return;
        }

        if (HasGeometry)
        {
            base.Draw3D();
            return;
        }

        if (!string.IsNullOrWhiteSpace(VisualModel))
        {
            Material? litMat = null;
            if (RenderStreamer is not null && RenderStreamer.TryGetVertexColorLitMaterial(out var streamerMat))
                litMat = streamerMat;

            var modelAsset = ModelAssetCache.Shared.GetOrLoad(
                VisualModel,
                ensureGpu: true,
                VisualMtlOverride,
                VisualMaterialColors,
                litMat?.Shader);

            if (modelAsset is not null)
            {
                float rad = RotationEulerDeg.Y * (MathF.PI / 180f);
                var combinedScale = new Vector3(
                    MathF.Max(0.01f, VisualScale.X * Scale.X),
                    MathF.Max(0.01f, VisualScale.Y * Scale.Y),
                    MathF.Max(0.01f, VisualScale.Z * Scale.Z));
                var worldTransform = Matrix4x4.CreateTranslation(modelAsset.OriginOffset)
                                   * Matrix4x4.CreateScale(combinedScale)
                                   * Matrix4x4.CreateRotationY(rad)
                                   * Matrix4x4.CreateTranslation(Position + VisualOffset);

                if (SurfaceOverrides is { Count: > 0 } && modelAsset.IsObjFormat && modelAsset.CpuObj is not null)
                {
                    DrawObjWithSurfaceOverrides(modelAsset, worldTransform, litMat);
                }
                else
                {
                    DrawModelWithOptionalOverride(modelAsset, worldTransform, litMat);
                }

                if (DrawWireframeBorder)
                {
                    var borderSize = new Vector3(
                        MathF.Max(0.02f, _localSize.X * combinedScale.X),
                        MathF.Max(0.02f, _localSize.Y * combinedScale.Y),
                        MathF.Max(0.02f, _localSize.Z * combinedScale.Z));
                    Rlgl.PushMatrix();
                    Rlgl.Translatef(Position.X, Position.Y, Position.Z);
                    if (MathF.Abs(RotationEulerDeg.Y) > 0.001f)
                        Rlgl.Rotatef(RotationEulerDeg.Y, 0f, 1f, 0f);
                    Raylib.DrawCubeWires(_localOffset + VisualOffset, borderSize.X, borderSize.Y, borderSize.Z, new Color(24, 28, 36, 210));
                    Rlgl.PopMatrix();
                }
                return;
            }
        }

        var drawSize = new Vector3(
            MathF.Max(0.02f, _localSize.X * VisualScale.X * Scale.X),
            MathF.Max(0.02f, _localSize.Y * VisualScale.Y * Scale.Y),
            MathF.Max(0.02f, _localSize.Z * VisualScale.Z * Scale.Z));

        var localCenter = _localOffset + VisualOffset;
        var fillColor = IsEmissive ? BoostEmissive(Color) : Color;
        var borderColor = IsEmissive
            ? new Color(255, 250, 210, 240)
            : new Color(24, 28, 36, 210);

        Rlgl.PushMatrix();
        Rlgl.Translatef(Position.X, Position.Y, Position.Z);
        if (MathF.Abs(RotationEulerDeg.Y) > 0.001f)
            Rlgl.Rotatef(RotationEulerDeg.Y, 0f, 1f, 0f);

        if (string.Equals(VisualShape, "voxels", StringComparison.OrdinalIgnoreCase) &&
            VoxelVisuals is { Count: > 0 })
        {
            for (int i = 0; i < VoxelVisuals.Count; i++)
            {
                var v = VoxelVisuals[i];
                var vPos = new Vector3(v.X + 0.5f, v.Y + 0.5f, v.Z + 0.5f) + VisualOffset;
                Raylib.DrawCube(vPos, VisualScale.X, VisualScale.Y, VisualScale.Z, fillColor);
                if (DrawWireframeBorder)
                    Raylib.DrawCubeWires(vPos, VisualScale.X, VisualScale.Y, VisualScale.Z, borderColor);
            }
        }
        else
        {
            if (SurfaceOverrides is { Count: > 0 })
            {
                DrawBoxWithSurfaceOverrides(localCenter, drawSize, fillColor);
            }
            else if (TryResolveVisualTexture(out var tex, out float u0, out float v0, out float u1, out float v1))
            {
                Color tint = IsEmissive ? Color.White : new Color((byte)235, (byte)240, (byte)248, Color.A);
                if (TryBeginEmissiveShader())
                {
                    DrawTexturedBox(localCenter, drawSize, tex, tint, u0, v0, u1, v1);
                    Raylib.EndShaderMode();
                }
                else
                    DrawTexturedBox(localCenter, drawSize, tex, tint, u0, v0, u1, v1);
            }
            else
            {
                Raylib.DrawCube(localCenter, drawSize.X, drawSize.Y, drawSize.Z, fillColor);
            }
            if (DrawWireframeBorder)
                Raylib.DrawCubeWires(localCenter, drawSize.X + 0.004f, drawSize.Y + 0.004f, drawSize.Z + 0.004f, borderColor);
            if (IsEmissive)
                Raylib.DrawCubeWires(localCenter, drawSize.X + 0.03f, drawSize.Y + 0.03f, drawSize.Z + 0.03f, new Color(fillColor.R, fillColor.G, fillColor.B, (byte)135));
        }

        Rlgl.PopMatrix();
    }

    private static readonly Dictionary<string, Texture2D?> _assetTextureCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Texture2D> _labelTextureCache = new(StringComparer.Ordinal);
    private static Shader _emissiveShader;
    private static int _emissiveMapLocation = -1;
    private static bool _emissiveShaderAttempted;

    // Device box textures are drawn with Raylib's unlit shader. The emissive map is
    // an RGB contribution (black means none), sampled at the current color tile UV.
    private bool TryBeginEmissiveShader()
    {
        if (string.IsNullOrWhiteSpace(VisualEmissiveTexture))
            return false;
        string path = VisualEmissiveTexture.Trim();
        if (!_assetTextureCache.TryGetValue(path, out var map))
        {
            map = LoadTextureFromAssets(path);
            _assetTextureCache[path] = map;
        }
        if (!map.HasValue || map.Value.Id == 0)
            return false;
        if (!_emissiveShaderAttempted)
        {
            _emissiveShaderAttempted = true;
            _emissiveShader = Raylib.LoadShaderFromMemory(null, """
                #version 330
                in vec2 fragTexCoord;
                in vec4 fragColor;
                uniform sampler2D texture0;
                uniform sampler2D emissiveMap;
                uniform vec4 colDiffuse;
                out vec4 finalColor;
                void main() {
                    vec4 base = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
                    vec3 emission = texture(emissiveMap, fragTexCoord).rgb;
                    finalColor = vec4(max(base.rgb, emission * base.a), base.a);
                }
                """);
            if (_emissiveShader.Id != 0 && _emissiveShader.Id != Rlgl.GetShaderIdDefault())
                _emissiveMapLocation = Raylib.GetShaderLocation(_emissiveShader, "emissiveMap");
        }
        if (_emissiveMapLocation < 0)
            return false;
        Raylib.BeginShaderMode(_emissiveShader);
        Raylib.SetShaderValueTexture(_emissiveShader, _emissiveMapLocation, map.Value);
        return true;
    }

    private bool TryResolveVisualTexture(out Texture2D texture, out float u0, out float v0, out float u1, out float v1)
    {
        texture = default;
        u0 = 0f; v0 = 0f; u1 = 1f; v1 = 1f;
        if (!Raylib.IsWindowReady())
            return false;

        string? texSpec = (IsEmissive && !string.IsNullOrWhiteSpace(VisualActiveTexture))
            ? VisualActiveTexture
            : VisualTexture;

        if (!string.IsNullOrWhiteSpace(texSpec))
        {
            var atlasRef = TextureAtlasRef.Parse(texSpec);
            if (!string.IsNullOrWhiteSpace(atlasRef.FilePath))
            {
                if (!_assetTextureCache.TryGetValue(atlasRef.FilePath, out var cached))
                {
                    cached = LoadTextureFromAssets(atlasRef.FilePath);
                    _assetTextureCache[atlasRef.FilePath] = cached;
                }
                if (cached.HasValue && cached.Value.Id != 0)
                {
                    texture = cached.Value;
                    (u0, v0, u1, v1) = atlasRef.ComputeUvRect(texture.Width, texture.Height);
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(VisualLabel))
        {
            string key = $"{VisualLabel}|{Color.R},{Color.G},{Color.B}|{(IsEmissive ? 1 : 0)}";
            if (!_labelTextureCache.TryGetValue(key, out var labelTex))
            {
                labelTex = BakeLabelTexture(VisualLabel, Color, IsEmissive);
                _labelTextureCache[key] = labelTex;
            }
            if (labelTex.Id != 0)
            {
                texture = labelTex;
                return true;
            }
        }

        return false;
    }

    private static Texture2D? LoadTextureFromAssets(string vfsPath)
    {
        try
        {
            if (!AssetLoader.Exists(vfsPath))
                return null;
            byte[] bytes = AssetLoader.ReadAllBytes(vfsPath);
            if (bytes.Length == 0)
                return null;
            string ext = Path.GetExtension(vfsPath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
            var img = Raylib.LoadImageFromMemory(ext, bytes);
            if (img.Width <= 0 || img.Height <= 0)
                return null;
            var tex = Raylib.LoadTextureFromImage(img);
            Raylib.UnloadImage(img);
            Raylib.SetTextureFilter(tex, TextureFilter.Point);
            Raylib.SetTextureWrap(tex, TextureWrap.Clamp);
            return tex;
        }
        catch
        {
            return null;
        }
    }

    private static Texture2D BakeLabelTexture(string label, Color baseColor, bool emissive)
    {
        const int size = 64;
        var bg = emissive ? BoostEmissive(baseColor) : baseColor;
        var border = new Color((byte)Math.Max(0, bg.R - 55), (byte)Math.Max(0, bg.G - 55), (byte)Math.Max(0, bg.B - 55), (byte)255);
        var img = Raylib.GenImageColor(size, size, bg);
        Raylib.ImageDrawRectangleLines(ref img, new Rectangle(2, 2, size - 4, size - 4), 2, border);

        string text = label.Length > 8 ? label[..8] : label;
        int fontSize = text.Length <= 3 ? 20 : (text.Length <= 5 ? 14 : 10);
        int textW = Raylib.MeasureText(text, fontSize);
        int tx = Math.Max(4, (size - textW) / 2);
        int ty = Math.Max(4, (size - fontSize) / 2);
        var fg = emissive ? Color.White : new Color((byte)235, (byte)242, (byte)250, (byte)255);
        Raylib.ImageDrawText(ref img, text, tx, ty, fontSize, fg);

        var tex = Raylib.LoadTextureFromImage(img);
        Raylib.UnloadImage(img);
        Raylib.SetTextureFilter(tex, TextureFilter.Point);
        Raylib.SetTextureWrap(tex, TextureWrap.Clamp);
        return tex;
    }

    private static void DrawTexturedBox(
        Vector3 center,
        Vector3 size,
        Texture2D texture,
        Color tint,
        float u0 = 0f,
        float v0 = 0f,
        float u1 = 1f,
        float v1 = 1f)
    {
        float hx = size.X * 0.5f;
        float hy = size.Y * 0.5f;
        float hz = size.Z * 0.5f;
        float x0 = center.X - hx, x1 = center.X + hx;
        float y0 = center.Y - hy, y1 = center.Y + hy;
        float z0 = center.Z - hz, z1 = center.Z + hz;

        Rlgl.SetTexture(texture.Id);
        Rlgl.Begin(DrawMode.Quads);
        Rlgl.Color4ub(tint.R, tint.G, tint.B, tint.A);

        // Front (+Z)
        Rlgl.Normal3f(0f, 0f, 1f);
        Rlgl.TexCoord2f(u0, v1); Rlgl.Vertex3f(x0, y0, z1);
        Rlgl.TexCoord2f(u1, v1); Rlgl.Vertex3f(x1, y0, z1);
        Rlgl.TexCoord2f(u1, v0); Rlgl.Vertex3f(x1, y1, z1);
        Rlgl.TexCoord2f(u0, v0); Rlgl.Vertex3f(x0, y1, z1);

        // Back (-Z)
        Rlgl.Normal3f(0f, 0f, -1f);
        Rlgl.TexCoord2f(u1, v1); Rlgl.Vertex3f(x0, y0, z0);
        Rlgl.TexCoord2f(u1, v0); Rlgl.Vertex3f(x0, y1, z0);
        Rlgl.TexCoord2f(u0, v0); Rlgl.Vertex3f(x1, y1, z0);
        Rlgl.TexCoord2f(u0, v1); Rlgl.Vertex3f(x1, y0, z0);

        // Top (+Y)
        Rlgl.Normal3f(0f, 1f, 0f);
        Rlgl.TexCoord2f(u0, v0); Rlgl.Vertex3f(x0, y1, z0);
        Rlgl.TexCoord2f(u0, v1); Rlgl.Vertex3f(x0, y1, z1);
        Rlgl.TexCoord2f(u1, v1); Rlgl.Vertex3f(x1, y1, z1);
        Rlgl.TexCoord2f(u1, v0); Rlgl.Vertex3f(x1, y1, z0);

        // Bottom (-Y)
        Rlgl.Normal3f(0f, -1f, 0f);
        Rlgl.TexCoord2f(u1, v0); Rlgl.Vertex3f(x0, y0, z0);
        Rlgl.TexCoord2f(u0, v0); Rlgl.Vertex3f(x1, y0, z0);
        Rlgl.TexCoord2f(u0, v1); Rlgl.Vertex3f(x1, y0, z1);
        Rlgl.TexCoord2f(u1, v1); Rlgl.Vertex3f(x0, y0, z1);

        // Right (+X)
        Rlgl.Normal3f(1f, 0f, 0f);
        Rlgl.TexCoord2f(u1, v1); Rlgl.Vertex3f(x1, y0, z0);
        Rlgl.TexCoord2f(u1, v0); Rlgl.Vertex3f(x1, y1, z0);
        Rlgl.TexCoord2f(u0, v0); Rlgl.Vertex3f(x1, y1, z1);
        Rlgl.TexCoord2f(u0, v1); Rlgl.Vertex3f(x1, y0, z1);

        // Left (-X)
        Rlgl.Normal3f(-1f, 0f, 0f);
        Rlgl.TexCoord2f(u0, v1); Rlgl.Vertex3f(x0, y0, z0);
        Rlgl.TexCoord2f(u1, v1); Rlgl.Vertex3f(x0, y0, z1);
        Rlgl.TexCoord2f(u1, v0); Rlgl.Vertex3f(x0, y1, z1);
        Rlgl.TexCoord2f(u0, v0); Rlgl.Vertex3f(x0, y1, z0);

        Rlgl.End();
        Rlgl.SetTexture(0);
    }

    public override void Unload()
    {
        UnloadObjOverrideMeshes();
        UnloadVoxelGridOverrideMeshes();
        VoxelGrid?.Dispose();
        base.Unload();
    }

    public void SetSurfaceOverride(string slot, SurfaceTextureOverride ov)
    {
        if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(ov.Texture))
            return;

        string normSlot = NormalizeSurfaceSlot(slot);
        SurfaceOverrides ??= new Dictionary<string, SurfaceTextureOverride>(StringComparer.OrdinalIgnoreCase);
        SurfaceOverrides[normSlot] = ov with
        {
            Texture = ov.Texture.Trim(),
            ScaleU = Math.Clamp(ov.ScaleU, 0.0625f, 32f),
            ScaleV = Math.Clamp(ov.ScaleV, 0.0625f, 32f),
        };
        _surfaceOverrideRevision++;
    }

    public bool ClearSurfaceOverride(string? slot = null)
    {
        if (SurfaceOverrides is null || SurfaceOverrides.Count == 0)
            return false;

        if (string.IsNullOrWhiteSpace(slot))
        {
            SurfaceOverrides = null;
            _surfaceOverrideRevision++;
            return true;
        }

        string normSlot = NormalizeSurfaceSlot(slot);
        bool removed = SurfaceOverrides.Remove(normSlot);
        if (normSlot == "all")
        {
            SurfaceOverrides = null;
            removed = true;
        }
        else if (SurfaceOverrides.Count == 0)
        {
            SurfaceOverrides = null;
        }

        if (removed)
            _surfaceOverrideRevision++;
        if (SurfaceOverrides is null)
        {
            UnloadObjOverrideMeshes();
            UnloadVoxelGridOverrideMeshes();
        }
        return removed;
    }

    public bool TryResolveSurfaceOverride(string faceName, out SurfaceTextureOverride ov)
    {
        ov = default!;
        if (SurfaceOverrides is null || SurfaceOverrides.Count == 0)
            return false;

        string norm = NormalizeSurfaceSlot(faceName);
        if (SurfaceOverrides.TryGetValue(norm, out ov!))
            return true;

        bool isSide = norm is "front" or "back" or "left" or "right";
        if (isSide && SurfaceOverrides.TryGetValue("sides", out ov!))
            return true;

        return SurfaceOverrides.TryGetValue("all", out ov!);
    }

    public string ResolveLocalFaceFromWorldNormal(Vector3 worldNormal)
    {
        float rad = -RotationEulerDeg.Y * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        var local = new Vector3(
            (worldNormal.X * c) + (worldNormal.Z * s),
            worldNormal.Y,
            (-worldNormal.X * s) + (worldNormal.Z * c));
        return ResolveLocalFaceFromVector(local);
    }

    public static string ResolveLocalFaceFromVector(Vector3 localNormal)
    {
        float ax = MathF.Abs(localNormal.X);
        float ay = MathF.Abs(localNormal.Y);
        float az = MathF.Abs(localNormal.Z);
        if (ay >= ax && ay >= az)
            return localNormal.Y >= 0f ? "top" : "bottom";
        if (az >= ax && az >= ay)
            return localNormal.Z >= 0f ? "front" : "back";
        return localNormal.X >= 0f ? "right" : "left";
    }

    private static string NormalizeSurfaceSlot(string slot) => slot.Trim().ToLowerInvariant() switch
    {
        "all" or "*" => "all",
        "top" or "up" or "+y" => "top",
        "bottom" or "down" or "-y" => "bottom",
        "sides" or "side" => "sides",
        "front" or "+z" or "south" => "front",
        "back" or "-z" or "north" => "back",
        "right" or "+x" or "east" => "right",
        "left" or "-x" or "west" => "left",
        _ => slot.Trim().ToLowerInvariant(),
    };

    private static bool TryResolveAssetTextureSpec(
        string? texSpec,
        out Texture2D texture,
        out float u0,
        out float v0,
        out float u1,
        out float v1,
        out bool isAtlasTile)
    {
        texture = default;
        u0 = 0f; v0 = 0f; u1 = 1f; v1 = 1f;
        isAtlasTile = false;
        if (!Raylib.IsWindowReady() || string.IsNullOrWhiteSpace(texSpec))
            return false;

        var atlasRef = TextureAtlasRef.Parse(texSpec);
        if (string.IsNullOrWhiteSpace(atlasRef.FilePath))
            return false;

        if (!_assetTextureCache.TryGetValue(atlasRef.FilePath, out var cached))
        {
            cached = LoadTextureFromAssets(atlasRef.FilePath);
            _assetTextureCache[atlasRef.FilePath] = cached;
        }
        if (cached is not { } validTex || validTex.Id == 0)
            return false;

        texture = validTex;
        isAtlasTile = atlasRef.IsAtlasTile;
        (u0, v0, u1, v1) = atlasRef.ComputeUvRect(texture.Width, texture.Height);
        return true;
    }

    private static Vector2 TransformFaceUv(float lu, float lv, in SurfaceTextureOverride ov, float u0, float v0, float u1, float v1, bool isAtlasTile)
    {
        float x = lu - 0.5f;
        float y = lv - 0.5f;
        if (MathF.Abs(ov.RotationDeg) > 0.01f)
        {
            float rad = ov.RotationDeg * (MathF.PI / 180f);
            float c = MathF.Cos(rad);
            float s = MathF.Sin(rad);
            (x, y) = ((x * c) - (y * s), (x * s) + (y * c));
        }

        float tu = (x * ov.ScaleU) + 0.5f + ov.OffsetU;
        float tv = (y * ov.ScaleV) + 0.5f + ov.OffsetV;

        if (!isAtlasTile)
            return new Vector2(tu, tv);

        float wu = tu - MathF.Floor(tu);
        float wv = tv - MathF.Floor(tv);
        return new Vector2(u0 + wu * (u1 - u0), v0 + wv * (v1 - v0));
    }

    private void DrawBoxWithSurfaceOverrides(Vector3 center, Vector3 size, Color fallbackColor)
    {
        float hx = size.X * 0.5f;
        float hy = size.Y * 0.5f;
        float hz = size.Z * 0.5f;
        float x0 = center.X - hx, x1 = center.X + hx;
        float y0 = center.Y - hy, y1 = center.Y + hy;
        float z0 = center.Z - hz, z1 = center.Z + hz;

        bool hasDefaultTex = TryResolveVisualTexture(out var defTex, out float du0, out float dv0, out float du1, out float dv1);
        Color texTint = IsEmissive ? Color.White : new Color((byte)235, (byte)240, (byte)248, Color.A);

        DrawBoxFace("front", new(0f, 0f, 1f), new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1), 0f, 1f, 1f, 1f, 1f, 0f, 0f, 0f);
        DrawBoxFace("back", new(0f, 0f, -1f), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0), new(x1, y0, z0), 1f, 1f, 1f, 0f, 0f, 0f, 0f, 1f);
        DrawBoxFace("top", new(0f, 1f, 0f), new(x0, y1, z0), new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), 0f, 0f, 0f, 1f, 1f, 1f, 1f, 0f);
        DrawBoxFace("bottom", new(0f, -1f, 0f), new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1), 1f, 0f, 0f, 0f, 0f, 1f, 1f, 1f);
        DrawBoxFace("right", new(1f, 0f, 0f), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1), 1f, 1f, 1f, 0f, 0f, 0f, 0f, 1f);
        DrawBoxFace("left", new(-1f, 0f, 0f), new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0), 0f, 1f, 1f, 1f, 1f, 0f, 0f, 0f);

        void DrawBoxFace(
            string face, Vector3 n,
            Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            float lu0, float lv0, float lu1, float lv1, float lu2, float lv2, float lu3, float lv3)
        {
            if (TryResolveSurfaceOverride(face, out var ov)
                && TryResolveAssetTextureSpec(ov.Texture, out var ovTex, out float ou0, out float ov0, out float ou1, out float ov1, out bool isAtlas))
            {
                if (!isAtlas)
                    Raylib.SetTextureWrap(ovTex, TextureWrap.Repeat);

                var uv0 = TransformFaceUv(lu0, lv0, ov, ou0, ov0, ou1, ov1, isAtlas);
                var uv1 = TransformFaceUv(lu1, lv1, ov, ou0, ov0, ou1, ov1, isAtlas);
                var uv2 = TransformFaceUv(lu2, lv2, ov, ou0, ov0, ou1, ov1, isAtlas);
                var uv3 = TransformFaceUv(lu3, lv3, ov, ou0, ov0, ou1, ov1, isAtlas);

                Rlgl.SetTexture(ovTex.Id);
                Rlgl.Begin(DrawMode.Quads);
                Rlgl.Color4ub(Color.White.R, Color.White.G, Color.White.B, Color.A);
                Rlgl.Normal3f(n.X, n.Y, n.Z);
                Rlgl.TexCoord2f(uv0.X, uv0.Y); Rlgl.Vertex3f(p0.X, p0.Y, p0.Z);
                Rlgl.TexCoord2f(uv1.X, uv1.Y); Rlgl.Vertex3f(p1.X, p1.Y, p1.Z);
                Rlgl.TexCoord2f(uv2.X, uv2.Y); Rlgl.Vertex3f(p2.X, p2.Y, p2.Z);
                Rlgl.TexCoord2f(uv3.X, uv3.Y); Rlgl.Vertex3f(p3.X, p3.Y, p3.Z);
                Rlgl.End();
                Rlgl.SetTexture(0);
                return;
            }

            if (hasDefaultTex)
            {
                Rlgl.SetTexture(defTex.Id);
                Rlgl.Begin(DrawMode.Quads);
                Rlgl.Color4ub(texTint.R, texTint.G, texTint.B, texTint.A);
                Rlgl.Normal3f(n.X, n.Y, n.Z);
                Rlgl.TexCoord2f(du0 + lu0 * (du1 - du0), dv0 + lv0 * (dv1 - dv0)); Rlgl.Vertex3f(p0.X, p0.Y, p0.Z);
                Rlgl.TexCoord2f(du0 + lu1 * (du1 - du0), dv0 + lv1 * (dv1 - dv0)); Rlgl.Vertex3f(p1.X, p1.Y, p1.Z);
                Rlgl.TexCoord2f(du0 + lu2 * (du1 - du0), dv0 + lv2 * (dv1 - dv0)); Rlgl.Vertex3f(p2.X, p2.Y, p2.Z);
                Rlgl.TexCoord2f(du0 + lu3 * (du1 - du0), dv0 + lv3 * (dv1 - dv0)); Rlgl.Vertex3f(p3.X, p3.Y, p3.Z);
                Rlgl.End();
                Rlgl.SetTexture(0);
                return;
            }

            Rlgl.SetTexture(0);
            Rlgl.Begin(DrawMode.Quads);
            Rlgl.Color4ub(fallbackColor.R, fallbackColor.G, fallbackColor.B, fallbackColor.A);
            Rlgl.Normal3f(n.X, n.Y, n.Z);
            Rlgl.Vertex3f(p0.X, p0.Y, p0.Z);
            Rlgl.Vertex3f(p1.X, p1.Y, p1.Z);
            Rlgl.Vertex3f(p2.X, p2.Y, p2.Z);
            Rlgl.Vertex3f(p3.X, p3.Y, p3.Z);
            Rlgl.End();
        }
    }

    private void DrawModelWithOptionalOverride(LoadedModelAsset modelAsset, Matrix4x4 worldTransform, Material? litMat)
    {
        if (SurfaceOverrides is not { Count: > 0 } || !modelAsset.HasRaylibModel || !Raylib.IsWindowReady())
        {
            ModelAssetCache.Shared.DrawModelAsset(modelAsset, worldTransform, litMat, Color);
            return;
        }

        SurfaceTextureOverride? ov = null;
        if (TryResolveSurfaceOverride("top", out var topOv)) ov = topOv;
        else if (TryResolveSurfaceOverride("front", out var frontOv)) ov = frontOv;
        else
        {
            foreach (var v in SurfaceOverrides.Values) { ov = v; break; }
        }

        if (ov is null || !TryResolveAssetTextureSpec(ov.Texture, out var tex, out _, out _, out _, out _, out _))
        {
            ModelAssetCache.Shared.DrawModelAsset(modelAsset, worldTransform, litMat, Color);
            return;
        }

        unsafe
        {
            var m = modelAsset.RaylibModel;
            var transposed = Matrix4x4.Transpose(worldTransform);
            var baseMat = litMat ?? Raylib.LoadMaterialDefault();
            for (int i = 0; i < m.MeshCount; i++)
            {
                int matIdx = m.MeshMaterial is not null ? Math.Clamp(m.MeshMaterial[i], 0, Math.Max(0, m.MaterialCount - 1)) : 0;
                var mat = (m.Materials is not null && m.MaterialCount > 0) ? m.Materials[matIdx] : baseMat;
                Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, tex);
                Raylib.DrawMesh(m.Meshes[i], mat, transposed);
            }
        }
    }

    private void DrawObjWithSurfaceOverrides(LoadedModelAsset modelAsset, Matrix4x4 worldTransform, Material? litMat)
    {
        if (_builtObjOverrideRevision != _surfaceOverrideRevision)
            RebuildObjOverrideMeshes(modelAsset);

        if (_objOverrideMeshes.Count == 0)
        {
            ModelAssetCache.Shared.DrawModelAsset(modelAsset, worldTransform, litMat, Color);
            return;
        }

        var transposed = Matrix4x4.Transpose(worldTransform);
        var baseMat = litMat ?? Raylib.LoadMaterialDefault();
        for (int i = 0; i < _objOverrideMeshes.Count; i++)
        {
            var (mesh, tex) = _objOverrideMeshes[i];
            var mat = baseMat;
            if (tex is { Id: > 0 } validTex)
                Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, validTex);
            Raylib.DrawMesh(mesh, mat, transposed);
        }
    }

    private void RebuildObjOverrideMeshes(LoadedModelAsset modelAsset)
    {
        UnloadObjOverrideMeshes();
        _builtObjOverrideRevision = _surfaceOverrideRevision;
        if (modelAsset.CpuObj is null || !Raylib.IsWindowReady())
            return;

        var span = modelAsset.BoundsMax - modelAsset.BoundsMin;
        float invX = span.X > 1e-4f ? 1f / span.X : 1f;
        float invY = span.Y > 1e-4f ? 1f / span.Y : 1f;
        float invZ = span.Z > 1e-4f ? 1f / span.Z : 1f;
        var bMin = modelAsset.BoundsMin;

        var buckets = new Dictionary<string, (Texture2D? Tex, List<float> Pos, List<float> Norm, List<float> Uv, List<byte> Col)>(StringComparer.Ordinal);

        foreach (var sm in modelAsset.CpuObj.SubMeshes)
        {
            int vertCount = sm.VertexCount;
            for (int v = 0; v + 2 < vertCount; v += 3)
            {
                int nBase = v * 3;
                var triNorm = new Vector3(sm.Normals[nBase], sm.Normals[nBase + 1], sm.Normals[nBase + 2]);
                string face = ResolveLocalFaceFromVector(triNorm);

                bool hasOv = TryResolveSurfaceOverride(face, out var ov);
                Texture2D? ovTex = null;
                float u0 = 0f, v0 = 0f, u1 = 1f, v1 = 1f;
                bool isAtlas = false;
                if (hasOv)
                {
                    hasOv = TryResolveAssetTextureSpec(ov.Texture, out var resolvedTex, out u0, out v0, out u1, out v1, out isAtlas);
                    if (hasOv)
                        ovTex = resolvedTex;
                }

                string bucketKey = hasOv && ovTex is { Id: > 0 } vt ? $"tex:{vt.Id}" : "__orig";
                if (!buckets.TryGetValue(bucketKey, out var b))
                {
                    if (hasOv && ovTex is { Id: > 0 } wrapTex && !isAtlas)
                        Raylib.SetTextureWrap(wrapTex, TextureWrap.Repeat);
                    b = (hasOv ? ovTex : null, [], [], [], []);
                    buckets[bucketKey] = b;
                }

                for (int k = 0; k < 3; k++)
                {
                    int idx = v + k;
                    int pBase = idx * 3;
                    int tBase = idx * 2;
                    int cBase = idx * 4;

                    float px = sm.Positions[pBase];
                    float py = sm.Positions[pBase + 1];
                    float pz = sm.Positions[pBase + 2];

                    b.Pos.Add(px); b.Pos.Add(py); b.Pos.Add(pz);
                    b.Norm.Add(sm.Normals[pBase]); b.Norm.Add(sm.Normals[pBase + 1]); b.Norm.Add(sm.Normals[pBase + 2]);

                    if (hasOv)
                    {
                        float lu = face switch
                        {
                            "top" or "bottom" => (px - bMin.X) * invX,
                            "front" or "back" => (px - bMin.X) * invX,
                            _ => (pz - bMin.Z) * invZ,
                        };
                        float lv = face switch
                        {
                            "top" or "bottom" => (pz - bMin.Z) * invZ,
                            _ => 1f - ((py - bMin.Y) * invY),
                        };
                        var uv = TransformFaceUv(lu, lv, ov!, u0, v0, u1, v1, isAtlas);
                        b.Uv.Add(uv.X);
                        b.Uv.Add(uv.Y);
                        b.Col.Add(255); b.Col.Add(255); b.Col.Add(255); b.Col.Add(255);
                    }
                    else
                    {
                        b.Uv.Add(sm.TexCoords[tBase]);
                        b.Uv.Add(sm.TexCoords[tBase + 1]);
                        b.Col.Add(sm.Colors[cBase]); b.Col.Add(sm.Colors[cBase + 1]); b.Col.Add(sm.Colors[cBase + 2]); b.Col.Add(sm.Colors[cBase + 3]);
                    }
                }
            }
        }

        UploadOverrideMeshBuckets(buckets, _objOverrideMeshes);
    }

    private int DrawVoxelGridWithSurfaceOverrides(OctreeChunkStreamer streamer, WorldContentRegistry? contentRegistry)
    {
        if (VoxelGrid is null || !Raylib.IsWindowReady())
            return 0;

        if (_builtVoxelOverrideRevision != _surfaceOverrideRevision || _builtVoxelGridMeshRevision != VoxelGrid.MeshRevision)
            RebuildVoxelGridOverrideMeshes(streamer, contentRegistry);

        float rad = RotationEulerDeg.Y * (MathF.PI / 180f);
        var srt = Matrix4x4.CreateTranslation(VoxelGrid.ModelOriginOffset)
                * Matrix4x4.CreateScale(Scale * VoxelGrid.VoxelScale)
                * Matrix4x4.CreateRotationY(rad)
                * Matrix4x4.CreateTranslation(Position);
        var transform = Matrix4x4.Transpose(srt);

        int drawCalls = 0;

        if (_voxelUnoverriddenMeshes.Count > 0)
        {
            bool hasAtlas = streamer.TryGetAtlasMaterial(out var atlasMaterial);
            void DrawPass(VoxelOpacity targetOpacity)
            {
                for (int i = 0; i < _voxelUnoverriddenMeshes.Count; i++)
                {
                    var entry = _voxelUnoverriddenMeshes[i];
                    if (entry.Opacity != targetOpacity)
                        continue;
                    if (entry.UsesAtlas)
                    {
                        if (hasAtlas)
                        {
                            Raylib.DrawMesh(entry.Mesh, atlasMaterial, transform);
                            drawCalls++;
                        }
                    }
                    else
                    {
                        Raylib.DrawMesh(entry.Mesh, entry.Material, transform);
                        drawCalls++;
                    }
                }
            }

            streamer.SetTerrainAlphaCutoff(0.0f);
            DrawPass(VoxelOpacity.Opaque);

            bool hasCutout = false, hasTranslucent = false;
            for (int i = 0; i < _voxelUnoverriddenMeshes.Count; i++)
            {
                if (_voxelUnoverriddenMeshes[i].Opacity == VoxelOpacity.Cutout) hasCutout = true;
                else if (_voxelUnoverriddenMeshes[i].Opacity == VoxelOpacity.Translucent) hasTranslucent = true;
            }

            if (hasCutout)
            {
                Rlgl.DisableBackfaceCulling();
                streamer.SetTerrainAlphaCutoff(0.45f);
                DrawPass(VoxelOpacity.Cutout);
                Rlgl.EnableBackfaceCulling();
            }

            if (hasTranslucent)
            {
                Rlgl.DisableBackfaceCulling();
                Rlgl.DisableDepthMask();
                streamer.SetTerrainAlphaCutoff(0.02f);
                DrawPass(VoxelOpacity.Translucent);
                Rlgl.EnableDepthMask();
                Rlgl.EnableBackfaceCulling();
            }

            streamer.SetTerrainAlphaCutoff(0.0f);
        }

        if (_voxelOverrideMeshes.Count > 0)
        {
            Material baseMat = streamer.TryGetVertexColorLitMaterial(out var streamerMat)
                ? streamerMat
                : Raylib.LoadMaterialDefault();
            for (int i = 0; i < _voxelOverrideMeshes.Count; i++)
            {
                var (mesh, tex) = _voxelOverrideMeshes[i];
                var mat = baseMat;
                if (tex is { Id: > 0 } validTex)
                    Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, validTex);
                Raylib.DrawMesh(mesh, mat, transform);
                drawCalls++;
            }
        }

        return drawCalls;
    }

    private void RebuildVoxelGridOverrideMeshes(OctreeChunkStreamer streamer, WorldContentRegistry? contentRegistry)
    {
        UnloadVoxelGridOverrideMeshes();
        _builtVoxelOverrideRevision = _surfaceOverrideRevision;
        _builtVoxelGridMeshRevision = VoxelGrid?.MeshRevision ?? 0;

        if (VoxelGrid is null || !Raylib.IsWindowReady())
            return;

        var cpuMesh = VoxelGrid.BuildCpuMesh(contentRegistry);
        var remaining = new OctreeMesher.MeshResult();
        var buckets = new Dictionary<string, (Texture2D? Tex, List<float> Pos, List<float> Norm, List<float> Uv, List<byte> Col)>(StringComparer.Ordinal);

        foreach (var (matId, srcVerts) in cpuMesh.VerticesByMaterial)
        {
            if (!cpuMesh.IndicesByMaterial.TryGetValue(matId, out var srcIndices) || srcIndices.Count < 3)
                continue;

            var srcNorms = cpuMesh.NormalsByMaterial[matId];
            var srcUvs = cpuMesh.UVsByMaterial[matId];
            cpuMesh.VertexAoByMaterial.TryGetValue(matId, out var srcAo);
            cpuMesh.BlendMaterialsByMaterial.TryGetValue(matId, out var srcBlendMats);
            cpuMesh.BlendWeightsByMaterial.TryGetValue(matId, out var srcBlendWeights);
            var opacity = cpuMesh.OpacityByMaterial.TryGetValue(matId, out var op) ? op : VoxelOpacity.Opaque;

            List<Vector3>? remVerts = null;
            List<Vector3>? remNorms = null;
            List<Vector2>? remUvs = null;
            List<int>? remIndices = null;
            List<string?>? remBlendMats = null;
            List<float>? remBlendWeights = null;
            List<float>? remAo = null;

            for (int i = 0; i + 2 < srcIndices.Count; i += 3)
            {
                int i0 = srcIndices[i], i1 = srcIndices[i + 1], i2 = srcIndices[i + 2];
                if (i0 >= srcVerts.Count || i1 >= srcVerts.Count || i2 >= srcVerts.Count)
                    continue;

                var triNorm = srcNorms[i0];
                if (triNorm.LengthSquared() < 1e-6f)
                {
                    var cross = Vector3.Cross(srcVerts[i1] - srcVerts[i0], srcVerts[i2] - srcVerts[i0]);
                    triNorm = cross.LengthSquared() > 1e-6f ? Vector3.Normalize(cross) : Vector3.UnitY;
                }
                string face = ResolveLocalFaceFromVector(triNorm);

                if (TryResolveSurfaceOverride(face, out var ov)
                    && TryResolveAssetTextureSpec(ov.Texture, out var ovTex, out float u0, out float v0, out float u1, out float v1, out bool isAtlas))
                {
                    string bucketKey = $"tex:{ovTex.Id}";
                    if (!buckets.TryGetValue(bucketKey, out var b))
                    {
                        if (!isAtlas)
                            Raylib.SetTextureWrap(ovTex, TextureWrap.Repeat);
                        b = (ovTex, [], [], [], []);
                        buckets[bucketKey] = b;
                    }

                    ReadOnlySpan<int> tri = [i0, i1, i2];
                    for (int k = 0; k < 3; k++)
                    {
                        int idx = tri[k];
                        var p = srcVerts[idx];
                        var n = srcNorms[idx];

                        b.Pos.Add(p.X); b.Pos.Add(p.Y); b.Pos.Add(p.Z);
                        b.Norm.Add(n.X); b.Norm.Add(n.Y); b.Norm.Add(n.Z);

                        float lu = face switch
                        {
                            "top" or "bottom" => p.X,
                            "front" => p.X,
                            "back" => 1f - p.X,
                            "left" => p.Z,
                            _ => 1f - p.Z,
                        };
                        float lv = face switch
                        {
                            "top" or "bottom" => p.Z,
                            _ => 1f - p.Y,
                        };

                        var uv = TransformFaceUv(lu, lv, ov, u0, v0, u1, v1, isAtlas);
                        b.Uv.Add(uv.X);
                        b.Uv.Add(uv.Y);

                        float ao = srcAo is not null && idx < srcAo.Count ? srcAo[idx] : 1f;
                        byte aoByte = (byte)Math.Clamp((int)MathF.Round(ao * 255f), 0, 255);
                        b.Col.Add(aoByte); b.Col.Add(aoByte); b.Col.Add(aoByte); b.Col.Add(255);
                    }
                }
                else
                {
                    if (remVerts is null)
                    {
                        remVerts = [];
                        remNorms = [];
                        remUvs = [];
                        remIndices = [];
                        remBlendMats = [];
                        remBlendWeights = [];
                        remAo = [];
                        remaining.VerticesByMaterial[matId] = remVerts;
                        remaining.NormalsByMaterial[matId] = remNorms;
                        remaining.UVsByMaterial[matId] = remUvs;
                        remaining.IndicesByMaterial[matId] = remIndices;
                        remaining.BlendMaterialsByMaterial[matId] = remBlendMats;
                        remaining.BlendWeightsByMaterial[matId] = remBlendWeights;
                        remaining.VertexAoByMaterial[matId] = remAo;
                        remaining.OpacityByMaterial[matId] = opacity;
                    }

                    ReadOnlySpan<int> tri = [i0, i1, i2];
                    for (int k = 0; k < 3; k++)
                    {
                        int idx = tri[k];
                        remIndices!.Add(remVerts.Count);
                        remVerts.Add(srcVerts[idx]);
                        remNorms!.Add(srcNorms[idx]);
                        remUvs!.Add(idx < srcUvs.Count ? srcUvs[idx] : Vector2.Zero);
                        remBlendMats!.Add(srcBlendMats is not null && idx < srcBlendMats.Count ? srcBlendMats[idx] : null);
                        remBlendWeights!.Add(srcBlendWeights is not null && idx < srcBlendWeights.Count ? srcBlendWeights[idx] : 0f);
                        remAo!.Add(srcAo is not null && idx < srcAo.Count ? srcAo[idx] : 1f);
                    }
                }
            }
        }

        UploadOverrideMeshBuckets(buckets, _voxelOverrideMeshes);
        if (remaining.TotalVertexCount > 0)
            _voxelUnoverriddenMeshes.AddRange(streamer.BuildGpuMeshesForOctree(remaining));
    }

    private static void UploadOverrideMeshBuckets(
        Dictionary<string, (Texture2D? Tex, List<float> Pos, List<float> Norm, List<float> Uv, List<byte> Col)> buckets,
        List<(Mesh Mesh, Texture2D? Texture)> destination)
    {
        foreach (var b in buckets.Values)
        {
            int vc = b.Pos.Count / 3;
            if (vc < 3) continue;

            var mesh = new Mesh(vc, vc / 3);
            mesh.AllocVertices();
            mesh.AllocNormals();
            mesh.AllocTexCoords();
            mesh.AllocColors();
            mesh.AllocTangents();

            b.Pos.ToArray().AsSpan().CopyTo(mesh.VerticesAs<float>());
            b.Norm.ToArray().AsSpan().CopyTo(mesh.NormalsAs<float>());
            b.Uv.ToArray().AsSpan().CopyTo(mesh.TexCoordsAs<float>());
            b.Col.ToArray().AsSpan().CopyTo(mesh.ColorsAs<byte>());
            mesh.TangentsAs<float>().Clear();

            Raylib.UploadMesh(ref mesh, false);
            destination.Add((mesh, b.Tex));
        }
    }

    private static void UnloadOverrideMeshPairs(List<(Mesh Mesh, Texture2D? Texture)> list)
    {
        if (list.Count > 0 && Raylib.IsWindowReady())
        {
            for (int i = 0; i < list.Count; i++)
                Raylib.UnloadMesh(list[i].Mesh);
        }
        list.Clear();
    }

    private void UnloadObjOverrideMeshes() => UnloadOverrideMeshPairs(_objOverrideMeshes);

    private void UnloadVoxelGridOverrideMeshes()
    {
        UnloadOverrideMeshPairs(_voxelOverrideMeshes);
        if (_voxelUnoverriddenMeshes.Count > 0 && Raylib.IsWindowReady())
        {
            for (int i = 0; i < _voxelUnoverriddenMeshes.Count; i++)
                Raylib.UnloadMesh(_voxelUnoverriddenMeshes[i].Mesh);
        }
        _voxelUnoverriddenMeshes.Clear();
    }

    private static Color BoostEmissive(Color c)
    {
        byte r = (byte)Math.Clamp((int)(c.R * 1.35f) + 35, 0, 255);
        byte g = (byte)Math.Clamp((int)(c.G * 1.35f) + 35, 0, 255);
        byte b = (byte)Math.Clamp((int)(c.B * 1.35f) + 35, 0, 255);
        return new Color(r, g, b, c.A);
    }

    private static float NormalizeYaw(float deg)
    {
        float y = deg % 360f;
        return y < 0f ? y + 360f : y;
    }
}
