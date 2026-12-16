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
using System.Runtime.InteropServices;
using LunarRay.Core.Entities;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Single-pass orthographic directional shadow map renderer using an OpenGL 3.3 depth texture FBO.
/// Strictly respects <see cref="AtmosphereSnapshot.ShadowDistance"/> and <see cref="AtmosphereSnapshot.ShadowMapSize"/>
/// independently of terrain render distance, snapping the light frustum to texel increments to prevent shimmer.
/// </summary>
public sealed class ShadowMapRenderer : IDisposable
{
    public const int DefaultShadowTextureSlot = 10;

    private const double ContentUpdateIntervalSeconds = 0.1;

    // Matches the depth range raylib uses for BeginMode3D orthographic cameras.
    private const float ShadowCameraNear = 0.01f;
    private const float ShadowCameraFar = 1000f;

    private const string DepthVertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec4 vertexTangent; // x = tileA, y = tileB, z = blendWeight, w = 2.0 when atlas-batched

#ifdef INSTANCED
layout(location = 8) in mat4 instanceTransform;
uniform mat4 matView;
uniform mat4 matProjection;
#else
uniform mat4 mvp;
#endif

out vec2 fragTexCoord;
flat out vec2 fragTiles;
out vec2 fragBlendMeta;

void main()
{
    fragTexCoord = vertexTexCoord;
    fragTiles = vertexTangent.xy;
    fragBlendMeta = vertexTangent.zw;
    #ifdef INSTANCED
    gl_Position = (matProjection * (matView * instanceTransform)) * vec4(vertexPosition, 1.0);
    #else
    gl_Position = mvp * vec4(vertexPosition, 1.0);
    #endif
}
";

    private const string DepthFragmentShaderGlsl330 = @"
#version 330

in vec2 fragTexCoord;
flat in vec2 fragTiles;
in vec2 fragBlendMeta;

uniform sampler2D texture0;
uniform float alphaCutoff;

out vec4 finalColor;

const float ATLAS_GRID = 16.0;
const float SLOT_STEP  = 1.0 / ATLAS_GRID;
const float PAD_UV     = 0.25 * SLOT_STEP;
const float TILE_UV    = 0.50 * SLOT_STEP;

float sampleAtlasAlpha(float tileIndex, vec2 uv)
{
    float idx = clamp(floor(tileIndex + 0.5), 0.0, 255.0);
    float col = mod(idx, ATLAS_GRID);
    float row = floor(idx / ATLAS_GRID);
    vec2 origin = vec2(col, row) * SLOT_STEP + vec2(PAD_UV);
    vec2 local = fract(uv);
    return texture(texture0, origin + local * TILE_UV).a;
}

void main()
{
    if (alphaCutoff > 0.001)
    {
        float alpha = (fragBlendMeta.y > 1.5)
            ? sampleAtlasAlpha(fragTiles.x, fragTexCoord)
            : texture(texture0, fragTexCoord).a;
        if (alpha < alphaCutoff)
            discard;
    }
    finalColor = vec4(1.0);
}
";

    private RenderTexture2D _shadowTarget;
    private Shader _depthShader;
    private Shader _instancedDepthShader;
    private Material _depthMaterial;
    private Material _cutoutDepthMaterial;
    private int _locAlphaCutoff = -1;
    private int _locInstancedAlphaCutoff = -1;
    private float _alphaCutoff = float.NaN;
    private float _instancedAlphaCutoff = float.NaN;
    private int _allocatedSize;
    private bool _ready;
    private Camera3D _cachedLightCamera;
    private OctreeChunkStreamer? _cachedStreamer;
    private BiomePropManager? _cachedProps;
    private long _cachedTerrainToken;
    private long _cachedPropToken;
    private List<EntityCaster> _cachedEntityCasters = [];
    private List<EntityCaster> _entityCasters = [];
    private Vector3 _lightRight;
    private Vector3 _lightUp;
    private Vector3 _lightForward;
    private Vector3 _lightCameraPosition;
    private bool _lightDepthValid;
    private float _lightHalfSpan;

    // Anchor stabilisation state.
    private Vector3 _anchor;
    private bool _anchorValid;
    private float _anchorDistance;
    private int _anchorMapSize;
    private Vector3 _anchorSunDirection;
    private double _lastContentRebuildTime;

    public long RebuildCount { get; private set; }
    public long ReuseCount { get; private set; }
    public string LastInvalidationReason { get; private set; } = "Initialize";

    private readonly record struct EntityCaster(VoxelGridComponent Grid, Vector3 Position, Vector3 Rotation, Vector3 Scale, long MeshRevision);

