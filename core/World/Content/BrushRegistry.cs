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

using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.World.Content;

/// <summary>
/// Resolved voxel material brush specification ("block[+resource][+cover][+effect]").
/// </summary>
public sealed record BrushSpec(
    int SlotId,
    string Label,
    string BlockId,
    string? ResourceId = null,
    string? CoverId = null,
    string? EffectId = null);

/// <summary>
/// Unlimited dynamic brush palette and parser backed by WorldContentRegistry and engine.toml [brushes].
/// Quick slots 1..8 simply view the first 8 entries while models, Lua scripts, and future pickers
/// can address arbitrarily many brushes.
/// </summary>
public sealed class BrushRegistry
{
    public const int QuickSlotCount = 8;

    private readonly WorldContentRegistry? _contentRegistry;
    private readonly List<BrushSpec> _ordered = [];
    private readonly Dictionary<string, BrushSpec> _byLabel = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _ordered.Count;
    internal long Revision { get; private set; }
    public IReadOnlyList<BrushSpec> All => _ordered;

    public BrushRegistry(WorldContentRegistry? contentRegistry = null)
    {
        _contentRegistry = contentRegistry;
    }

    public static BrushRegistry FromSettings(EngineSettings settings, WorldContentRegistry? contentRegistry = null)
    {
        var registry = new BrushRegistry(contentRegistry);
        registry.LoadFromSettings(settings);
        return registry;
    }

    public void LoadFromSettings(EngineSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _ordered.Clear();
        _byLabel.Clear();
        _aliases.Clear();
        Revision++;

        foreach (var kv in settings.EffectiveBrushAliases)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                _aliases[kv.Key.Trim()] = kv.Value.Trim();
        }

        var list = settings.EffectiveBrushes;
        for (int i = 0; i < list.Count; i++)
        {
            var raw = list[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            Register(raw);
        }

        if (_ordered.Count == 0)
        {
            foreach (var fallback in EngineSettings.DefaultBrushes)
                Register(fallback);
        }
    }

    public BrushSpec Register(string labelOrSpec, string? explicitSpec = null)
    {
        if (string.IsNullOrWhiteSpace(labelOrSpec))
            throw new ArgumentException("Brush label or spec cannot be empty.", nameof(labelOrSpec));

        string label = labelOrSpec.Trim();
        string specText;
        if (!string.IsNullOrWhiteSpace(explicitSpec))
        {
            specText = explicitSpec.Trim();
            _aliases[label] = specText;
        }
        else if (_aliases.TryGetValue(label, out var aliasTarget))
        {
            specText = aliasTarget;
        }
        else
        {
            specText = label;
        }

        if (_byLabel.TryGetValue(label, out var existing) && string.IsNullOrWhiteSpace(explicitSpec))
            return existing;

        var parsed = ParseSpec(specText, slotId: _ordered.Count + 1, overrideLabel: label);
        Revision++;
        if (_byLabel.TryGetValue(label, out var prev))
        {
            int idx = _ordered.FindIndex(b => string.Equals(b.Label, prev.Label, StringComparison.OrdinalIgnoreCase));
            var updated = parsed with { SlotId = prev.SlotId };
            if (idx >= 0) _ordered[idx] = updated;
            _byLabel[label] = updated;
            return updated;
        }

        _ordered.Add(parsed);
        _byLabel[label] = parsed;
        return parsed;
    }

    public BrushSpec Resolve(string rawSpec)
    {
        if (string.IsNullOrWhiteSpace(rawSpec))
            return new BrushSpec(0, "stone", "stone");

        string trimmed = rawSpec.Trim();
        if (_byLabel.TryGetValue(trimmed, out var registered))
            return registered;

        if (_aliases.TryGetValue(trimmed, out var aliasTarget))
            return ParseSpec(aliasTarget, slotId: 0, overrideLabel: trimmed);

        return ParseSpec(trimmed, slotId: 0, overrideLabel: trimmed);
    }

    internal bool IsFluidBlock(string blockId)
        => _contentRegistry?.TryGetBlock(blockId, out var block) == true
            ? block.IsFluid
            : blockId.Equals("water", StringComparison.OrdinalIgnoreCase)
                || blockId.Equals("lava", StringComparison.OrdinalIgnoreCase);

    public BrushSpec GetByIndex(int zeroBasedIndex)
    {
        if (_ordered.Count == 0)
            return Resolve("stone");
        int clamped = Math.Clamp(zeroBasedIndex, 0, _ordered.Count - 1);
        return _ordered[clamped];
    }

    public BrushSpec? TryGetBySlot(int oneBasedSlot)
    {
        int idx = oneBasedSlot - 1;
        return idx >= 0 && idx < _ordered.Count ? _ordered[idx] : null;
    }

    public IReadOnlyList<BrushSpec> GetQuickSlots()
    {
        int take = Math.Min(QuickSlotCount, _ordered.Count);
        var result = new BrushSpec[take];
        for (int i = 0; i < take; i++)
            result[i] = _ordered[i];
        return result;
    }

    [LuaBindingGroup("Brushes")]
    [LuaBinding("Brushes.Count", "", "integer", "count.")]
    [LuaBinding("Brushes.GetRevision", "", "integer", "Returns a revision that changes when the palette changes.")]
    [LuaBinding("Brushes.GetAll", "", "table[]", "get all.")]
    [LuaBinding("Brushes.GetQuickSlots", "", "table[]", "get quick slots.")]
    [LuaBinding("Brushes.Resolve", "spec:string", "table", "resolve.")]
    [LuaBinding("Brushes.Register", "label:string;explicitSpec?:string|nil", "any", "register.")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);

