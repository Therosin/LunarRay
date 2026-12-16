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
using System.Runtime.CompilerServices;
using LunarRay.Assets;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.Animation;
using LunarRay.Core.IO;
using LunarRay.Core.Rendering;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using MoonSharp.Interpreter;
using Raylib_cs;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.Materials;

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
    public float EmissionIntensity { get; set; }
    public bool DrawWireframeBorder { get; set; } = true;
    public string VisualShape { get; set; } = "box";
    public string? VisualTexture { get; set; }
    public string? VisualActiveTexture { get; set; }
    public string? VisualEmissiveTexture { get; set; }
    internal LuaCompositeMaterial? VisualMaterial { get; set; }
    internal LuaCompositeMaterial? VisualActiveMaterial { get; set; }
    internal bool AcceptsVisualMaterial => VoxelGrid is null && string.IsNullOrWhiteSpace(VisualModel)
        && !string.Equals(VisualShape, "voxels", StringComparison.OrdinalIgnoreCase);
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
    private long _builtVoxelMaterialRevision = -1;
    private readonly List<(Mesh Mesh, Texture2D? Texture)> _voxelOverrideMeshes = [];
    private readonly List<VoxelDrawMesh> _voxelUnoverriddenMeshes = [];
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
    public SkeletalAnimationState? SkeletalAnimation { get; internal set; }
    public SkeletalAnimationState EnsureSkeletalAnimation() => SkeletalAnimation ??= new SkeletalAnimationState();
    public EntityEquipmentComponent? Equipment { get; internal set; }
    public EntityEquipmentComponent EnsureEquipment() => Equipment ??= new EntityEquipmentComponent();
    public Dictionary<string, EntityVisualEffect> VisualEffects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int StaticLightLevel { get; set; }
    public Vector3 StaticLightOffset { get; set; }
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

    public void SetRotationEuler(Vector3 eulerDeg)
    {
        RotationEulerDeg = new Vector3(
            float.IsFinite(eulerDeg.X) ? eulerDeg.X : 0f,
            NormalizeYaw(eulerDeg.Y),
            float.IsFinite(eulerDeg.Z) ? eulerDeg.Z : 0f);
        NotifyBoundsChanged();
    }

    public void SetScale(Vector3 scale)
    {
        Scale = new Vector3(
            MathF.Max(0.001f, float.IsFinite(scale.X) ? scale.X : 1f),
            MathF.Max(0.001f, float.IsFinite(scale.Y) ? scale.Y : 1f),
            MathF.Max(0.001f, float.IsFinite(scale.Z) ? scale.Z : 1f));
        NotifyBoundsChanged();
    }

    /// <summary>
    /// Full pitch/yaw/roll rotation used by model, box, voxel, and bounds transforms
    /// (row-vector convention: world = T * S * (Rx * Ry * Rz) * local).
    /// Reduces exactly to the legacy yaw-only transform when pitch and roll are zero.
    /// </summary>
    internal static Matrix4x4 CreateEulerRotationMatrix(Vector3 eulerDeg)
    {
        const float deg2Rad = MathF.PI / 180f;
        return Matrix4x4.CreateRotationX(eulerDeg.X * deg2Rad)
             * Matrix4x4.CreateRotationY(eulerDeg.Y * deg2Rad)
             * Matrix4x4.CreateRotationZ(eulerDeg.Z * deg2Rad);
    }

    /// <summary>
    /// Entity tint used by box and model draw paths. Folds the numeric
    /// <see cref="EmissionIntensity"/> into the color boost so emission tweens fade
    /// instead of switching on a fixed brightness (0 intensity behaves as off).
    /// </summary>
    internal Color GetDrawTint() =>
        IsEmissive ? BoostEmissive(Color, EmissionIntensity > 0f ? EmissionIntensity : 1f) : Color;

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
        var scaled = new Vector3(
            localPoint.X * Scale.X,
            localPoint.Y * Scale.Y,
            localPoint.Z * Scale.Z);
        return Position + Vector3.Transform(scaled, CreateEulerRotationMatrix(RotationEulerDeg));
    }

    internal Vector3 ComputeDrawLocalCenter() => new Vector3(
        _localOffset.X * Scale.X,
        _localOffset.Y * Scale.Y,
        _localOffset.Z * Scale.Z) + VisualOffset;

    public void RecalculateWorldBounds()
    {
        var rot = CreateEulerRotationMatrix(RotationEulerDeg);

        var sx = MathF.Abs(Scale.X);
        var sy = MathF.Abs(Scale.Y);
        var sz = MathF.Abs(Scale.Z);

        float hx = (_localSize.X * 0.5f) * sx;
        float hy = (_localSize.Y * 0.5f) * sy;
        float hz = (_localSize.Z * 0.5f) * sz;

        // World-space rotated AABB half-extents for arbitrary pitch/yaw/roll rotation.
        // For row-vector convention (v' = v * R), output axis j spans sum_i |R[i,j]| * h[i].
        float worldHx = (MathF.Abs(rot.M11) * hx) + (MathF.Abs(rot.M21) * hy) + (MathF.Abs(rot.M31) * hz);
        float worldHy = (MathF.Abs(rot.M12) * hx) + (MathF.Abs(rot.M22) * hy) + (MathF.Abs(rot.M32) * hz);
        float worldHz = (MathF.Abs(rot.M13) * hx) + (MathF.Abs(rot.M23) * hy) + (MathF.Abs(rot.M33) * hz);

        var center = TransformLocalPoint(_localOffset);
        _worldBoundsMin = new Vector3(center.X - worldHx, center.Y - worldHy, center.Z - worldHz);
        _worldBoundsMax = new Vector3(center.X + worldHx, center.Y + worldHy, center.Z + worldHz);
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

    private Vector2 SampleEntityVoxelLight()
        => RenderStreamer is not null ? RenderStreamer.SampleVoxelLight(WorldCenter) : Vector2.UnitX;

    private Color ModulateColorByVoxelLight(Color color)
    {
        if (IsEmissive || RenderStreamer is null)
            return color;
        var vlight = SampleEntityVoxelLight();
        float factor = Math.Clamp(MathF.Max(vlight.X, vlight.Y), 0.04f, 1.0f);
        return new Color(
            (byte)(color.R * factor),
            (byte)(color.G * factor),
            (byte)(color.B * factor),
            color.A);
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
                var (min, max) = VoxelGrid.GetRenderBounds(Position, RotationEulerDeg, Scale);
                if (!frustum.IntersectsAabb(min, max)) return;
            }
            RenderStreamer.SetFallbackVoxelLight(SampleEntityVoxelLight());
            try
            {
                if (SurfaceOverrides is { Count: > 0 })
                    RenderStreamer.VoxelEntityDrawCalls += DrawVoxelGridWithSurfaceOverrides(RenderStreamer, RenderContentRegistry);
                else
                    RenderStreamer.VoxelEntityDrawCalls += VoxelGrid.Draw3D(RenderStreamer, RenderContentRegistry, Position, RotationEulerDeg, Scale);
            }
            finally
            {
                RenderStreamer.SetFallbackVoxelLight(Vector2.UnitX);
            }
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
                var rotMat = CreateEulerRotationMatrix(RotationEulerDeg);
                var combinedScale = new Vector3(
                    MathF.Max(0.01f, VisualScale.X * Scale.X),
                    MathF.Max(0.01f, VisualScale.Y * Scale.Y),
                    MathF.Max(0.01f, VisualScale.Z * Scale.Z));
                var worldTransform = Matrix4x4.CreateTranslation(modelAsset.OriginOffset)
                                   * Matrix4x4.CreateScale(combinedScale)
                                   * rotMat
                                   * Matrix4x4.CreateTranslation(Position + VisualOffset);

                RenderStreamer?.SetFallbackVoxelLight(SampleEntityVoxelLight());
                try
                {
                    if (SurfaceOverrides is { Count: > 0 } && modelAsset.IsObjFormat && modelAsset.CpuObj is not null)
                    {
                        DrawObjWithSurfaceOverrides(modelAsset, worldTransform, litMat);
                    }
                    else
                    {
                        DrawModelWithOptionalOverride(modelAsset, worldTransform, litMat);
                    }

                    if (Equipment is { HasAny: true })
                        Equipment.DrawAttachments(modelAsset, worldTransform, SkeletalAnimation, litMat, GetDrawTint());
                }
                finally
                {
                    RenderStreamer?.SetFallbackVoxelLight(Vector2.UnitX);
                }

                if (DrawWireframeBorder)
                {
                    var borderSize = new Vector3(
                        MathF.Max(0.02f, _localSize.X * combinedScale.X),
                        MathF.Max(0.02f, _localSize.Y * combinedScale.Y),
                        MathF.Max(0.02f, _localSize.Z * combinedScale.Z));
                    Rlgl.PushMatrix();
                    Rlgl.Translatef(Position.X, Position.Y, Position.Z);
                    if (MathF.Abs(RotationEulerDeg.Z) > 0.001f)
                        Rlgl.Rotatef(RotationEulerDeg.Z, 0f, 0f, 1f);
                    if (MathF.Abs(RotationEulerDeg.Y) > 0.001f)
                        Rlgl.Rotatef(RotationEulerDeg.Y, 0f, 1f, 0f);
                    if (MathF.Abs(RotationEulerDeg.X) > 0.001f)
                        Rlgl.Rotatef(RotationEulerDeg.X, 1f, 0f, 0f);
                    Raylib.DrawCubeWires(ComputeDrawLocalCenter(), borderSize.X, borderSize.Y, borderSize.Z, new Color(24, 28, 36, 210));
                    Rlgl.PopMatrix();
                }
                return;
            }
        }

        var drawSize = new Vector3(
            MathF.Max(0.02f, _localSize.X * VisualScale.X * Scale.X),
            MathF.Max(0.02f, _localSize.Y * VisualScale.Y * Scale.Y),
            MathF.Max(0.02f, _localSize.Z * VisualScale.Z * Scale.Z));

        var localCenter = ComputeDrawLocalCenter();
        var fillColor = GetDrawTint();
        var borderColor = IsEmissive
            ? new Color(255, 250, 210, 240)
            : new Color(24, 28, 36, 210);

        Rlgl.PushMatrix();
        Rlgl.Translatef(Position.X, Position.Y, Position.Z);
        if (MathF.Abs(RotationEulerDeg.Z) > 0.001f)
            Rlgl.Rotatef(RotationEulerDeg.Z, 0f, 0f, 1f);
        if (MathF.Abs(RotationEulerDeg.Y) > 0.001f)
            Rlgl.Rotatef(RotationEulerDeg.Y, 0f, 1f, 0f);
        if (MathF.Abs(RotationEulerDeg.X) > 0.001f)
            Rlgl.Rotatef(RotationEulerDeg.X, 1f, 0f, 0f);

        if (string.Equals(VisualShape, "voxels", StringComparison.OrdinalIgnoreCase) &&
            VoxelVisuals is { Count: > 0 })
        {
            var voxelColor = ModulateColorByVoxelLight(fillColor);
            for (int i = 0; i < VoxelVisuals.Count; i++)
            {
                var v = VoxelVisuals[i];
                var vPos = new Vector3(v.X + 0.5f, v.Y + 0.5f, v.Z + 0.5f) + VisualOffset;
                Raylib.DrawCube(vPos, VisualScale.X, VisualScale.Y, VisualScale.Z, voxelColor);
                if (DrawWireframeBorder)
                    Raylib.DrawCubeWires(vPos, VisualScale.X, VisualScale.Y, VisualScale.Z, borderColor);
            }
        }
        else
        {
            if (SurfaceOverrides is { Count: > 0 })
            {
                DrawBoxWithSurfaceOverrides(localCenter, drawSize, ModulateColorByVoxelLight(fillColor));
            }
            else if (TryResolveVisualComposite(out var composite))
            {
                Color tint = VisualCompositeTint(composite);
                var uv = composite.Albedo.UvRect;
                if (TryBeginBoxMaterialShader(composite))
                {
                    DrawTexturedBox(localCenter, drawSize, composite.Albedo.Texture, tint, uv.X, uv.Y, uv.X + uv.Width, uv.Y + uv.Height);
                    Rlgl.DrawRenderBatchActive();
                    Raylib.EndShaderMode();
                    RenderStreamer?.SetFallbackVoxelLight(Vector2.UnitX);
                }
                else
                    DrawTexturedBox(localCenter, drawSize, composite.Albedo.Texture, tint, uv.X, uv.Y, uv.X + uv.Width, uv.Y + uv.Height);
            }
            else
            {
                var cubeColor = ModulateColorByVoxelLight(fillColor);
                Raylib.DrawCube(localCenter, drawSize.X, drawSize.Y, drawSize.Z, cubeColor);
            }
            if (DrawWireframeBorder)
                Raylib.DrawCubeWires(localCenter, drawSize.X + 0.004f, drawSize.Y + 0.004f, drawSize.Z + 0.004f, borderColor);
            if (IsEmissive)
                Raylib.DrawCubeWires(localCenter, drawSize.X + 0.03f, drawSize.Y + 0.03f, drawSize.Z + 0.03f, new Color(fillColor.R, fillColor.G, fillColor.B, (byte)135));
        }

        Rlgl.PopMatrix();
    }

    private static readonly Dictionary<string, Texture2D?> _assetTextureCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, CompositeMaterial> _compositesByTextureId = new();
    private static readonly MaterialChannelCache _assetChannelCache = new();
    private static readonly CompositeMaterialCache _compositeMaterials = new();
    private static readonly ConditionalWeakTable<LuaCompositeMaterial, CompositeMaterial> _scriptComposites = new();
    private static readonly Dictionary<string, Texture2D> _labelTextureCache = new(StringComparer.Ordinal);
    private static Shader _emissiveShader;
    private static int _emissiveMapLocation = -1;
    private static int _boxAlphaCutoffLocation = -1;
    private static int _boxEmissiveEnabledLocation = -1;
    private static int _boxEmissiveUvLocation = -1;
    private static bool _emissiveShaderAttempted;

    // Use world lighting for authored surfaces and retain the unlit fallback for previews.
    private bool TryBeginBoxMaterialShader(CompositeMaterial material)
    {
        if (RenderStreamer?.BoxShader is { } lighting)
        {
            lighting.BeginBox(material, SampleEntityVoxelLight());
            return true;
        }
        if (!material.HasEmissive && material.Opacity != VoxelOpacity.Cutout)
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
                uniform vec4 emissiveUv;
                uniform float emissiveEnabled;
                uniform float alphaCutoff;
                out vec4 finalColor;
                void main() {
                    vec4 base = texture(texture0, fragTexCoord) * colDiffuse * fragColor;
                    if (base.a < alphaCutoff) discard;
                    vec3 emission = vec3(0.0);
                    if (emissiveEnabled > 0.5)
                        emission = texture(emissiveMap, fragTexCoord * emissiveUv.xy + emissiveUv.zw).rgb;
                    finalColor = vec4(max(base.rgb, emission * base.a), base.a);
                }
                """);
            if (_emissiveShader.Id != 0 && _emissiveShader.Id != Rlgl.GetShaderIdDefault())
            {
                _emissiveMapLocation = Raylib.GetShaderLocation(_emissiveShader, "emissiveMap");
                _boxAlphaCutoffLocation = Raylib.GetShaderLocation(_emissiveShader, "alphaCutoff");
                _boxEmissiveEnabledLocation = Raylib.GetShaderLocation(_emissiveShader, "emissiveEnabled");
                _boxEmissiveUvLocation = Raylib.GetShaderLocation(_emissiveShader, "emissiveUv");
            }
        }
        if (_boxAlphaCutoffLocation < 0)
            return false;
        Raylib.BeginShaderMode(_emissiveShader);
        Raylib.SetShaderValue(_emissiveShader, _boxAlphaCutoffLocation,
            material.Opacity == VoxelOpacity.Cutout ? 0.5f : 0f, ShaderUniformDataType.Float);
        Raylib.SetShaderValue(_emissiveShader, _boxEmissiveEnabledLocation, material.HasEmissive ? 1f : 0f, ShaderUniformDataType.Float);
        if (material.HasEmissive)
        {
            var source = material.Albedo.UvRect;
            var destination = material.Emissive.UvRect;
            float scaleX = destination.Width / source.Width, scaleY = destination.Height / source.Height;
            var uv = new Vector4(scaleX, scaleY, destination.X - source.X * scaleX, destination.Y - source.Y * scaleY);
            Raylib.SetShaderValue(_emissiveShader, _boxEmissiveUvLocation, uv, ShaderUniformDataType.Vec4);
            MaterialChannelBinder.BindTexture(_emissiveShader, _emissiveMapLocation, 1, material.Emissive.Texture);
        }
        return true;
    }

    private Color VisualCompositeTint(CompositeMaterial material)
    {
        var tint = IsEmissive ? Color.White : new Color((byte)235, (byte)240, (byte)248, Color.A);
        return new Color((byte)(tint.R * material.Tint.R / 255), (byte)(tint.G * material.Tint.G / 255),
            (byte)(tint.B * material.Tint.B / 255), (byte)(tint.A * material.Tint.A / 255));
    }

    private bool TryResolveVisualComposite(out CompositeMaterial composite)
    {
        composite = null!;
        var scripted = IsEmissive ? VisualActiveMaterial ?? VisualMaterial : VisualMaterial;
        if (scripted is not null)
        {
            composite = _scriptComposites.GetValue(scripted, ResolveScriptComposite);
            if (composite.Albedo.HasTexture)
                return true;
        }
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
                if (cached is not { Id: > 0 } baseTexture)
                    return false;

                var uv = atlasRef.ComputeUvRect(baseTexture.Width, baseTexture.Height);
                var rect = new Rectangle(uv.U0, uv.V0, uv.U1 - uv.U0, uv.V1 - uv.V0);
                var channels = GetVisualChannels(atlasRef.FilePath);
                var emissive = ResolveVisualEmissive(atlasRef.IsAtlasTile, rect);
                string key = $"entity:{texSpec}|em:{VisualEmissiveTexture}|active:{IsEmissive}";
                composite = _compositeMaterials.GetOrAdd(key, () => new CompositeMaterial
                {
                    Key = key,
                    Albedo = CompositeTexture.Standalone(baseTexture, rect),
                    Normal = ChannelTexture(channels.Normal, rect),
                    Specular = ChannelTexture(channels.Specular, rect),
                    Emissive = emissive,
                    Tint = Color.White,
                });
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(VisualLabel))
        {
            // Matches the key the label cache is written with elsewhere. Bake on a miss: the old
            // visual-texture path that used to do this is no longer on the draw path.
            string labelKey = $"{VisualLabel}|{Color.R},{Color.G},{Color.B}|{(IsEmissive ? 1 : 0)}";
            if (!_labelTextureCache.TryGetValue(labelKey, out var labelTex) || labelTex.Id == 0)
            {
                labelTex = BakeLabelTexture(VisualLabel, Color, IsEmissive);
                _labelTextureCache[labelKey] = labelTex;
            }
            if (labelTex.Id != 0)
            {
                string key = $"entity-label:{VisualLabel}|{Color.R},{Color.G},{Color.B}|{IsEmissive}";
                composite = _compositeMaterials.GetOrAdd(key, () => new CompositeMaterial
                {
                    Key = key,
                    Albedo = CompositeTexture.Standalone(labelTex),
                    Tint = Color.White,
                });
                return true;
            }
        }

        return false;
    }

    private static CompositeMaterial ResolveScriptComposite(LuaCompositeMaterial recipe) => new()
    {
        Key = recipe.Albedo,
        Albedo = Resolve(recipe.Albedo),
        Normal = Resolve(recipe.Normal),
        Specular = Resolve(recipe.Specular),
        Emissive = Resolve(recipe.Emissive),
        Opacity = recipe.Opacity switch
        {
            "cutout" => VoxelOpacity.Cutout,
            "translucent" => VoxelOpacity.Translucent,
            _ => VoxelOpacity.Opaque,
        },
        Tint = new Color(recipe.Red, recipe.Green, recipe.Blue, recipe.Alpha),
    };

    private static CompositeTexture Resolve(string? spec)
    {
        if (spec is null)
            return default;
        var atlas = TextureAtlasRef.Parse(spec);
        if (string.IsNullOrWhiteSpace(atlas.FilePath))
            return default;
        if (!_assetTextureCache.TryGetValue(atlas.FilePath, out var cached))
            _assetTextureCache[atlas.FilePath] = cached = LoadTextureFromAssets(atlas.FilePath);
        if (cached is not { Id: > 0 } texture)
            return default;
        var uv = atlas.ComputeUvRect(texture.Width, texture.Height);
        return CompositeTexture.Standalone(texture, new Rectangle(uv.U0, uv.V0, uv.U1 - uv.U0, uv.V1 - uv.V0));
    }

    private static CompositeTexture TextureOrEmpty(Texture2D texture)
        => texture.Id > 0 ? CompositeTexture.Standalone(texture) : default;

    private static CompositeTexture ChannelTexture(Texture2D texture, Rectangle uvRect)
        => texture.Id > 0 ? CompositeTexture.Standalone(texture, uvRect) : default;

    private MaterialChannelSet GetVisualChannels(string basePath)
        => _assetChannelCache.Resolve(basePath, generateMipmaps: true, TextureFilter.Bilinear);

    private CompositeTexture ResolveVisualEmissive(bool baseIsAtlasTile, Rectangle baseUv)
    {
        if (string.IsNullOrWhiteSpace(VisualEmissiveTexture))
            return default;
        string path = VisualEmissiveTexture.Trim();
        if (!_assetTextureCache.TryGetValue(path, out var cached))
        {
            cached = LoadTextureFromAssets(path);
            _assetTextureCache[path] = cached;
        }
        if (cached is not { Id: > 0 } texture)
            return default;

        if (baseIsAtlasTile)
            return CompositeTexture.Standalone(texture, baseUv);

        var atlasRef = TextureAtlasRef.Parse(path);
        if (!atlasRef.IsAtlasTile)
            return CompositeTexture.Standalone(texture);
        var e = atlasRef.ComputeUvRect(texture.Width, texture.Height);
        return CompositeTexture.Standalone(texture, new Rectangle(e.U0, e.V0, e.U1 - e.U0, e.V1 - e.V0));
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
        var inv = Matrix4x4.Transpose(CreateEulerRotationMatrix(RotationEulerDeg));
        var local = Vector3.TransformNormal(worldNormal, inv);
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
        out bool isAtlasTile,
        bool cropTile = true)
    {
        texture = default;
        u0 = 0f; v0 = 0f; u1 = 1f; v1 = 1f;
        isAtlasTile = false;
        if (!Raylib.IsWindowReady() || string.IsNullOrWhiteSpace(texSpec))
            return false;

        var atlasRef = TextureAtlasRef.Parse(texSpec);
        if (string.IsNullOrWhiteSpace(atlasRef.FilePath))
            return false;

        // Mesh UVs may span many blocks. Isolate their cell so hardware repeat
        // happens after interpolation and cannot sample the rest of the sheet.
        bool crop = cropTile && atlasRef.IsAtlasTile;
        if (crop)
            texture = _assetChannelCache.LoadTexture(texSpec, true, TextureFilter.Bilinear, true);
        else
        {
            if (!_assetTextureCache.TryGetValue(atlasRef.FilePath, out var cached))
                _assetTextureCache[atlasRef.FilePath] = cached = LoadTextureFromAssets(atlasRef.FilePath);
            texture = cached ?? default;
            isAtlasTile = atlasRef.IsAtlasTile;
            (u0, v0, u1, v1) = atlasRef.ComputeUvRect(texture.Width, texture.Height);
        }
        if (texture.Id == 0)
            return false;

        var validTex = texture;
        if (!_compositesByTextureId.ContainsKey((int)validTex.Id) && Raylib.IsWindowReady())
        {
            var channels = _assetChannelCache.Resolve(crop ? texSpec : atlasRef.FilePath, true, TextureFilter.Bilinear, crop);
            _compositesByTextureId[(int)validTex.Id] = new CompositeMaterial
            {
                Key = atlasRef.FilePath,
                Albedo = CompositeTexture.Standalone(validTex),
                Normal = TextureOrEmpty(channels.Normal),
                Specular = TextureOrEmpty(channels.Specular),
                Emissive = TextureOrEmpty(channels.Emissive),
            };
        }
        return true;
    }

    internal static Vector2 TransformFaceUv(float lu, float lv, in SurfaceTextureOverride ov, float u0, float v0, float u1, float v1, bool isAtlasTile)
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

        // Preserve distinct endpoints through interpolation. Repeats are local to
        // the selected rectangle and must be wrapped per fragment.
        return new Vector2(u0 + (tu * (u1 - u0)), v0 + (tv * (v1 - v0)));
    }

    private void DrawBoxWithSurfaceOverrides(Vector3 center, Vector3 size, Color fallbackColor)
    {
        float hx = size.X * 0.5f;
        float hy = size.Y * 0.5f;
        float hz = size.Z * 0.5f;
        float x0 = center.X - hx, x1 = center.X + hx;
        float y0 = center.Y - hy, y1 = center.Y + hy;
        float z0 = center.Z - hz, z1 = center.Z + hz;

        bool hasDefaultTex = TryResolveVisualComposite(out var defaultComposite);
        var defaultUv = hasDefaultTex ? defaultComposite.Albedo.UvRect : new Rectangle(0f, 0f, 1f, 1f);
        Color texTint = hasDefaultTex ? VisualCompositeTint(defaultComposite) : Color.White;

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
                && TryResolveAssetTextureSpec(ov.Texture, out var ovTex, out float ou0, out float ov0, out float ou1, out float ov1, out bool isAtlas,
                    cropTile: ov.ScaleU != 1 || ov.ScaleV != 1 || ov.OffsetU != 0 || ov.OffsetV != 0 || ov.RotationDeg != 0))
            {
                if (!isAtlas)
                    Raylib.SetTextureWrap(ovTex, TextureWrap.Repeat);

                // Companion sheets share the albedo UVs, including the selected cell.
                bool useShader = _compositesByTextureId.TryGetValue((int)ovTex.Id, out var faceComposite)
                    && TryBeginBoxMaterialShader(faceComposite);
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
                if (useShader)
                {
                    Rlgl.DrawRenderBatchActive();
                    Raylib.EndShaderMode();
                    RenderStreamer?.SetFallbackVoxelLight(Vector2.UnitX);
                }
                return;
            }

            if (hasDefaultTex)
            {
                bool materialShader = TryBeginBoxMaterialShader(defaultComposite);
                Rlgl.SetTexture(defaultComposite.Albedo.Texture.Id);
                Rlgl.Begin(DrawMode.Quads);
                Rlgl.Color4ub(texTint.R, texTint.G, texTint.B, texTint.A);
                Rlgl.Normal3f(n.X, n.Y, n.Z);
                float u0 = defaultUv.X, v0 = defaultUv.Y, u1 = u0 + defaultUv.Width, v1 = v0 + defaultUv.Height;
                Rlgl.TexCoord2f(u0 + lu0 * (u1 - u0), v0 + lv0 * (v1 - v0)); Rlgl.Vertex3f(p0.X, p0.Y, p0.Z);
                Rlgl.TexCoord2f(u0 + lu1 * (u1 - u0), v0 + lv1 * (v1 - v0)); Rlgl.Vertex3f(p1.X, p1.Y, p1.Z);
                Rlgl.TexCoord2f(u0 + lu2 * (u1 - u0), v0 + lv2 * (v1 - v0)); Rlgl.Vertex3f(p2.X, p2.Y, p2.Z);
                Rlgl.TexCoord2f(u0 + lu3 * (u1 - u0), v0 + lv3 * (v1 - v0)); Rlgl.Vertex3f(p3.X, p3.Y, p3.Z);
                Rlgl.End();
                Rlgl.SetTexture(0);
                if (materialShader)
                {
                    Rlgl.DrawRenderBatchActive();
                    Raylib.EndShaderMode();
                    RenderStreamer?.SetFallbackVoxelLight(Vector2.UnitX);
                }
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
        if (modelAsset.HasRaylibModel)
        {
            // A failed pose application (e.g. unresolved clip) must still restore the bind
            // pose; otherwise this entity keeps showing the last pose another entity wrote
            // into the shared cached model.
            bool posed = SkeletalAnimation is { HasActiveClip: true } skeletal && skeletal.ApplyPoseForDraw(modelAsset);
            if (!posed && modelAsset.HasAppliedNonBindPose)
                modelAsset.TryApplyBindPose();
        }

        var tint = GetDrawTint();
        if (SurfaceOverrides is not { Count: > 0 } || !modelAsset.HasRaylibModel || !Raylib.IsWindowReady())
        {
            ModelAssetCache.Shared.DrawModelAsset(modelAsset, worldTransform, litMat, tint);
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
            ModelAssetCache.Shared.DrawModelAsset(modelAsset, worldTransform, litMat, tint);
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
                if (litMat is { Shader.Id: > 0 } lit)
                    mat.Shader = lit.Shader;
                Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, tex);
                if (_compositesByTextureId.TryGetValue((int)tex.Id, out var overrideMaterial))
                    overrideMaterial.ApplyTo(ref mat);
                else
                    CompositeMaterial.ClearOptionalChannels(ref mat);
                MaterialChannelBinder.Bind(ref mat);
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
            {
                Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, validTex);
                if (_compositesByTextureId.TryGetValue((int)validTex.Id, out var overrideMaterial))
                    overrideMaterial.ApplyTo(ref mat);
            }
            MaterialChannelBinder.Bind(ref mat);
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

        if (_builtVoxelOverrideRevision != _surfaceOverrideRevision
            || _builtVoxelGridMeshRevision != VoxelGrid.MeshRevision
            || _builtVoxelMaterialRevision != streamer.MaterialVertexColorRevision)
            RebuildVoxelGridOverrideMeshes(streamer, contentRegistry);

        var srt = Matrix4x4.CreateTranslation(VoxelGrid.ModelOriginOffset)
                * Matrix4x4.CreateScale(Scale * VoxelGrid.VoxelScale)
                * CreateEulerRotationMatrix(RotationEulerDeg)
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
                            streamer.BindAtlasChannels();
                            Raylib.DrawMesh(entry.Mesh, atlasMaterial, transform);
                            drawCalls++;
                        }
                    }
                    else
                    {
                        // DrawMesh binds the material's maps but not this shader's
                        // channel mode/strength uniforms, so bind them per material
                        // or the draw inherits whatever the previous mesh set.
                        var material = entry.Material;
                        MaterialChannelBinder.Bind(ref material);
                        Raylib.DrawMesh(entry.Mesh, material, transform);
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
                // These override meshes carry no channel maps; bind so they do not
                // sample a previous material's normal/specular/emissive.
                MaterialChannelBinder.Bind(ref mat);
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
        _builtVoxelMaterialRevision = streamer.MaterialVertexColorRevision;

        if (VoxelGrid is null || !Raylib.IsWindowReady())
            return;

        var cpuMesh = VoxelGrid.BuildCpuMesh(contentRegistry);
        var remaining = new List<SurfaceSection>();
        var buckets = new Dictionary<string, (Texture2D? Tex, List<float> Pos, List<float> Norm, List<float> Uv, List<byte> Col)>(StringComparer.Ordinal);
        foreach (var section in cpuMesh.Sections)
        {
            // Use each side's material and winding when the mesher emits a two-sided interface.
            if (section.BackMaterial is { } back)
            {
                var reversed = section.Indices.ToArray();
                for (int i = 0; i < reversed.Length; i += 3)
                    (reversed[i + 1], reversed[i + 2]) = (reversed[i + 2], reversed[i + 1]);
                Add(section with { Material = back, BackMaterial = null, Indices = reversed,
                    Vertices = section.Vertices.Select(v => v with { Normal = -v.Normal }).ToArray() });
            }
            Add(section with { BackMaterial = null });
        }
        UploadOverrideMeshBuckets(buckets, _voxelOverrideMeshes);
        if (remaining.Count > 0)
            _voxelUnoverriddenMeshes.AddRange(streamer.UploadStandaloneSurface(cpuMesh with { Sections = remaining }));

        void Add(SurfaceSection section)
        {
            List<int>? retained = null;
            for (int i = 0; i < section.Indices.Count; i += 3)
            {
                var normal = section.Vertices[section.Indices[i]].Normal;
                string face = ResolveLocalFaceFromVector(normal);
                if (!TryResolveSurfaceOverride(face, out var ov)
                    || !TryResolveAssetTextureSpec(ov.Texture, out var texture, out float u0, out float v0, out float u1, out float v1, out bool atlas))
                {
                    retained ??= [];
                    retained.Add(section.Indices[i]);
                    retained.Add(section.Indices[i + 1]);
                    retained.Add(section.Indices[i + 2]);
                    continue;
                }
                string key = $"tex:{texture.Id}";
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    if (!atlas)
                        Raylib.SetTextureWrap(texture, TextureWrap.Repeat);
                    bucket = (texture, [], [], [], []);
                    buckets.Add(key, bucket);
                }
                for (int j = 0; j < 3; j++)
                {
                    var vertex = section.Vertices[section.Indices[i + j]];
                    var p = vertex.Position;
                    var n = vertex.Normal;
                    float u = face switch { "back" => 1 - p.X, "left" => p.Z, "right" => 1 - p.Z, _ => p.X };
                    float v = face is "top" or "bottom" ? p.Z : 1 - p.Y;
                    var uv = TransformFaceUv(u, v, ov, u0, v0, u1, v1, atlas);
                    bucket.Pos.Add(p.X); bucket.Pos.Add(p.Y); bucket.Pos.Add(p.Z);
                    bucket.Norm.Add(n.X); bucket.Norm.Add(n.Y); bucket.Norm.Add(n.Z);
                    bucket.Uv.Add(uv.X); bucket.Uv.Add(uv.Y);
                    bucket.Col.Add(255); bucket.Col.Add(255); bucket.Col.Add(255); bucket.Col.Add(255);
                }
            }
            if (retained is { Count: > 0 })
                remaining.Add(section with { Indices = retained });
        }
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
                _voxelUnoverriddenMeshes[i].Dispose();
        }
        _voxelUnoverriddenMeshes.Clear();
    }

    private static Color BoostEmissive(Color c, float intensity = 1f)
    {
        float scale = float.IsFinite(intensity) && intensity > 0f ? Math.Clamp(intensity, 0f, 4f) : 1f;
        byte r = (byte)Math.Clamp((int)MathF.Round(c.R * (1f + (0.35f * scale)) + (35f * scale)), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(c.G * (1f + (0.35f * scale)) + (35f * scale)), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(c.B * (1f + (0.35f * scale)) + (35f * scale)), 0, 255);
        return new Color(r, g, b, c.A);
    }

    private static float NormalizeYaw(float deg)
    {
        float y = deg % 360f;
        return y < 0f ? y + 360f : y;
    }
}
