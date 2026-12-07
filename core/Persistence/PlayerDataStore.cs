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

using LunarRay.Core.IO;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Persistence;

/// <summary>
/// Generic, schema-free, namespaced per-actor data store (players, NPCs, factions).
/// Backed by immutable <see cref="IOValue"/> trees so Lua gameplay modules (Inventory, Equipment,
/// Stats, Hotbar, Quests, Blueprints) can persist arbitrary structured data without coupling
/// the C# engine to any game-specific schema.
/// </summary>
public sealed class PlayerDataStore
{
    private static readonly Logger _logger = new("PlayerData");

    private readonly object _sync = new();
    private readonly Dictionary<string, Dictionary<string, IOValue>> _actors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<string, string, IOValue, IOValue>> _listeners = [];

    public int ActorCount
    {
        get { lock (_sync) return _actors.Count; }
    }

    public IOValue GetSection(string actorId, string section)
    {
        if (string.IsNullOrWhiteSpace(actorId) || string.IsNullOrWhiteSpace(section))
            return IOValue.Nil;

        lock (_sync)
        {
            if (_actors.TryGetValue(actorId.Trim(), out var sections) &&
                sections.TryGetValue(section.Trim(), out var value))
            {
                return value;
            }
            return IOValue.Nil;
        }
    }