    public bool IsReady => _ready && _shadowTarget.Id > 0 && _shadowTarget.Depth.Id > 0;
    public bool HasActiveShadowMap { get; private set; }
    public uint DepthTextureId => _shadowTarget.Depth.Id;
    public int MapSize => _allocatedSize;
    public Matrix4x4 LightViewProjection { get; private set; } = Matrix4x4.Identity;
    public Vector3 ShadowCenter { get; private set; }
    public float ShadowDistance { get; private set; } = 110f;
    public int LastDrawCalls { get; private set; }
    public bool ReusedLastFrame { get; private set; }
    public Material OpaqueDepthMaterial => _depthMaterial;

    public void SetAlphaCutoff(float cutoff)
    {
        if (_ready && _locAlphaCutoff >= 0 && _alphaCutoff != cutoff)
        {
            Raylib.SetShaderValue(_depthShader, _locAlphaCutoff, cutoff, ShaderUniformDataType.Float);
            _alphaCutoff = cutoff;
        }
    }

    internal void SetPropAlphaCutoff(float cutoff)
    {
        SetAlphaCutoff(cutoff);
        if (_ready && _locInstancedAlphaCutoff >= 0 && _instancedAlphaCutoff != cutoff)
        {
            Raylib.SetShaderValue(_instancedDepthShader, _locInstancedAlphaCutoff, cutoff, ShaderUniformDataType.Float);
            _instancedAlphaCutoff = cutoff;
        }
    }

    internal bool TryGetInstancedDepthMaterial(Material original, out Material material)
    {
        material = original;
        if (_instancedDepthShader.Id == 0) return false;
        material.Shader = _instancedDepthShader;
        return true;
    }

    internal bool IntersectsLightVolume(Vector3 min, Vector3 max)
    {
        var center = (min + max) * 0.5f;
        var extent = (max - min) * 0.5f;

        var rel = center - ShadowCenter;
        if (MathF.Abs(Vector3.Dot(rel, _lightRight)) > _lightHalfSpan + Vector3.Dot(extent, Vector3.Abs(_lightRight))
            || MathF.Abs(Vector3.Dot(rel, _lightUp)) > _lightHalfSpan + Vector3.Dot(extent, Vector3.Abs(_lightUp)))
            return false;

        // The lateral bounds alone describe an infinite light extrusion; also test the
        // orthographic shadow camera's near/far depth slab so casters clipped by the depth
        // map (behind the light or beyond the light camera) are rejected up front.
        if (_lightDepthValid)
        {
            float depthCenter = Vector3.Dot(center - _lightCameraPosition, _lightForward);
            float depthExtent = Vector3.Dot(extent, Vector3.Abs(_lightForward));
            if (depthCenter + depthExtent < ShadowCameraNear || depthCenter - depthExtent > ShadowCameraFar)
                return false;
        }
        return true;
    }

    /// <summary>Shadow-pass cull against the full orthographic light camera volume.</summary>
    internal bool IntersectsShadowFrustum(Vector3 min, Vector3 max) => IntersectsLightVolume(min, max);

    public unsafe Material PrepareCutoutDepthMaterial(Texture2D albedoTexture)
    {
        if (_cutoutDepthMaterial.Maps != null)
            _cutoutDepthMaterial.Maps[(int)MaterialMapIndex.Albedo].Texture = albedoTexture;
        return _cutoutDepthMaterial;
    }

