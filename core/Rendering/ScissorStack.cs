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

using Raylib_cs;

namespace LunarRay.Core.Rendering;

/// <summary>
/// Axis-aligned integer pixel clip rectangle in active render-target coordinates.
/// </summary>
public readonly record struct ScissorRect(int X, int Y, int Width, int Height)
{
    public static readonly ScissorRect Empty = new(0, 0, 0, 0);

    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static ScissorRect Intersect(ScissorRect a, ScissorRect b)
    {
        int x1 = Math.Max(a.X, b.X);
        int y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + Math.Max(0, a.Width), b.X + Math.Max(0, b.Width));
        int y2 = Math.Min(a.Y + Math.Max(0, a.Height), b.Y + Math.Max(0, b.Height));
        int w = x2 - x1;
        int h = y2 - y1;
        return (w <= 0 || h <= 0) ? Empty : new ScissorRect(x1, y1, w, h);
    }
}

/// <summary>
/// Low-level GPU scissor state sink (Raylib by default; mockable for unit tests to verify batch-flush elision).
/// </summary>
public interface IScissorGpuSink
{
    void BeginScissorMode(int x, int y, int width, int height);
    void EndScissorMode();
}

public sealed class RaylibScissorGpuSink : IScissorGpuSink
{
    public static RaylibScissorGpuSink Instance { get; } = new();
    private RaylibScissorGpuSink() { }

    public void BeginScissorMode(int x, int y, int width, int height)
    {
        if (!Raylib.IsWindowReady()) return;
        Raylib.BeginScissorMode(x, y, Math.Max(0, width), Math.Max(0, height));
    }

    public void EndScissorMode()
    {
        if (!Raylib.IsWindowReady()) return;
        Raylib.EndScissorMode();
    }
}

/// <summary>
/// Engine-level, render-target-aware hierarchical scissor stack for 2D UI, sub-viewports, and future
/// <c>RenderTexture2D</c> diegetic 3D screens.
///
/// Key guarantees:
/// - Automatically intersects nested clip rectangles and clamps against the active render-target viewport.
/// - Deduplicates GPU state transitions (no redundant <c>EndScissorMode</c> before <c>BeginScissorMode</c>,
///   zero GPU batch flushes when an incoming clip equals the active clip or covers the entire viewport).
/// - Zero-leak empty clips: empty intersections activate a zero-area <c>(0, 0, 0, 0)</c> scissor (never
///   disabling scissoring!) and return <c>false</c> so callers can skip drawing occluded subtrees.
/// - <see cref="Reset"/> guarantees clean teardown at end-of-frame or on render-target switch.
/// </summary>
public sealed class ScissorStack
{
    private readonly IScissorGpuSink _sink;
    private readonly List<ScissorRect> _stack = new(16);

    private int _viewportWidth;
    private int _viewportHeight;
    private bool _hasExplicitViewport;

    private bool _gpuScissorActive;
    private ScissorRect _activeGpuRect;

    public int Depth => _stack.Count;
    public bool IsGpuScissorActive => _gpuScissorActive;
    public ScissorRect ActiveGpuRect => _activeGpuRect;
    public ScissorRect CurrentRect => _stack.Count > 0 ? _stack[^1] : GetViewportRect();

    public ScissorStack(IScissorGpuSink? sink = null)
    {
        _sink = sink ?? RaylibScissorGpuSink.Instance;
    }

    /// <summary>
    /// Sets the active render-target viewport bounds (main screen or an active <c>RenderTexture2D</c>).
    /// Resets any leftover scissor state when switching targets.
    /// </summary>
    public void SetViewport(int width, int height)
    {
        int w = Math.Max(0, width);
        int h = Math.Max(0, height);
        bool changed = !_hasExplicitViewport || _viewportWidth != w || _viewportHeight != h;
        _viewportWidth = w;
        _viewportHeight = h;
        _hasExplicitViewport = true;
        if (changed && (_stack.Count > 0 || _gpuScissorActive))
            Reset();
    }

    public void ClearExplicitViewport()
    {
        _hasExplicitViewport = false;
        Reset();
    }

    public ScissorRect GetViewportRect()
    {
        if (_hasExplicitViewport)
            return new ScissorRect(0, 0, _viewportWidth, _viewportHeight);

        if (Raylib.IsWindowReady())
            return new ScissorRect(0, 0, Raylib.GetRenderWidth(), Raylib.GetRenderHeight());

        return new ScissorRect(0, 0, 1280, 720);
    }

    /// <summary>
    /// Pushes a nested clip rectangle intersected with the current top of stack (or viewport).
    /// Returns <c>true</c> if the resulting clip region has non-zero area, or <c>false</c> if completely occluded.
    /// Callers must always pair <see cref="Push"/> with <see cref="Pop"/> to keep stack depth balanced.
    /// </summary>
    public bool Push(int x, int y, int width, int height)
    {
        var requested = (width <= 0 || height <= 0)
            ? ScissorRect.Empty
            : new ScissorRect(x, y, width, height);

        var parent = _stack.Count > 0 ? _stack[^1] : GetViewportRect();
        var effective = ScissorRect.Intersect(parent, requested);

        _stack.Add(effective);
        ApplyGpuState(effective);
        return !effective.IsEmpty;
    }

    /// <summary>
    /// Pops the top clip rectangle and restores the parent clip (or disables GPU scissoring when empty).
    /// </summary>
    public void Pop()
    {
        if (_stack.Count == 0)
            return;

        _stack.RemoveAt(_stack.Count - 1);
        if (_stack.Count == 0)
        {
            DisableGpuScissor();
        }
        else
        {
            ApplyGpuState(_stack[^1]);
        }
    }

    /// <summary>
    /// Clears all pushed clip rectangles and disables GPU scissor mode cleanly.
    /// </summary>
    public void Reset()
    {
        _stack.Clear();
        DisableGpuScissor();
    }

    private void ApplyGpuState(ScissorRect target)
    {
        var viewport = GetViewportRect();

        // Full-viewport clip needs no GPU scissor at all — avoid a pointless rlgl batch flush!
        if (!target.IsEmpty && target == viewport)
        {
            DisableGpuScissor();
            return;
        }

        var gpuTarget = target.IsEmpty ? ScissorRect.Empty : target;
        if (_gpuScissorActive && _activeGpuRect == gpuTarget)
            return;

        // Direct transition from previous rect to new rect (single BeginScissorMode, never End+Begin)
        _sink.BeginScissorMode(gpuTarget.X, gpuTarget.Y, gpuTarget.Width, gpuTarget.Height);
        _gpuScissorActive = true;
        _activeGpuRect = gpuTarget;
    }

    private void DisableGpuScissor()
    {
        if (!_gpuScissorActive)
            return;

        _sink.EndScissorMode();
        _gpuScissorActive = false;
        _activeGpuRect = default;
    }
}
