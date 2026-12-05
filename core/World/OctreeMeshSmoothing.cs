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

namespace LunarRay.Core.World;

public static class OctreeMeshSmoothing
{
    public static Vector3 ComputeDensityGradientNormal(
        Func<Vector3, bool> sampleSolid,
        Vector3 worldPosition,
        float sampleStep,
        Vector3 fallbackNormal)
    {
        if (sampleSolid is null) throw new ArgumentNullException(nameof(sampleSolid));

        float h = sampleStep <= 0f ? 0.01f : sampleStep;

        float Sample(Vector3 p) => sampleSolid(p) ? 1f : 0f;

        float sx1 = Sample(new Vector3(worldPosition.X + h, worldPosition.Y, worldPosition.Z));
        float sx0 = Sample(new Vector3(worldPosition.X - h, worldPosition.Y, worldPosition.Z));
        float sy1 = Sample(new Vector3(worldPosition.X, worldPosition.Y + h, worldPosition.Z));
        float sy0 = Sample(new Vector3(worldPosition.X, worldPosition.Y - h, worldPosition.Z));
        float sz1 = Sample(new Vector3(worldPosition.X, worldPosition.Y, worldPosition.Z + h));
        float sz0 = Sample(new Vector3(worldPosition.X, worldPosition.Y, worldPosition.Z - h));

        // Occupancy rises from empty->solid; negate to point outward from solid volume.
        var n = new Vector3(-(sx1 - sx0), -(sy1 - sy0), -(sz1 - sz0));
        if (n.LengthSquared() < 1e-6f)
            n = fallbackNormal;

        if (n.LengthSquared() < 1e-6f)
            return Vector3.UnitY;

        return Vector3.Normalize(n);
    }
}