    public unsafe bool EnsureInitialized(int desiredSize)
    {
        if (!Raylib.IsWindowReady())
            return false;

        int size = Math.Clamp(desiredSize, 512, 4096);
        if (_ready && _allocatedSize == size && _shadowTarget.Id > 0 && _shadowTarget.Depth.Id > 0)
            return true;

        DisposeGpuResources();

        try
        {
            _depthShader = Raylib.LoadShaderFromMemory(DepthVertexShaderGlsl330, DepthFragmentShaderGlsl330);
            if (_depthShader.Id == 0 || _depthShader.Id == Rlgl.GetShaderIdDefault())
            {
                _depthShader = default;
                return false;
            }

            int tangentLoc = Raylib.GetShaderLocationAttrib(_depthShader, "vertexTangent");
            if (tangentLoc >= 0 && _depthShader.Locs != null)
                _depthShader.Locs[(int)ShaderLocationIndex.VertexTangent] = tangentLoc;
            _locAlphaCutoff = Raylib.GetShaderLocation(_depthShader, "alphaCutoff");

            string instancedVertex = DepthVertexShaderGlsl330.Replace("#version 330", "#version 330\n#define INSTANCED");
            _instancedDepthShader = Raylib.LoadShaderFromMemory(instancedVertex, DepthFragmentShaderGlsl330);
            if (_instancedDepthShader.Id != 0 && _instancedDepthShader.Id != Rlgl.GetShaderIdDefault())
            {
                int location = Raylib.GetShaderLocationAttrib(_instancedDepthShader, "instanceTransform");
                if (location >= 0)
                {
                    _instancedDepthShader.Locs[(int)ShaderLocationIndex.MatrixModel] = location;
                    _instancedDepthShader.Locs[(int)ShaderLocationIndex.VertexTangent] = Raylib.GetShaderLocationAttrib(_instancedDepthShader, "vertexTangent");
                    _locInstancedAlphaCutoff = Raylib.GetShaderLocation(_instancedDepthShader, "alphaCutoff");
                }
                else
                {
                    Raylib.UnloadShader(_instancedDepthShader);
                    _instancedDepthShader = default;
                }
            }
            else
                _instancedDepthShader = default;

            _depthMaterial = Raylib.LoadMaterialDefault();
            _depthMaterial.Shader = _depthShader;
            _cutoutDepthMaterial = Raylib.LoadMaterialDefault();
            _cutoutDepthMaterial.Shader = _depthShader;

            uint fbo = Rlgl.LoadFramebuffer();
            if (fbo == 0)
                return false;

            Rlgl.EnableFramebuffer(fbo);
            uint depthTex = Rlgl.LoadTextureDepth(size, size, false);
            Rlgl.FramebufferAttach(
                fbo,
                depthTex,
                FramebufferAttachType.Depth,
                FramebufferAttachTextureType.Texture2D,
                0);

            bool complete = Rlgl.FramebufferComplete(fbo);
            Rlgl.DisableFramebuffer();

            if (!complete || depthTex == 0)
            {
                if (fbo > 0) Rlgl.UnloadFramebuffer(fbo);
                return false;
            }

            _shadowTarget = new RenderTexture2D
            {
                Id = fbo,
                Texture = new Texture2D { Id = 0, Width = size, Height = size, Mipmaps = 1 },
                Depth = new Texture2D
                {
                    Id = depthTex,
                    Width = size,
                    Height = size,
                    Mipmaps = 1,
                    Format = PixelFormat.UncompressedGrayscale,
                },
            };

            Raylib.SetTextureWrap(_shadowTarget.Depth, TextureWrap.Clamp);
            Raylib.SetTextureFilter(_shadowTarget.Depth, TextureFilter.Point);

            _allocatedSize = size;
            _ready = true;
            return true;
        }
        catch
        {
            DisposeGpuResources();
            return false;
        }
    }

    /// <summary>
    /// Computes the texel-snapped orthographic light camera targeting the region around <paramref name="focusPosition"/>.
    /// Pure math helper (headless unit-testable).
    /// </summary>
    public static Camera3D BuildSnappedLightCamera(Vector3 focusPosition, Vector3 sunDirection, float shadowDistance, int mapSize)
    {
        var dir = sunDirection.LengthSquared() > 1e-6f
            ? Vector3.Normalize(sunDirection)
            : Vector3.Normalize(new Vector3(0.45f, 0.80f, 0.38f));

        var up = MathF.Abs(dir.Y) > 0.96f ? Vector3.UnitZ : Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(up, dir));
        var lightUp = Vector3.Normalize(Vector3.Cross(dir, right));

        float span = MathF.Max(24f, shadowDistance * 2.0f);
        float texelSize = span / Math.Max(256, mapSize);

        float projR = MathF.Floor(Vector3.Dot(focusPosition, right) / texelSize) * texelSize;
        float projU = MathF.Floor(Vector3.Dot(focusPosition, lightUp) / texelSize) * texelSize;
        float projD = Vector3.Dot(focusPosition, dir);

        var snappedTarget = (right * projR) + (lightUp * projU) + (dir * projD);
        float pullback = MathF.Max(shadowDistance * 1.45f, 120f);

