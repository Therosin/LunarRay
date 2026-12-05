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
using LunarRay.Core.World.Content;

namespace LunarRay.Core.IO;

public enum IOPortType
{
    Boolean = 0,
    Number = 1,
    String = 2,
    Any = 3,
}

public enum IOPortDirection
{
    Input = 0,
    Output = 1,
}

public enum IOInputMode
{
    Single = 0,
    Multi = 1,
}

public static class IOPortUtility
{
    public static IOPortType ParseType(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "bool" or "boolean" or "signal" => IOPortType.Boolean,
        "num" or "number" or "float" or "int" => IOPortType.Number,
        "str" or "string" or "text" => IOPortType.String,
        "any" or "variant" or "*" => IOPortType.Any,
        _ => IOPortType.Boolean,
    };

    public static IOInputMode ParseMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "multi" or "multiple" or "many" => IOInputMode.Multi,
        _ => IOInputMode.Single,
    };

    public static IOPortDirection ParseDirection(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "in" or "input" => IOPortDirection.Input,
        "out" or "output" => IOPortDirection.Output,
        _ => throw new ArgumentException($"Unknown IO port direction '{raw}'. Expected 'input' or 'output'.", nameof(raw)),
    };

    public static string ToTypeName(IOPortType type) => type switch
    {
        IOPortType.Boolean => "boolean",
        IOPortType.Number => "number",
        IOPortType.String => "string",
        IOPortType.Any => "any",
        _ => "boolean",
    };

    public static string ToModeName(IOInputMode mode) => mode == IOInputMode.Multi ? "multi" : "single";
}

public sealed class IOPortDefinition
{
    public string Name { get; }
    public IOPortDirection Direction { get; }
    public IOPortType Type { get; }
    public IOInputMode Mode { get; }
    public IOValue DefaultValue { get; }
    public Vector3? LocalAnchor { get; }

    public IOPortDefinition(
        string name,
        IOPortDirection direction,
        IOPortType type = IOPortType.Boolean,
        IOInputMode mode = IOInputMode.Single,
        IOValue? defaultValue = null,
        Vector3? localAnchor = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("IO port name cannot be empty.", nameof(name));

        Name = name.Trim();
        Direction = direction;
        Type = type;
        Mode = direction == IOPortDirection.Input ? mode : IOInputMode.Single;
        LocalAnchor = localAnchor;

        if (defaultValue is not null && defaultValue.TryCoerceTo(type, out var coerced))
            DefaultValue = coerced;
        else
            DefaultValue = IOValue.DefaultFor(type);
    }

    public static IOPortDefinition FromYamlSpec(string name, IOPortDirection direction, PrefabIOPortSpec spec)
    {
        var type = IOPortUtility.ParseType(spec.Type);
        var mode = IOPortUtility.ParseMode(spec.Mode);
        IOValue? defVal = ParseYamlDefaultValue(spec.Default, type);
        Vector3? anchor = spec.Anchor is { Length: >= 3 } a
            ? new Vector3(a[0], a[1], a[2])
            : null;
        return new IOPortDefinition(name, direction, type, mode, defVal, anchor);
    }

    private static IOValue? ParseYamlDefaultValue(object? raw, IOPortType targetType)
    {
        if (raw is null)
            return null;

        // YamlDotNet deserializes untyped 'object?' scalars as strings; parse typed defaults cleanly.
        if (raw is string s)
        {
            string trimmed = s.Trim();
            if (targetType == IOPortType.Boolean && bool.TryParse(trimmed, out bool b))
                return IOValue.FromBool(b);
            if (targetType == IOPortType.Number &&
                double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
                return IOValue.FromNumber(d);
            if (targetType == IOPortType.Any)
            {
                if (bool.TryParse(trimmed, out bool ab)) return IOValue.FromBool(ab);
                if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ad))
                    return IOValue.FromNumber(ad);
            }
        }

        return IOValue.FromObject(raw);
    }
}

