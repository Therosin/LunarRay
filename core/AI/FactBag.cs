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

using System.Globalization;

namespace LunarRay.Core.AI;

/// <summary>
/// Flat key/value + tag bag evaluated by YAML situation and dialogue conditions.
/// </summary>
public sealed class FactBag
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tags = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string key, object? value) => _values[key] = value;

    public void AddTag(string tag)
    {
        if (!string.IsNullOrWhiteSpace(tag))
            _tags.Add(tag.Trim());
    }

    public bool TryGetValue(string key, out object? value) => _values.TryGetValue(key, out value);

    public bool HasTag(string tag) => _tags.Contains(tag);

    public string GetString(string key, string fallback = "")
        => _values.TryGetValue(key, out var val) && val is not null ? Convert.ToString(val, CultureInfo.InvariantCulture) ?? fallback : fallback;

    public bool Evaluate(AiConditionSpec? condition)
    {
        if (condition is null)
            return true;

        if (condition.All is { Count: > 0 })
        {
            for (int i = 0; i < condition.All.Count; i++)
            {
                if (!Evaluate(condition.All[i]))
                    return false;
            }
            return true;
        }

        if (condition.Any is { Count: > 0 })
        {
            for (int i = 0; i < condition.Any.Count; i++)
            {
                if (Evaluate(condition.Any[i]))
                    return true;
            }
            return false;
        }

        if (condition.Not is not null)
            return !Evaluate(condition.Not);

        if (!string.IsNullOrWhiteSpace(condition.Tag))
            return HasTag(condition.Tag);

        if (string.IsNullOrWhiteSpace(condition.Fact))
            return true;

        _values.TryGetValue(condition.Fact, out var actual);
        string op = string.IsNullOrWhiteSpace(condition.Op) ? "==" : condition.Op.Trim();

        if (string.Equals(op, "exists", StringComparison.OrdinalIgnoreCase))
            return actual is not null;

        if (TryAsDouble(actual, out double leftNum) && TryAsDouble(condition.Value, out double rightNum))
        {
            return op switch
            {
                ">" => leftNum > rightNum,
                ">=" => leftNum >= rightNum,
                "<" => leftNum < rightNum,
                "<=" => leftNum <= rightNum,
                "!=" => Math.Abs(leftNum - rightNum) > 1e-5,
                _ => Math.Abs(leftNum - rightNum) <= 1e-5,
            };
        }

        if (actual is bool leftBool && TryAsBool(condition.Value, out bool rightBool))
            return op == "!=" ? leftBool != rightBool : leftBool == rightBool;

        string leftStr = actual is null ? string.Empty : Convert.ToString(actual, CultureInfo.InvariantCulture) ?? string.Empty;
        string rightStr = condition.Value is null ? string.Empty : Convert.ToString(condition.Value, CultureInfo.InvariantCulture) ?? string.Empty;
        bool eq = string.Equals(leftStr, rightStr, StringComparison.OrdinalIgnoreCase);
        return op == "!=" ? !eq : eq;
    }

    private static bool TryAsDouble(object? value, out double result)
    {
        switch (value)
        {
            case double d: result = d; return true;
            case float f: result = f; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static bool TryAsBool(object? value, out bool result)
    {
        switch (value)
        {
            case bool b: result = b; return true;
            case string s when bool.TryParse(s, out bool parsed):
                result = parsed;
                return true;
            default:
                result = false;
                return false;
        }
    }
}
