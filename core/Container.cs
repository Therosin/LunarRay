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

using System;
using System.Collections.Generic;

namespace LunarRay.Core;

/// <summary>
/// Thread-safe, type-keyed service registry for LunarRay subsystems and binders.
/// Instantiable so unit tests and isolated worlds never collide, with a static
/// <see cref="Container"/> facade for engine-wide runtime services.
/// </summary>
public sealed class ServiceContainer
{
    private static readonly Logger _logger = new("Container");

    private readonly object _sync = new();
    private readonly Dictionary<Type, object> _entries = new();

    public int Count
    {
        get { lock (_sync) return _entries.Count; }
    }

    /// <summary>Registers or replaces a service instance under its exact declared type key <typeparamref name="T"/>.</summary>
    public void Register<T>(T instance) where T : class
    {
        if (instance is null)
        {
            _logger.LogError($"Cannot register a null {typeof(T).Name}.");
            return;
        }

        lock (_sync)
            _entries[typeof(T)] = instance;
    }

    /// <summary>Resolves a registered service without logging on miss.</summary>
    public bool TryGet<T>(out T? instance) where T : class
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(typeof(T), out var value) && value is T typed)
            {
                instance = typed;
                return true;
            }

            instance = null;
            return false;
        }
    }

    /// <summary>Resolves a service by its exact type key, logging an error and returning null if absent.</summary>
    public T? Get<T>() where T : class
    {
        if (TryGet<T>(out var instance))
            return instance;

        _logger.LogError($"Service '{typeof(T).Name}' is not registered.");
        return null;
    }

    /// <summary>Resolves a required service by type key, throwing if absent.</summary>
    public T GetRequired<T>() where T : class
        => TryGet<T>(out var instance) && instance is not null
            ? instance
            : throw new InvalidOperationException($"Service '{typeof(T).FullName}' is not registered.");

    /// <summary>Resolves a service by its registered type's full or simple name without logging on miss.</summary>
    public bool TryGet(string typeName, out object? instance)
    {
        instance = null;
        if (string.IsNullOrWhiteSpace(typeName))
            return false;

        lock (_sync)
        {
            foreach (var kv in _entries)
            {
                if (string.Equals(typeName, kv.Key.FullName, StringComparison.Ordinal) ||
                    string.Equals(typeName, kv.Key.Name, StringComparison.Ordinal))
                {
                    instance = kv.Value;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Resolves a required service by full or simple type name, throwing if absent.</summary>
    public object Get(string typeName)
        => TryGet(typeName, out var instance) && instance is not null
            ? instance
            : throw new InvalidOperationException($"Service '{typeName}' is not registered.");

    public bool IsRegistered<T>() where T : class
        => TryGet<T>(out _);

    public bool IsRegistered<T>(T instance) where T : class
        => instance is not null && TryGet<T>(out var registered) && ReferenceEquals(registered, instance);

    /// <summary>Removes the registration under <typeparamref name="T"/> without disposing it.</summary>
    public bool Clear<T>() where T : class
    {
        lock (_sync)
            return _entries.Remove(typeof(T));
    }

    /// <summary>Removes all registrations without disposing them.</summary>
    public void ClearAll()
    {
        lock (_sync)
            _entries.Clear();
    }
}

/// <summary>
/// Engine-wide default facade over <see cref="ServiceContainer"/>.
/// </summary>
public static class Container
{
    public static ServiceContainer Default { get; } = new();

    public static int Count => Default.Count;
    public static void Register<T>(T instance) where T : class => Default.Register(instance);
    public static bool TryGet<T>(out T? instance) where T : class => Default.TryGet(out instance);
    public static T? Get<T>() where T : class => Default.Get<T>();
    public static T GetRequired<T>() where T : class => Default.GetRequired<T>();
    public static bool TryGet(string typeName, out object? instance) => Default.TryGet(typeName, out instance);
    public static object Get(string typeName) => Default.Get(typeName);
    public static bool IsRegistered<T>() where T : class => Default.IsRegistered<T>();
    public static bool IsRegistered<T>(T instance) where T : class => Default.IsRegistered(instance);
    public static bool Clear<T>() where T : class => Default.Clear<T>();
    public static void ClearAll() => Default.ClearAll();
}