    public IReadOnlyDictionary<string, IOValue> GetAllSections(string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId))
            return new Dictionary<string, IOValue>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            if (_actors.TryGetValue(actorId.Trim(), out var sections))
                return new Dictionary<string, IOValue>(sections, StringComparer.OrdinalIgnoreCase);
            return new Dictionary<string, IOValue>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool Has(string actorId, string? section = null)
    {
        if (string.IsNullOrWhiteSpace(actorId))
            return false;

        lock (_sync)
        {
            if (!_actors.TryGetValue(actorId.Trim(), out var sections))
                return false;
            if (string.IsNullOrWhiteSpace(section))
                return sections.Count > 0;
            return sections.ContainsKey(section.Trim());
        }
    }

    public bool SetSection(string actorId, string section, IOValue value)
    {
        if (string.IsNullOrWhiteSpace(actorId) || string.IsNullOrWhiteSpace(section))
            return false;

        string actorKey = actorId.Trim();
        string sectionKey = section.Trim();
        IOValue oldValue;

        lock (_sync)
        {
            if (!_actors.TryGetValue(actorKey, out var sections))
            {
                if (value.Kind == IOValueKind.Nil)
                    return false;
                sections = new Dictionary<string, IOValue>(StringComparer.OrdinalIgnoreCase);
                _actors[actorKey] = sections;
            }

            sections.TryGetValue(sectionKey, out oldValue!);
            oldValue ??= IOValue.Nil;

            if (value.Kind == IOValueKind.Nil)
            {
                sections.Remove(sectionKey);
                if (sections.Count == 0)
                    _actors.Remove(actorKey);
            }
            else
            {
                sections[sectionKey] = value;
            }
        }

        if (!oldValue.Equals(value))
            NotifyChanged(actorKey, sectionKey, value, oldValue);

        return true;
    }

    /// <summary>Atomically transfer a finite positive resource balance. Both writes precede notifications.</summary>
    public bool Transfer(string fromActor, string toActor, string section, string resource, double amount)
    {
        if (string.IsNullOrWhiteSpace(fromActor) || string.IsNullOrWhiteSpace(toActor)
            || string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(resource)
            || !double.IsFinite(amount) || amount <= 0) return false;
        string source = fromActor.Trim(), target = toActor.Trim(), name = section.Trim();
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return false;
        IOValue oldSource, oldTarget, newSource, newTarget;
        var key = IOTableKey.FromString(resource);
        lock (_sync)
        {
            oldSource = GetSection(source, name); oldTarget = GetSection(target, name);
            if (oldSource.Kind != IOValueKind.Table || oldTarget.Kind is not (IOValueKind.Table or IOValueKind.Nil)) return false;
            var debit = new Dictionary<IOTableKey, IOValue>(oldSource.TableEntries!);
            var credit = oldTarget.Kind == IOValueKind.Table
                ? new Dictionary<IOTableKey, IOValue>(oldTarget.TableEntries!) : new();
            if (!debit.TryGetValue(key, out var balance) || balance.Kind != IOValueKind.Number
                || !double.IsFinite(balance.NumberValue) || balance.NumberValue < amount) return false;
            double targetBalance = 0;
            if (credit.TryGetValue(key, out var existing))
            {
                if (existing.Kind != IOValueKind.Number || !double.IsFinite(existing.NumberValue) || existing.NumberValue < 0) return false;
                targetBalance = existing.NumberValue;
            }
            if (!double.IsFinite(targetBalance + amount) || balance.NumberValue - amount >= balance.NumberValue
                || targetBalance + amount <= targetBalance) return false;
            if (balance.NumberValue - (balance.NumberValue - amount) != amount
                || (targetBalance + amount) - targetBalance != amount) return false;
            debit[key] = IOValue.FromNumber(balance.NumberValue - amount);
            credit[key] = IOValue.FromNumber(targetBalance + amount);
            newSource = IOValue.FromTable(debit); newTarget = IOValue.FromTable(credit);
            _actors[source][name] = newSource;
            if (!_actors.TryGetValue(target, out var targetSections)) _actors[target] = targetSections = new(StringComparer.OrdinalIgnoreCase);
            targetSections[name] = newTarget;
        }
        NotifyChanged(source, name, newSource, oldSource);
        NotifyChanged(target, name, newTarget, oldTarget);
        return true;
    }

    /// <summary>
    /// Shallow-merges table entries from <paramref name="patch"/> into the existing section table
    /// (creating a new table if the section did not exist or was not a table).
    /// Nil entries in the patch are omitted (deleting keys via SetSection or explicit Delete).
    /// </summary>
    public IOValue PatchSection(string actorId, string section, IOValue patch)
    {
        if (string.IsNullOrWhiteSpace(actorId) || string.IsNullOrWhiteSpace(section))
            return IOValue.Nil;
        if (patch.Kind != IOValueKind.Table)
            throw new ArgumentException("PatchSection requires a table IOValue.", nameof(patch));

        string actorKey = actorId.Trim();
        string sectionKey = section.Trim();
        IOValue oldValue;
        IOValue merged;

        lock (_sync)
        {
            if (!_actors.TryGetValue(actorKey, out var sections))
            {
                sections = new Dictionary<string, IOValue>(StringComparer.OrdinalIgnoreCase);
                _actors[actorKey] = sections;
            }

            sections.TryGetValue(sectionKey, out oldValue!);
            oldValue ??= IOValue.Nil;

            var dict = new Dictionary<IOTableKey, IOValue>();
            if (oldValue.Kind == IOValueKind.Table && oldValue.TableEntries is not null)
            {
                foreach (var kv in oldValue.TableEntries)
                    dict[kv.Key] = kv.Value;
            }

            if (patch.TableEntries is not null)
            {
                foreach (var kv in patch.TableEntries)
                {
                    if (kv.Value.Kind == IOValueKind.Nil)
                        dict.Remove(kv.Key);
                    else
                        dict[kv.Key] = kv.Value;
                }
            }

            merged = IOValue.FromTable(dict);
            sections[sectionKey] = merged;
        }

        if (!oldValue.Equals(merged))
            NotifyChanged(actorKey, sectionKey, merged, oldValue);

        return merged;
    }

    public bool Delete(string actorId, string? section = null)
    {
        if (string.IsNullOrWhiteSpace(actorId))
            return false;

        string actorKey = actorId.Trim();
        if (!string.IsNullOrWhiteSpace(section))
        {
            string sectionKey = section.Trim();
            IOValue? removed = null;
            lock (_sync)
            {
                if (_actors.TryGetValue(actorKey, out var sections) && sections.Remove(sectionKey, out var prev))
                {
                    removed = prev;
                    if (sections.Count == 0)
                        _actors.Remove(actorKey);
                }
            }
            if (removed is not null)
            {
                NotifyChanged(actorKey, sectionKey, IOValue.Nil, removed);
                return true;
            }
            return false;
        }

        List<(string Section, IOValue Value)>? removedSections = null;
        lock (_sync)
        {
            if (_actors.Remove(actorKey, out var sections))
            {
                removedSections = sections.Select(static kv => (kv.Key, kv.Value)).ToList();
            }
        }

        if (removedSections is null)
            return false;

        foreach (var (sec, val) in removedSections)
            NotifyChanged(actorKey, sec, IOValue.Nil, val);
        return true;
    }

    public IReadOnlyList<string> ListActors()
    {
        lock (_sync)
            return _actors.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<string> ListSections(string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId))
            return [];

        lock (_sync)
        {
            if (!_actors.TryGetValue(actorId.Trim(), out var sections))
                return [];
            return sections.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public IDisposable OnChanged(Action<string, string, IOValue, IOValue> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_sync)
            _listeners.Add(listener);

        return new Unsub(() =>
        {
            lock (_sync)
                _listeners.Remove(listener);
        });
    }

    public void ClearAll()
    {
        lock (_sync)
            _actors.Clear();
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IOValue>> ExportAll()
    {
        lock (_sync)
        {
            var snapshot = new Dictionary<string, IReadOnlyDictionary<string, IOValue>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _actors)
                snapshot[kv.Key] = new Dictionary<string, IOValue>(kv.Value, StringComparer.OrdinalIgnoreCase);
            return snapshot;
        }
    }

    public void RestoreActor(string actorId, IReadOnlyDictionary<string, IOValue> sections)
    {
        if (string.IsNullOrWhiteSpace(actorId) || sections is null)
            return;

        string actorKey = actorId.Trim();
        lock (_sync)
        {
            var copy = new Dictionary<string, IOValue>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in sections)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value.Kind != IOValueKind.Nil)
                    copy[kv.Key.Trim()] = kv.Value;
            }

            if (copy.Count > 0)
                _actors[actorKey] = copy;
            else
                _actors.Remove(actorKey);
        }
    }

    [LuaBindingGroup("Player data")]
    [LuaBinding("PlayerData.Get", "actorId:string;section?:string|nil", "any", "get.")]
    [LuaBinding("PlayerData.Set", "actorId:string;section:string;value:any", "boolean", "set.")]
    [LuaBinding("PlayerData.Patch", "actorId:string;section:string;patchVal:any", "any", "patch.")]
    [LuaBinding("PlayerData.Delete", "actorId:string;section?:string|nil", "boolean", "delete.")]
    [LuaBinding("PlayerData.Has", "actorId:string;section?:string|nil", "boolean", "has.")]
    [LuaBinding("PlayerData.ListActors", "", "string[]", "list actors.")]
    [LuaBinding("PlayerData.ListSections", "actorId:string", "string[]", "list sections.")]
    [LuaBinding("PlayerData.OnChanged", "fn:function", "function", "on changed.")]
    [LuaBinding("PlayerData.Transfer", "fromActor:string;toActor:string;section:string;resource:string;amount:number", "boolean", "Atomically transfer a positive resource balance; notify after both writes.")]
    [LuaBinding("PlayerData.NormalizeActorId", "actorId:string", "string", "Canonical actor key for shared policy guards.")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);
        var script = lua.Global.Script;
        lua.RegisterFunction("PlayerData.NormalizeActorId", new Func<string, string>(id => (id ?? "").Trim().ToUpperInvariant()));
        lua.RegisterFunction("PlayerData.Transfer", new Func<string, string, string, string, double, bool>(Transfer));

        lua.RegisterFunction("PlayerData.Get", new Func<string, string?, DynValue>((actorId, section) =>
        {
            if (string.IsNullOrWhiteSpace(section))
            {
                var all = GetAllSections(actorId);
                var tbl = lua.CreateTable();
                foreach (var kv in all)
                    tbl[kv.Key] = kv.Value.ToDynValue(script);
                return DynValue.NewTable(tbl);
            }
            return GetSection(actorId, section).ToDynValue(script);
        }));

        lua.RegisterFunction("PlayerData.Set", new Func<string, string, DynValue, bool>((actorId, section, value) =>
            SetSection(actorId, section, IOValue.FromDynValue(value))));

        lua.RegisterFunction("PlayerData.Patch", new Func<string, string, DynValue, DynValue>((actorId, section, patchVal) =>
        {
            var ioPatch = IOValue.FromDynValue(patchVal);
            if (ioPatch.Kind != IOValueKind.Table)
                throw new ScriptRuntimeException("PlayerData.Patch expects a table.");
            return PatchSection(actorId, section, ioPatch).ToDynValue(script);
        }));

        lua.RegisterFunction("PlayerData.Delete", new Func<string, string?, bool>(Delete));
        lua.RegisterFunction("PlayerData.Has", new Func<string, string?, bool>(Has));

        lua.RegisterFunction("PlayerData.ListActors", new Func<DynValue>(() =>
        {
            var actors = ListActors();
            var tbl = lua.CreateTable();
            for (int i = 0; i < actors.Count; i++)
                tbl[i + 1] = actors[i];
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("PlayerData.ListSections", new Func<string, DynValue>(actorId =>
        {
            var sections = ListSections(actorId);
            var tbl = lua.CreateTable();
            for (int i = 0; i < sections.Count; i++)
                tbl[i + 1] = sections[i];
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("PlayerData.OnChanged", new Func<DynValue, DynValue>(fn =>
        {
            if (fn is null || fn.Type != DataType.Function)
                throw new ScriptRuntimeException("PlayerData.OnChanged expects a function(actorId, section, newValue, oldValue).");
            var closure = fn.Function;
            var sub = OnChanged((actor, sec, cur, prev) =>
            {
                try
                {
                    closure.Call(actor, sec, cur.ToDynValue(script), prev.ToDynValue(script));
                }
                catch (Exception ex)
                {
                    _logger.LogError($"PlayerData.OnChanged callback failed for '{actor}.{sec}': {ex.Message}");
                }
            });
            return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
        }));
    }

    private void NotifyChanged(string actorId, string section, IOValue newValue, IOValue oldValue)
    {
        Action<string, string, IOValue, IOValue>[] snapshot;
        lock (_sync)
        {
            if (_listeners.Count == 0)
                return;
            snapshot = _listeners.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i](actorId, section, newValue, oldValue);
            }
            catch (Exception ex)
            {
                _logger.LogError($"PlayerData listener error: {ex.Message}");
            }
        }
    }

    private sealed class Unsub : IDisposable
    {
        private Action? _release;
        public Unsub(Action release) => _release = release;
        public void Dispose() { var r = _release; _release = null; r?.Invoke(); }
    }
}
