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
using LunarRay.Core.Entities;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Renders generic world-space visual effects attached to <see cref="EntityNode"/> instances
/// (such as procedural <see cref="FireShader"/> flames) in a depth-tested additive pass.
/// </summary>
public sealed class EntityEffectRenderer : IDisposable
{
    private readonly FireShader _fireShader = new();

    public void Draw3D(EntityManager entities, float elapsedTime)
    {
        if (!Raylib.IsWindowReady())
            return;

        bool shaderStarted = false;
        try
        {
            foreach (var entity in entities.RenderEntities)
            {
                if (!entity.IsAlive || !entity.Visible || entity.VisualEffects.Count == 0)
                    continue;

                var rot = EntityNode.CreateEulerRotationMatrix(entity.RotationEulerDeg);
                var up = Vector3.TransformNormal(Vector3.UnitY, rot);
                var right = Vector3.TransformNormal(Vector3.UnitX, rot);
                var fwd = Vector3.TransformNormal(Vector3.UnitZ, rot);
                var axisAUnit = Vector3.Normalize(right + fwd);
                var axisBUnit = Vector3.Normalize(right - fwd);

                foreach (var effect in entity.VisualEffects.Values)
                {
                    if (!effect.Enabled || effect.Intensity <= 0.001f)
                        continue;

                    if (!string.Equals(effect.Type, "fire", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!shaderStarted)
                    {
                        if (!_fireShader.TryInitialize())
                            return;

                        Rlgl.DrawRenderBatchActive();
                        Rlgl.DisableDepthMask();
                        Rlgl.DisableBackfaceCulling();
                        Raylib.BeginBlendMode(BlendMode.Additive);
                        Raylib.BeginShaderMode(_fireShader.Shader);
                        shaderStarted = true;
                    }

                    var scaledOffset = new Vector3(
                        effect.Offset.X * entity.Scale.X,
                        effect.Offset.Y * entity.Scale.Y,
                        effect.Offset.Z * entity.Scale.Z);
                    var worldBase = entity.Position + Vector3.Transform(scaledOffset, rot);
                    float height = MathF.Max(0.02f, effect.Height * entity.Scale.Y);
                    float halfW = MathF.Max(0.01f, effect.Width * 0.5f * MathF.Max(entity.Scale.X, entity.Scale.Z));
                    var worldTop = worldBase + (up * height);

                    float phase = ComputePhase(entity.EntityId, effect.Id);
                    _fireShader.Update(
                        elapsedTime + phase,
                        effect.Intensity,
                        effect.CoreColor,
                        effect.MidColor,
                        effect.TipColor);

                    DrawFlameQuad(worldBase, worldTop, axisAUnit * halfW);
                    DrawFlameQuad(worldBase, worldTop, axisBUnit * halfW);
                    Rlgl.DrawRenderBatchActive();
                }
            }
        }
        finally
        {
            if (shaderStarted)
            {
                Raylib.EndShaderMode();
                Raylib.EndBlendMode();
                Rlgl.EnableBackfaceCulling();
                Rlgl.EnableDepthMask();
            }
        }
    }

    private static float ComputePhase(string entityId, string effectId)
    {
        unchecked
        {
            uint hash = 2166136261u;
            for (int i = 0; i < entityId.Length; i++)
            {
                hash ^= entityId[i];
                hash *= 16777619u;
            }
            for (int i = 0; i < effectId.Length; i++)
            {
                hash ^= effectId[i];
                hash *= 16777619u;
            }
            return (hash % 1000u) * 0.037f;
        }
    }

    private static void DrawFlameQuad(Vector3 bottomCenter, Vector3 topCenter, Vector3 halfAxis)
    {
        var b0 = bottomCenter - halfAxis;
        var b1 = bottomCenter + halfAxis;
        var t1 = topCenter + halfAxis;
        var t0 = topCenter - halfAxis;

        Rlgl.Begin(DrawMode.Quads);
        Rlgl.Color4ub(255, 255, 255, 255);
        Rlgl.TexCoord2f(0f, 0f); Rlgl.Vertex3f(b0.X, b0.Y, b0.Z);
        Rlgl.TexCoord2f(1f, 0f); Rlgl.Vertex3f(b1.X, b1.Y, b1.Z);
        Rlgl.TexCoord2f(1f, 1f); Rlgl.Vertex3f(t1.X, t1.Y, t1.Z);
        Rlgl.TexCoord2f(0f, 1f); Rlgl.Vertex3f(t0.X, t0.Y, t0.Z);
        Rlgl.End();
    }

    public void Dispose()
    {
        _fireShader.Dispose();
    }
}