        return new Camera3D
        {
            Position = snappedTarget + (dir * pullback),
            Target = snappedTarget,
            Up = lightUp,
            FovY = span,
            Projection = CameraProjection.Orthographic,
        };
    }

    public static bool ShouldRepositionAnchor(Vector3 cameraPosition, Vector3 anchor, Vector3 right, Vector3 lightUp, Vector3 dir, float span, float texel, float dist)
        => ShadowAnchorMath.ShouldRepositionAnchor(cameraPosition, anchor, right, lightUp, dir, span, texel, dist);

    public static Vector3 SnapAnchor(Vector3 focusPosition, Vector3 right, Vector3 lightUp, Vector3 dir, float texel)
        => ShadowAnchorMath.SnapAnchor(focusPosition, right, lightUp, dir, texel);

    /// <summary>
    /// Renders nearby shadow-casting terrain chunks and voxel entities into the depth map.
    /// Must be called before the main 3D color pass (inside <c>BeginDrawing</c> or before it).
    /// </summary>
    public void RenderShadowPass(
        Camera3D mainCamera,
        in AtmosphereSnapshot atmo,
        OctreeChunkStreamer? streamer,
        EntityManager? entities,
        BiomePropManager? props = null)
    {
        LastDrawCalls = 0;
        ReusedLastFrame = false;

        if (!atmo.ShadowsEnabled || atmo.ShadowStrength <= 0.01f || atmo.SunDirection.Y <= 0.04f)
        {
            HasActiveShadowMap = false;
            _cachedEntityCasters.Clear();
            return;
        }
        if (!EnsureInitialized(atmo.ShadowMapSize))
            return;

        float dist = atmo.ShadowDistance;

        // Compute basis.
        var dir = atmo.SunDirection.LengthSquared() > 1e-6f
            ? Vector3.Normalize(atmo.SunDirection)
            : Vector3.Normalize(new Vector3(0.45f, 0.80f, 0.38f));
        var up = MathF.Abs(dir.Y) > 0.96f ? Vector3.UnitZ : Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(up, dir));
        var lightUp = Vector3.Normalize(Vector3.Cross(dir, right));

        float span = MathF.Max(24f, dist * 2.0f);
        float texel = span / Math.Max(256, _allocatedSize);

        // Anchor stabilisation.
        bool sunChanged = !_anchorValid || Vector3.DistanceSquared(_anchorSunDirection, dir) > 1e-8f;
        bool paramsChanged = !_anchorValid || dist != _anchorDistance || _allocatedSize != _anchorMapSize;
        bool reanchor = sunChanged || paramsChanged;
        if (!reanchor)
        {
            if (ShouldRepositionAnchor(mainCamera.Position, _anchor, right, lightUp, dir, span, texel, dist))
                reanchor = true;
        }
        if (reanchor)
        {
            _anchor = SnapAnchor(mainCamera.Position, right, lightUp, dir, texel);
            _anchorValid = true;
            _anchorDistance = dist;
            _anchorMapSize = _allocatedSize;
            _anchorSunDirection = dir;
        }

        var lightCam = BuildSnappedLightCamera(_anchor, atmo.SunDirection, dist, _allocatedSize);
        ShadowCenter = _anchor;
        var lightForward = Vector3.Normalize(lightCam.Target - lightCam.Position);
        _lightRight = Vector3.Normalize(Vector3.Cross(lightForward, lightCam.Up));
        _lightUp = Vector3.Cross(_lightRight, lightForward);
        _lightForward = lightForward;
        _lightCameraPosition = lightCam.Position;
        _lightDepthValid = true;
        _lightHalfSpan = lightCam.FovY * 0.5f;

        _entityCasters.Clear();
        if (entities is not null && streamer is not null)
        {
            float maxDistSq = (dist + 24f) * (dist + 24f);
            foreach (var entity in entities.RenderEntities)
            {
                if (!entity.IsAlive || !entity.Visible || entity.VoxelGrid is not { } grid) continue;
                if (Vector3.DistanceSquared(entity.Position, ShadowCenter) > maxDistSq) continue;
                var (min, max) = grid.GetRenderBounds(entity.Position, entity.RotationEulerDeg, entity.Scale);
                if (!IntersectsLightVolume(min, max)) continue;
                _entityCasters.Add(new EntityCaster(grid, entity.Position, entity.RotationEulerDeg, entity.Scale, grid.MeshRevision));
            }
        }

        long terrainToken = streamer is OctreeChunkStreamer ocs ? ocs.ComputeTerrainShadowToken(this) : 0;
        long propToken = props is null ? 0 : props.ComputeShadowToken(this, ShadowCenter, dist);

        // Determine light/content changes.
        bool lightChanged = !HasActiveShadowMap
            || _cachedStreamer != streamer || _cachedProps != props
            || _cachedLightCamera.Position != lightCam.Position
            || _cachedLightCamera.Target != lightCam.Target
            || _cachedLightCamera.Up != lightCam.Up
            || ShadowDistance != dist;

        bool terrainChanged = terrainToken != _cachedTerrainToken;
        bool propChanged = propToken != _cachedPropToken;
        bool entityChanged = !CollectionsMarshal.AsSpan(_entityCasters).SequenceEqual(CollectionsMarshal.AsSpan(_cachedEntityCasters));
        bool contentChanged = terrainChanged || propChanged || entityChanged;

        if (!lightChanged && !contentChanged)
        {
            ReusedLastFrame = true;
            ReuseCount++;
            LastInvalidationReason = "None";
            return;
        }

        if (!lightChanged && contentChanged)
        {
            double now = Raylib.GetTime();
            if (now - _lastContentRebuildTime < ContentUpdateIntervalSeconds)
            {
                ReusedLastFrame = true;
                ReuseCount++;
                LastInvalidationReason = "CoalescedPending";
                return;
            }
        }

        // Determine reason.
        string reason;
        if (!HasActiveShadowMap)
            reason = "Initialize";
        else if (lightChanged)
            reason = "LightOrVolume";
        else if (terrainChanged)
            reason = "TerrainContent";
        else if (propChanged)
            reason = "PropContent";
        else
            reason = "EntityContent";

        LastInvalidationReason = reason;
        RebuildCount++;

        ShadowDistance = dist;

        int drawCalls = 0;

        Raylib.BeginTextureMode(_shadowTarget);
        Raylib.ClearBackground(Color.White);
        Raylib.BeginMode3D(lightCam);

        // Capture exact OpenGL light view-projection matrix configured by BeginMode3D
        var lightView = Rlgl.GetMatrixModelview();
        var lightProj = Rlgl.GetMatrixProjection();
        LightViewProjection = lightProj * lightView;

        if (streamer is not null)
        {
            drawCalls += streamer.DrawShadowPass(this, ShadowCenter, dist);
        }

        if (props is not null)
        {
            drawCalls += props.DrawShadowPass(this, ShadowCenter, dist);
        }

        foreach (var caster in _entityCasters)
        {
            drawCalls += caster.Grid.DrawShadowDepth(streamer, streamer?.ContentRegistry, this,
                caster.Position, caster.Rotation, caster.Scale);
        }

        SetAlphaCutoff(0.0f);
        Raylib.EndMode3D();
        Raylib.EndTextureMode();

        LastDrawCalls = drawCalls;
        _cachedLightCamera = lightCam;
        _cachedStreamer = streamer;
        _cachedProps = props;
        _cachedTerrainToken = terrainToken;
        _cachedPropToken = propToken;
        (_cachedEntityCasters, _entityCasters) = (_entityCasters, _cachedEntityCasters);
        _entityCasters.Clear();
        HasActiveShadowMap = true;
        _lastContentRebuildTime = Raylib.GetTime();
    }

    public void BindShadowTexture(int textureSlot = DefaultShadowTextureSlot)
    {
        if (!HasActiveShadowMap || !IsReady)
            return;

        Rlgl.ActiveTextureSlot(textureSlot);
        Rlgl.EnableTexture(_shadowTarget.Depth.Id);
        Rlgl.ActiveTextureSlot(0);
    }

    private void DisposeGpuResources()
    {
        if (Raylib.IsWindowReady())
        {
            if (_shadowTarget.Id > 0)
            {
                Rlgl.UnloadFramebuffer(_shadowTarget.Id);
            }
            if (_shadowTarget.Depth.Id > 0)
            {
                Raylib.UnloadTexture(_shadowTarget.Depth);
            }
            _depthMaterial.Shader = default;
            _cutoutDepthMaterial.Shader = default;
            if (_depthShader.Id > 0)
            {
                Raylib.UnloadShader(_depthShader);
            }
            if (_instancedDepthShader.Id > 0)
                Raylib.UnloadShader(_instancedDepthShader);
        }

        _shadowTarget = default;
        _depthShader = default;
        _instancedDepthShader = default;
        _depthMaterial = default;
        _cutoutDepthMaterial = default;
        _locAlphaCutoff = -1;
        _locInstancedAlphaCutoff = -1;
        _alphaCutoff = _instancedAlphaCutoff = float.NaN;
        _allocatedSize = 0;
        _ready = false;
        HasActiveShadowMap = false;
        _cachedEntityCasters.Clear();
        _entityCasters.Clear();
        _cachedStreamer = null;
        _cachedProps = null;
        _anchorValid = false;
        _lightDepthValid = false;
    }

    public void Dispose() => DisposeGpuResources();
}
