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

using System.Collections;
using System.Globalization;
using System.Numerics;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.Entities;

/// <summary>
/// Data-driven visual effect attached to an <see cref="EntityNode"/> (e.g. procedural fire shader flames).
/// Configured from YAML prefabs (`effects:`) or dynamically from Lua (`ent:SetEffect(...)`).
/// </summary>
public sealed class EntityVisualEffect
{
    public string Id { get; set; } = "default";
    public string Type { get; set; } = "fire";
    public Vector3 Offset { get; set; }
    public float Width { get; set; } = 0.35f;
    public float Height { get; set; } = 0.65f;
    public float Intensity { get; set; } = 1.0f;
    public bool Enabled { get; set; } = true;
    public Vector3 CoreColor { get; set; } = FireShader.DefaultCoreColor;
    public Vector3 MidColor { get; set; } = FireShader.DefaultMidColor;
    public Vector3 TipColor { get; set; } = FireShader.DefaultTipColor;

    public EntityVisualEffect Clone() => new()
    {
        Id = Id,
        Type = Type,
        Offset = Offset,
        Width = Width,
        Height = Height,
        Intensity = Intensity,
        Enabled = Enabled,
        CoreColor = CoreColor,
        MidColor = MidColor,
        TipColor = TipColor,
    };

    /// <summary>
    /// Parses a color from hex strings (<c>#RRGGBB</c>, <c>RRGGBB</c>, <c>#RGB</c>),
    /// 3-element numeric sequences (<c>0..1</c> or <c>0..255</c>), or <see cref="Vector3"/>.
    /// </summary>
    public static Vector3 ParseColorVec3(object? raw, Vector3 fallback)
    {
        if (raw is null)
            return fallback;

        if (raw is Vector3 v3)
            return ClampNormalizedColor(v3);

        if (raw is string s)
            return TryParseHexColor(s, out var hexVec) ? hexVec : fallback;

        if (raw is IEnumerable seq)
        {
            Span<float> comps = stackalloc float[3];
            int count = 0;
            foreach (var item in seq)
            {
                if (count >= 3) break;
                if (item is null) continue;
                try
                {
                    float val = Convert.ToSingle(item, CultureInfo.InvariantCulture);
                    if (!float.IsFinite(val)) return fallback;
                    comps[count++] = val;
                }
                catch
                {
                    return fallback;
                }
            }
            if (count == 3)
            {
                float r = comps[0], g = comps[1], b = comps[2];
                if (r > 1.001f || g > 1.001f || b > 1.001f)
                {
                    r /= 255f;
                    g /= 255f;
                    b /= 255f;
                }
                return ClampNormalizedColor(new Vector3(r, g, b));
            }
        }

        return fallback;
    }

    private static Vector3 ClampNormalizedColor(Vector3 c) => new(
        Math.Clamp(c.X, 0f, 1f),
        Math.Clamp(c.Y, 0f, 1f),
        Math.Clamp(c.Z, 0f, 1f));

    private static bool TryParseHexColor(string raw, out Vector3 color)
    {
        color = default;
        var s = raw.Trim();
        if (s.StartsWith('#'))
            s = s[1..];
        else if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s[2..];

        if (s.Length == 3)
        {
            if (int.TryParse(s[0..1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r4) &&
                int.TryParse(s[1..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g4) &&
                int.TryParse(s[2..3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b4))
            {
                color = new Vector3((r4 * 17) / 255f, (g4 * 17) / 255f, (b4 * 17) / 255f);
                return true;
            }
            return false;
        }

        if (s.Length is 6 or 8)
        {
            if (int.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
                int.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
                int.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
            {
                color = new Vector3(r / 255f, g / 255f, b / 255f);
                return true;
            }
        }

        return false;
    }
}
