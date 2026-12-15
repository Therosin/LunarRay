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
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Six-plane perspective view frustum for fast per-chunk AABB visibility culling.
/// </summary>
public readonly struct ViewFrustum
{
    private readonly Plane _near;
    private readonly Plane _far;
    private readonly Plane _left;
    private readonly Plane _right;
    private readonly Plane _top;
    private readonly Plane _bottom;

    private ViewFrustum(Plane near, Plane far, Plane left, Plane right, Plane top, Plane bottom)
    {
        _near = near;
        _far = far;
        _left = left;
        _right = right;
        _top = top;
        _bottom = bottom;
    }

    public static ViewFrustum FromCamera(Camera3D camera, float aspect, float nearDist = 0.1f, float farDist = 1000f)
    {
        return Create(
            camera.Position,
            camera.Target - camera.Position,
            camera.Up,
            camera.FovY,
            aspect,
            nearDist,
            farDist);
    }

    public static ViewFrustum Create(
        Vector3 position,
        Vector3 forward,
        Vector3 up,
        float fovYDeg,
        float aspect,
        float nearDist = 0.1f,
        float farDist = 1000f)
    {
        var fwd = forward.LengthSquared() > 1e-8f ? Vector3.Normalize(forward) : Vector3.UnitZ;
        var worldUp = up.LengthSquared() > 1e-8f ? Vector3.Normalize(up) : Vector3.UnitY;
        var right = Vector3.Cross(fwd, worldUp);
        right = right.LengthSquared() > 1e-8f ? Vector3.Normalize(right) : Vector3.UnitX;
        var camUp = Vector3.Normalize(Vector3.Cross(right, fwd));

        float safeAspect = MathF.Max(0.1f, aspect);
        float halfV = farDist * MathF.Tan(Math.Clamp(fovYDeg, 10f, 170f) * 0.5f * (MathF.PI / 180f));
        float halfH = halfV * safeAspect;
        var frontMultFar = fwd * farDist;

        // Inward-facing planes: Dot(Normal, P) + D >= 0 means P is inside the frustum
        var near = MakePlane(position + (fwd * nearDist), fwd);
        var far = MakePlane(position + frontMultFar, -fwd);
        var rightPlane = MakePlane(position, Vector3.Cross(camUp, frontMultFar + (right * halfH)));
        var leftPlane = MakePlane(position, Vector3.Cross(frontMultFar - (right * halfH), camUp));
        var topPlane = MakePlane(position, Vector3.Cross(frontMultFar + (camUp * halfV), right));
        var bottomPlane = MakePlane(position, Vector3.Cross(right, frontMultFar - (camUp * halfV)));

        return new ViewFrustum(near, far, leftPlane, rightPlane, topPlane, bottomPlane);
    }

    public bool IntersectsAabb(Vector3 min, Vector3 max)
    {
        return IsBoxOnOrInsidePlane(_near, min, max)
            && IsBoxOnOrInsidePlane(_far, min, max)
            && IsBoxOnOrInsidePlane(_left, min, max)
            && IsBoxOnOrInsidePlane(_right, min, max)
            && IsBoxOnOrInsidePlane(_top, min, max)
            && IsBoxOnOrInsidePlane(_bottom, min, max);
    }

    private static Plane MakePlane(Vector3 point, Vector3 normal)
    {
        var n = normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : Vector3.UnitY;
        return new Plane(n, -Vector3.Dot(n, point));
    }

    private static bool IsBoxOnOrInsidePlane(Plane plane, Vector3 min, Vector3 max)
    {
        // Positive vertex (farthest along plane normal)
        float px = plane.Normal.X >= 0f ? max.X : min.X;
        float py = plane.Normal.Y >= 0f ? max.Y : min.Y;
        float pz = plane.Normal.Z >= 0f ? max.Z : min.Z;

        return (plane.Normal.X * px) + (plane.Normal.Y * py) + (plane.Normal.Z * pz) + plane.D >= 0f;
    }
}