        DynValue ToLuaTable(LuaState state, BrushSpec spec)
        {
            var t = state.CreateTable();
            t["slot"] = spec.SlotId;
            t["label"] = spec.Label;
            t["block"] = spec.BlockId;
            if (!string.IsNullOrWhiteSpace(spec.ResourceId)) t["resource"] = spec.ResourceId;
            if (!string.IsNullOrWhiteSpace(spec.CoverId)) t["cover"] = spec.CoverId;
            if (!string.IsNullOrWhiteSpace(spec.EffectId)) t["effect"] = spec.EffectId;
            if (_contentRegistry?.TryGetBlock(spec.BlockId, out var block) == true)
            {
                if (spec.ResourceId is null && spec.CoverId is null && spec.EffectId is null
                    && string.Equals(spec.Label, spec.BlockId, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(block.Name))
                    t["name"] = block.Name;
                if (block.ResolveBaseTexture(OctreeFace.Top) is { Length: > 0 } icon)
                    t["icon"] = icon;

                // Preserve the base texture for existing scripts. Draw transparent layers in terrain order.
                var overlays = state.CreateTable();
                int count = 0;
                if (_contentRegistry.TryGetResource(spec.ResourceId, out var resource)
                    && resource.ResolveOverlayTexture(OctreeFace.Top) is { Length: > 0 } ore)
                    overlays[++count] = ore;
                if (_contentRegistry.TryGetCover(spec.CoverId, out var cover)
                    && cover.ResolveOverlayTexture(OctreeFace.Top) is { Length: > 0 } surface)
                    overlays[++count] = surface;
                if (_contentRegistry.TryGetEffect(spec.EffectId, out var effect)
                    && effect.ResolveOverlayTexture(OctreeFace.Top) is { Length: > 0 } fx)
                    overlays[++count] = fx;
                if (count > 0) t["iconOverlays"] = overlays;
            }
            return DynValue.NewTable(t);
        }

        lua.RegisterFunction("Brushes.Count", new Func<int>(() => Count));
        lua.RegisterFunction("Brushes.GetRevision", new Func<long>(() => Revision));

        lua.RegisterFunction("Brushes.GetAll", new Func<DynValue>(() =>
        {
            var tbl = lua.CreateTable();
            for (int i = 0; i < _ordered.Count; i++)
                tbl[i + 1] = ToLuaTable(lua, _ordered[i]);
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("Brushes.GetQuickSlots", new Func<DynValue>(() =>
        {
            var quick = GetQuickSlots();
            var tbl = lua.CreateTable();
            for (int i = 0; i < quick.Count; i++)
                tbl[i + 1] = ToLuaTable(lua, quick[i]);
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("Brushes.Resolve", new Func<string, DynValue>(spec =>
            ToLuaTable(lua, Resolve(spec))));

        lua.RegisterFunction("Brushes.Register", new Func<string, string?, DynValue>((label, explicitSpec) =>
        {
            try
            {
                return ToLuaTable(lua, Register(label, explicitSpec));
            }
            catch (Exception ex)
            {
                throw new ScriptRuntimeException(ex.Message);
            }
        }));
    }

    private BrushSpec ParseSpec(string specText, int slotId, string overrideLabel)
    {
        var tokens = specText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return new BrushSpec(slotId, overrideLabel, "stone");

        string? blockId = null;
        string? resourceId = null;
        string? coverId = null;
        string? effectId = null;

        for (int i = 0; i < tokens.Length; i++)
        {
            string tok = tokens[i];
            if (i == 0 && (_contentRegistry is null || _contentRegistry.TryGetBlock(tok, out _)))
            {
                blockId = tok;
                continue;
            }

            if (_contentRegistry is not null)
            {
                if (resourceId is null && _contentRegistry.TryGetResource(tok, out _)) { resourceId = tok; continue; }
                if (coverId is null && _contentRegistry.TryGetCover(tok, out _)) { coverId = tok; continue; }
                if (effectId is null && _contentRegistry.TryGetEffect(tok, out _)) { effectId = tok; continue; }
                if (blockId is null && _contentRegistry.TryGetBlock(tok, out _)) { blockId = tok; continue; }
            }

            // Fallback heuristic classification when content registry is omitted or partial
            string lower = tok.ToLowerInvariant();
            if (coverId is null && (lower is "grass" or "dry_grass" or "snow")) { coverId = tok; continue; }
            if (resourceId is null && (lower is "copper" or "iron" or "gold" or "coal" or "diamond" or "branches")) { resourceId = tok; continue; }
            if (effectId is null && (lower is "crack" or "wet")) { effectId = tok; continue; }

            // Fallback: first unknown token is the block ID; subsequent unknown token is treated as cover/resource hint
            if (blockId is null)
                blockId = tok;
            else if (coverId is null)
                coverId = tok;
            else if (resourceId is null)
                resourceId = tok;
            else if (effectId is null)
                effectId = tok;
        }

        return new BrushSpec(slotId, overrideLabel, blockId ?? "stone", resourceId, coverId, effectId);
    }
}