/// <summary>
/// Per-entity IO port declarations and committed signal buffers.
/// Inputs are only updated during Phase 1 (Commit) of IONetworkManager.StepTick().
/// </summary>
public sealed class EntityIOComponent
{
    private readonly Dictionary<string, IOPortDefinition> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IOPortDefinition> _outputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IOValue> _committedInputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<IOValue>> _committedMultiInputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IOValue> _committedOutputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IOValue> _stagedOutputs = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, IOPortDefinition> Inputs => _inputs;
    public IReadOnlyDictionary<string, IOPortDefinition> Outputs => _outputs;
    public bool HasAnyPorts => _inputs.Count > 0 || _outputs.Count > 0;

    public void AddPort(IOPortDefinition port)
    {
        ArgumentNullException.ThrowIfNull(port);
        if (port.Direction == IOPortDirection.Input)
        {
            _inputs[port.Name] = port;
            _committedInputs[port.Name] = port.DefaultValue;
            _committedMultiInputs[port.Name] = [];
        }
        else
        {
            _outputs[port.Name] = port;
            _committedOutputs[port.Name] = port.DefaultValue;
            _stagedOutputs.Remove(port.Name);
        }
    }

    public bool RemovePort(IOPortDirection direction, string portName)
    {
        if (string.IsNullOrWhiteSpace(portName))
            return false;
        string key = portName.Trim();
        if (direction == IOPortDirection.Input)
        {
            _committedInputs.Remove(key);
            _committedMultiInputs.Remove(key);
            return _inputs.Remove(key);
        }
        else
        {
            _committedOutputs.Remove(key);
            _stagedOutputs.Remove(key);
            return _outputs.Remove(key);
        }
    }

    public bool TryGetInputPort(string portName, out IOPortDefinition port)
        => _inputs.TryGetValue(portName, out port!);

    public bool TryGetOutputPort(string portName, out IOPortDefinition port)
        => _outputs.TryGetValue(portName, out port!);

    public IOValue GetCommittedInput(string portName)
    {
        if (_committedInputs.TryGetValue(portName, out var val))
            return val;
        return _inputs.TryGetValue(portName, out var def) ? def.DefaultValue : IOValue.Nil;
    }

    public IReadOnlyList<IOValue> GetCommittedInputValues(string portName)
    {
        if (_committedMultiInputs.TryGetValue(portName, out var list))
            return list;
        return [];
    }

    public IOValue GetCommittedOutput(string portName)
    {
        if (_committedOutputs.TryGetValue(portName, out var val))
            return val;
        return _outputs.TryGetValue(portName, out var def) ? def.DefaultValue : IOValue.Nil;
    }

    public IOValue GetLatestOutput(string portName)
    {
        if (_stagedOutputs.TryGetValue(portName, out var staged))
            return staged;
        return GetCommittedOutput(portName);
    }

    internal void StageOutput(string portName, IOValue value)
    {
        _stagedOutputs[portName] = value;
    }

    internal bool CommitStagedOutput(string portName, out IOValue committedValue)
    {
        if (_stagedOutputs.Remove(portName, out var staged))
        {
            var prev = GetCommittedOutput(portName);
            _committedOutputs[portName] = staged;
            committedValue = staged;
            return !prev.Equals(staged);
        }

        committedValue = GetCommittedOutput(portName);
        return false;
    }

    internal bool ApplyCommittedInput(string portName, IOValue aggregateValue, List<IOValue> multiValues, out IOValue oldValue)
    {
        oldValue = GetCommittedInput(portName);
        var prevList = _committedMultiInputs.TryGetValue(portName, out var existing) ? existing : [];

        bool valueChanged = !oldValue.Equals(aggregateValue);
        bool listChanged = prevList.Count != multiValues.Count;
        if (!listChanged)
        {
            for (int i = 0; i < prevList.Count; i++)
            {
                if (!prevList[i].Equals(multiValues[i]))
                {
                    listChanged = true;
                    break;
                }
            }
        }

        _committedInputs[portName] = aggregateValue;
        _committedMultiInputs[portName] = multiValues;
        return valueChanged || listChanged;
    }

    public Vector3 ResolveWorldPortAnchor(EntityNode entity, IOPortDirection direction, string portName)
    {
        IOPortDefinition? port = null;
        if (direction == IOPortDirection.Input) _inputs.TryGetValue(portName, out port);
        else _outputs.TryGetValue(portName, out port);

        if (port?.LocalAnchor is Vector3 localAnchor)
            return entity.TransformLocalPoint(localAnchor);

        return entity.WorldCenter;
    }
}
