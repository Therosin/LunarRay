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
using MoonSharp.Interpreter;

namespace LunarRay.Core.IO;

public enum IOValueKind
{
    Nil = 0,
    Boolean = 1,
    Number = 2,
    String = 3,
    Table = 4,
}

/// <summary>
/// Type-preserving Lua table key so numeric, boolean, and string keys round-trip
/// losslessly across IO ports, pub/sub messages, and isolated sandboxes.
/// </summary>
public readonly record struct IOTableKey(IOValueKind Kind, string StringKey, double NumberKey, bool BoolKey)
{
    public static IOTableKey FromString(string s) => new(IOValueKind.String, s ?? string.Empty, 0.0, false);
    public static IOTableKey FromNumber(double n) => new(IOValueKind.Number, string.Empty, n == 0.0 ? 0.0 : n, false);
    public static IOTableKey FromBool(bool b) => new(IOValueKind.Boolean, string.Empty, 0.0, b);

    public DynValue ToDynValue() => Kind switch
    {
        IOValueKind.String => DynValue.NewString(StringKey),
        IOValueKind.Number => DynValue.NewNumber(NumberKey),
        IOValueKind.Boolean => DynValue.NewBoolean(BoolKey),
        _ => DynValue.Nil,
    };

    public int EstimatedByteSize => Kind switch
    {
        IOValueKind.String => 16 + (StringKey.Length * 2),
        IOValueKind.Number => 8,
        IOValueKind.Boolean => 4,
        _ => 4,
    };
}

/// <summary>
/// Immutable, cycle-free, serialization-safe signal value transmitted over LunarRay IO ports.
/// Rejects functions, coroutines, userdata, and cyclic tables so values can cross safely
/// between the main game VM, native C# devices, and restricted player sandboxes.
/// </summary>
public sealed class IOValue : IEquatable<IOValue>
{
    public static IOValue Nil { get; } = new(IOValueKind.Nil, false, 0.0, string.Empty, null);
    public static IOValue False { get; } = new(IOValueKind.Boolean, false, 0.0, string.Empty, null);
    public static IOValue True { get; } = new(IOValueKind.Boolean, true, 1.0, string.Empty, null);
    public static IOValue Zero { get; } = new(IOValueKind.Number, false, 0.0, string.Empty, null);
    public static IOValue EmptyString { get; } = new(IOValueKind.String, false, 0.0, string.Empty, null);

    private readonly IReadOnlyDictionary<IOTableKey, IOValue>? _tableEntries;

    public IOValueKind Kind { get; }
    public bool BoolValue { get; }
    public double NumberValue { get; }
    public string StringValue { get; }
    public IReadOnlyDictionary<IOTableKey, IOValue>? TableEntries => _tableEntries;

    private IOValue(
        IOValueKind kind,
        bool boolValue,
        double numberValue,
        string stringValue,
        IReadOnlyDictionary<IOTableKey, IOValue>? tableEntries)
    {
        Kind = kind;
        BoolValue = boolValue;
        NumberValue = numberValue;
        StringValue = stringValue;
        _tableEntries = tableEntries;
    }

    public static IOValue FromBool(bool value) => value ? True : False;

