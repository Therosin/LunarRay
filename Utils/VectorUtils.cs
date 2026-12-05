/**
 * Copyright (C) 2025 Theros <https://github.com/therosin>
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
using static Raylib_cs.Raylib;

namespace LunarRay.Utils;

public class VectorUtils
{
    /// <summary>
    /// Creates a Vector3 from individual float components.
    /// </summary>
    /// <remarks>
    /// This is a convenience method to improve code readability.
    /// </remarks>
    public static Vector3 CreateVector3(float x, float y, float z)
    {
        return new Vector3(x, y, z);
    }

    /// <summary>
    /// Creates a Vector2 from individual float components.
    /// </summary>
    /// <remarks>
    /// This is a convenience method to improve code readability.
    /// </remarks>
    public static Vector2 CreateVector2(float x, float y)
    {
        return new Vector2(x, y);
    }

    // ----------------------------------------------------------------------
    // Helpers for Complex Vector Operations
    // ----------------------------------------------------------------------

    /// <summary>
    /// Create an array of Vector3 from an array of float triplets.
    /// </summary>
    public static Vector3[] CreateVector3Array(float[][] triplets)
    {
        return triplets.Select(t => new Vector3(t[0], t[1], t[2])).ToArray();
    }

    /// <summary>
    /// Create an array of Vector2 from an array of float pairs.
    /// </summary>
    public static Vector2[] CreateVector2Array(float[][] pairs)
    {
        return pairs.Select(p => new Vector2(p[0], p[1])).ToArray();
    }

    /// <summary>
    /// Generate a list of Vector3 positions forming a grid in the XZ plane.
    /// </summary>
    public static List<Vector3> GenerateGridXZ(int width, int depth, float spacing)
    {
        var positions = new List<Vector3>();

        for (int x = 0; x < width; x++)
        {
            for (int z = 0; z < depth; z++)
            {
                positions.Add(new Vector3(x * spacing, 0, z * spacing));
            }
        }

        return positions;
    }

    /// <summary>
    /// Generate a list of Vector2 positions forming a grid in the XY plane.
    /// </summary>
    public static List<Vector2> GenerateGridXY(int width, int height, float spacing)
    {
        var positions = new List<Vector2>();

        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                positions.Add(new Vector2(x * spacing, y * spacing));
            }
        }

        return positions;
    }
}