    public static IOValue FromNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentException("IOValue number cannot be NaN or Infinity.", nameof(value));
        return value == 0.0 ? Zero : new IOValue(IOValueKind.Number, value != 0.0, value, string.Empty, null);
    }

    public static IOValue FromString(string? value)
        => string.IsNullOrEmpty(value) ? EmptyString : new IOValue(IOValueKind.String, true, 0.0, value, null);

    public static IOValue FromTable(IReadOnlyDictionary<IOTableKey, IOValue> entries)
    {
        var copy = new Dictionary<IOTableKey, IOValue>(entries.Count);
        foreach (var kv in entries)
            copy[kv.Key] = kv.Value;
        return new IOValue(IOValueKind.Table, copy.Count > 0, copy.Count, string.Empty, copy);
    }

    public static IOValue FromTable(IReadOnlyDictionary<string, IOValue> entries)
    {
        var copy = new Dictionary<IOTableKey, IOValue>(entries.Count);
        foreach (var kv in entries)
            copy[IOTableKey.FromString(kv.Key)] = kv.Value;
        return new IOValue(IOValueKind.Table, copy.Count > 0, copy.Count, string.Empty, copy);
    }

    /// <summary>
    /// Signal-activity indicator used by 3D wire coloring (true, non-zero number, non-empty string/table).
    /// </summary>
    public bool IsActive => Kind switch
    {
        IOValueKind.Nil => false,
        IOValueKind.Boolean => BoolValue,
        IOValueKind.Number => Math.Abs(NumberValue) > 1e-9,
        IOValueKind.String => StringValue.Length > 0,
        IOValueKind.Table => _tableEntries is { Count: > 0 },
        _ => false,
    };

    public static IOValue DefaultFor(IOPortType type) => type switch
    {
        IOPortType.Boolean => False,
        IOPortType.Number => Zero,
        IOPortType.String => EmptyString,
        IOPortType.Any => Nil,
        _ => Nil,
    };

    public static IOValue FromObject(object? raw)
    {
        return raw switch
        {
            null => Nil,
            IOValue v => v,
            DynValue dv => FromDynValue(dv),
            bool b => FromBool(b),
            int i => FromNumber(i),
            long l => FromNumber(l),
            float f => FromNumber(f),
            double d => FromNumber(d),
            decimal m => FromNumber((double)m),
            string s => FromString(s),
            IDictionary<object, object?> map => FromRawDictionary(map),
            _ => FromString(Convert.ToString(raw, CultureInfo.InvariantCulture)),
        };
    }

    public const int DefaultMaxNodes = 2_048;
    public const int DefaultMaxBytes = 256 * 1024;

    public static IOValue FromDynValue(DynValue? dv, int maxNodes = DefaultMaxNodes, int maxBytes = DefaultMaxBytes)
    {
        if (dv is null || dv.IsNil())
            return Nil;

        int remainingNodes = Math.Max(1, maxNodes);
        int remainingBytes = Math.Max(16, maxBytes);
        return FromDynValueInternal(
            dv,
            new HashSet<Table>(ReferenceEqualityComparer.Instance),
            depth: 0,
            maxNodes: remainingNodes,
            maxBytes: remainingBytes,
            ref remainingNodes,
            ref remainingBytes);
    }

    private static IOValue FromDynValueInternal(
        DynValue dv,
        HashSet<Table> ancestors,
        int depth,
        int maxNodes,
        int maxBytes,
        ref int remainingNodes,
        ref int remainingBytes)
    {
        if (depth > 16)
            throw new ScriptRuntimeException("IOValue table nesting exceeds maximum depth (16).");

        if (--remainingNodes < 0)
            throw new ScriptRuntimeException($"IOValue exceeds maximum node budget ({maxNodes}).");

        switch (dv.Type)
        {
            case DataType.Nil:
            case DataType.Void:
                ChargeBytes(4, maxBytes, ref remainingBytes);
                return Nil;
            case DataType.Boolean:
                ChargeBytes(4, maxBytes, ref remainingBytes);
                return FromBool(dv.Boolean);
            case DataType.Number:
                if (double.IsNaN(dv.Number) || double.IsInfinity(dv.Number))
                    throw new ScriptRuntimeException("IOValue number cannot be NaN or Infinity.");
                ChargeBytes(8, maxBytes, ref remainingBytes);
                return FromNumber(dv.Number);
            case DataType.String:
                string str = dv.String ?? string.Empty;
                ChargeBytes(16 + (str.Length * 2), maxBytes, ref remainingBytes);
                return FromString(str);
            case DataType.Table:
                var tbl = dv.Table;
                if (tbl is null)
                {
                    ChargeBytes(4, maxBytes, ref remainingBytes);
                    return Nil;
                }
                if (!ancestors.Add(tbl))
                    throw new ScriptRuntimeException("IOValue cannot contain cyclic Lua tables.");
                ChargeBytes(32, maxBytes, ref remainingBytes);
                try
                {
                    var dict = new Dictionary<IOTableKey, IOValue>();
                    foreach (var pair in tbl.Pairs)
                    {
                        if (pair.Value.IsNil()) continue;
                        IOTableKey key;
                        switch (pair.Key.Type)
                        {
                            case DataType.String:
                                key = IOTableKey.FromString(pair.Key.String);
                                break;
                            case DataType.Number:
                                if (double.IsNaN(pair.Key.Number) || double.IsInfinity(pair.Key.Number))
                                    throw new ScriptRuntimeException("IOValue table numeric key cannot be NaN or Infinity.");
                                key = IOTableKey.FromNumber(pair.Key.Number);
                                break;
                            case DataType.Boolean:
                                key = IOTableKey.FromBool(pair.Key.Boolean);
                                break;
                            default:
                                throw new ScriptRuntimeException($"Unsupported IOValue table key type '{pair.Key.Type}'.");
                        }
                        ChargeBytes(key.EstimatedByteSize, maxBytes, ref remainingBytes);
                        dict[key] = FromDynValueInternal(pair.Value, ancestors, depth + 1, maxNodes, maxBytes, ref remainingNodes, ref remainingBytes);
                    }
                    return FromTable(dict);
                }
                finally
                {
                    ancestors.Remove(tbl);
                }
            default:
                throw new ScriptRuntimeException($"Unsupported IOValue type '{dv.Type}'. Only nil, boolean, number, string, and plain tables are permitted.");
        }
    }

    private static void ChargeBytes(int bytes, int maxBytes, ref int remainingBytes)
    {
        remainingBytes -= bytes;
        if (remainingBytes < 0)
            throw new ScriptRuntimeException($"IOValue exceeds maximum byte budget ({maxBytes} B).");
    }

    public DynValue ToDynValue(Script script)
    {
        return Kind switch
        {
            IOValueKind.Nil => DynValue.Nil,
            IOValueKind.Boolean => DynValue.NewBoolean(BoolValue),
            IOValueKind.Number => DynValue.NewNumber(NumberValue),
            IOValueKind.String => DynValue.NewString(StringValue),
            IOValueKind.Table => ToLuaTable(script),
            _ => DynValue.Nil,
        };
    }

    private DynValue ToLuaTable(Script script)
    {
        var tbl = new Table(script);
        if (_tableEntries is not null)
        {
            foreach (var kv in _tableEntries)
                tbl.Set(kv.Key.ToDynValue(), kv.Value.ToDynValue(script));
        }
        return DynValue.NewTable(tbl);
    }

    public bool TryCoerceTo(IOPortType targetType, out IOValue coerced)
    {
        if (targetType == IOPortType.Any)
        {
            coerced = this;
            return true;
        }

        if (Kind == IOValueKind.Nil)
        {
            coerced = DefaultFor(targetType);
            return true;
        }

        switch (targetType)
        {
            case IOPortType.Boolean:
                if (Kind == IOValueKind.Boolean) { coerced = this; return true; }
                if (Kind == IOValueKind.Number) { coerced = FromBool(Math.Abs(NumberValue) > 1e-9); return true; }
                coerced = False;
                return false;

            case IOPortType.Number:
                if (Kind == IOValueKind.Number) { coerced = this; return true; }
                if (Kind == IOValueKind.Boolean) { coerced = FromNumber(BoolValue ? 1.0 : 0.0); return true; }
                coerced = Zero;
                return false;

            case IOPortType.String:
                if (Kind == IOValueKind.String) { coerced = this; return true; }
                coerced = EmptyString;
                return false;

            default:
                coerced = this;
                return true;
        }
    }

    public static bool ArePortTypesCompatible(IOPortType sourceType, IOPortType targetType)
    {
        if (sourceType == targetType) return true;
        if (sourceType == IOPortType.Any || targetType == IOPortType.Any) return true;
        if ((sourceType == IOPortType.Boolean && targetType == IOPortType.Number) ||
            (sourceType == IOPortType.Number && targetType == IOPortType.Boolean))
            return true;
        return false;
    }

    private static IOValue FromRawDictionary(IDictionary<object, object?> map)
    {
        var dict = new Dictionary<IOTableKey, IOValue>(map.Count);
        foreach (var kv in map)
        {
            if (kv.Key is null) continue;
            IOTableKey key = kv.Key switch
            {
                bool b => IOTableKey.FromBool(b),
                int i => IOTableKey.FromNumber(i),
                long l => IOTableKey.FromNumber(l),
                float f => IOTableKey.FromNumber(f),
                double d => IOTableKey.FromNumber(d),
                decimal m => IOTableKey.FromNumber((double)m),
                _ => IOTableKey.FromString(kv.Key.ToString() ?? string.Empty),
            };
            dict[key] = FromObject(kv.Value);
        }
        return FromTable(dict);
    }

    public bool Equals(IOValue? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Kind != other.Kind) return false;

        return Kind switch
        {
            IOValueKind.Nil => true,
            IOValueKind.Boolean => BoolValue == other.BoolValue,
            IOValueKind.Number => Math.Abs(NumberValue - other.NumberValue) <= 1e-9,
            IOValueKind.String => string.Equals(StringValue, other.StringValue, StringComparison.Ordinal),
            IOValueKind.Table => TablesEqual(_tableEntries, other._tableEntries),
            _ => false,
        };
    }

    private static bool TablesEqual(
        IReadOnlyDictionary<IOTableKey, IOValue>? a,
        IReadOnlyDictionary<IOTableKey, IOValue>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var bv) || !kv.Value.Equals(bv))
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is IOValue other && Equals(other);

    public override int GetHashCode() => Kind switch
    {
        IOValueKind.Nil => 0,
        IOValueKind.Boolean => HashCode.Combine(Kind, BoolValue),
        IOValueKind.Number => HashCode.Combine(Kind, Math.Round(NumberValue, 6)),
        IOValueKind.String => HashCode.Combine(Kind, StringValue),
        IOValueKind.Table => HashCode.Combine(Kind, _tableEntries?.Count ?? 0),
        _ => 0,
    };

    public override string ToString() => Kind switch
    {
        IOValueKind.Nil => "nil",
        IOValueKind.Boolean => BoolValue ? "true" : "false",
        IOValueKind.Number => NumberValue.ToString("G", CultureInfo.InvariantCulture),
        IOValueKind.String => StringValue,
        IOValueKind.Table => $"table({_tableEntries?.Count ?? 0})",
        _ => "nil",
    };
}
