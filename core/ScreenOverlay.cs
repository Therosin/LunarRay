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
using System.IO;
using System.Numerics;
using System.Text;
using LunarRay.Core.Rendering;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core;

public readonly record struct ScreenUiInputSnapshot(
    float MouseX,
    float MouseY,
    bool Down,
    bool Pressed,
    bool Released,
    float Wheel,
    IReadOnlyList<string> Keys,
    string Text);

/// <summary>Result of one LunarUI input pass.</summary>
public readonly record struct ScreenUiInputResult(
    bool DismissHandled,
    bool DismissReserved,
    bool ConsumedPointer,
    bool PointerPressConsumed,
    bool ConsumedKeyboard,
    bool ConsumedTextInput,
    bool ConsumedWheel = false)
{
    public static ScreenUiInputResult None => new(false, false, false, false, false, false, false);
}

/// <summary>
/// Abstraction over Raylib 2D screen drawing and UI input polling so <see cref="ScreenOverlay"/>
/// and <c>lib.LunarUI</c> can run live on GPU and be verified headlessly in unit tests.
/// </summary>
public interface IScreenDrawBackend
{
    int GetWidth();
    int GetHeight();
    void DrawRect(float x, float y, float width, float height, Color color);
    void DrawRectLines(float x, float y, float width, float height, float thickness, Color color);
    void DrawLine(float x1, float y1, float x2, float y2, float thickness, Color color);
    void DrawCircle(float cx, float cy, float radius, Color color);
    void DrawCircleLines(float cx, float cy, float radius, Color color);
    void DrawText(string text, int x, int y, int fontSize, Color color);
    int MeasureText(string text, int fontSize);
    void DrawTexture(string textureSpec, float x, float y, float width, float height, Color tint) { }
    void BeginScissor(int x, int y, int width, int height);
    void EndScissor();
    bool PushScissor(int x, int y, int width, int height)
    {
        BeginScissor(x, y, width, height);
        return width > 0 && height > 0;
    }
    void PopScissor() => EndScissor();
    void ResetScissors() { }
    void SetScissorViewport(int width, int height) { }
    (float X, float Y, bool Visible) WorldToScreen(Vector3 worldPos, Camera3D camera);
    ScreenUiInputSnapshot PollUiInput(bool pointerEnabled, bool keyboardEnabled);
}

public sealed class RaylibScreenDrawBackend : IScreenDrawBackend
{
    public static RaylibScreenDrawBackend Instance { get; } = new();

    private static readonly (KeyboardKey Key, string Name, bool AllowRepeat)[] UiKeys =
    [
        (KeyboardKey.Left, "Left", true),
        (KeyboardKey.Right, "Right", true),
        (KeyboardKey.Up, "Up", true),
        (KeyboardKey.Down, "Down", true),
        (KeyboardKey.Home, "Home", false),
        (KeyboardKey.End, "End", false),
        (KeyboardKey.Backspace, "Backspace", true),
        (KeyboardKey.Delete, "Delete", true),
        (KeyboardKey.Enter, "Enter", false),
        (KeyboardKey.KpEnter, "Enter", false),
        (KeyboardKey.Escape, "Escape", false),
        (KeyboardKey.Space, "Space", false),
        (KeyboardKey.Tab, "Tab", false),
    ];

    private readonly List<string> _keyScratch = new(8);
    private readonly StringBuilder _textScratch = new(32);
    private readonly ScissorStack _scissors = new();
    private readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.OrdinalIgnoreCase);

    public ScissorStack Scissors => _scissors;

    private RaylibScreenDrawBackend() { }

    public int GetWidth() => Raylib.IsWindowReady() ? Raylib.GetScreenWidth() : 1280;
    public int GetHeight() => Raylib.IsWindowReady() ? Raylib.GetScreenHeight() : 720;

    public void DrawRect(float x, float y, float width, float height, Color color)
    {
        if (!Raylib.IsWindowReady() || width <= 0f || height <= 0f) return;
        Raylib.DrawRectangleRec(new Rectangle(x, y, width, height), color);
    }

    public void DrawRectLines(float x, float y, float width, float height, float thickness, Color color)
    {
        if (!Raylib.IsWindowReady() || width <= 0f || height <= 0f || thickness <= 0f) return;
        Raylib.DrawRectangleLinesEx(new Rectangle(x, y, width, height), thickness, color);
    }

    public void DrawLine(float x1, float y1, float x2, float y2, float thickness, Color color)
    {
        if (!Raylib.IsWindowReady()) return;
        Raylib.DrawLineEx(new Vector2(x1, y1), new Vector2(x2, y2), MathF.Max(1f, thickness), color);
    }

    public void DrawCircle(float cx, float cy, float radius, Color color)
    {
        if (!Raylib.IsWindowReady() || radius <= 0f) return;
        Raylib.DrawCircleV(new Vector2(cx, cy), radius, color);
    }

    public void DrawCircleLines(float cx, float cy, float radius, Color color)
    {
        if (!Raylib.IsWindowReady() || radius <= 0f) return;
        Raylib.DrawCircleLines((int)MathF.Round(cx), (int)MathF.Round(cy), radius, color);
    }

    public void DrawText(string text, int x, int y, int fontSize, Color color)
    {
        if (!Raylib.IsWindowReady() || string.IsNullOrEmpty(text)) return;
        Raylib.DrawText(text, x, y, Math.Max(1, fontSize), color);
    }

    public int MeasureText(string text, int fontSize)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (!Raylib.IsWindowReady()) return text.Length * Math.Max(1, (int)MathF.Round(fontSize * 0.55f));
        return Raylib.MeasureText(text, Math.Max(1, fontSize));
    }

    public void DrawTexture(string textureSpec, float x, float y, float width, float height, Color tint)
    {
        if (!Raylib.IsWindowReady() || string.IsNullOrWhiteSpace(textureSpec) || width <= 0f || height <= 0f)
            return;

        var atlasRef = TextureAtlasRef.Parse(textureSpec);
        if (string.IsNullOrWhiteSpace(atlasRef.FilePath))
            return;

        if (!_textureCache.TryGetValue(atlasRef.FilePath, out var cached))
        {
            cached = LoadUiTexture(atlasRef.FilePath);
            _textureCache[atlasRef.FilePath] = cached;
        }

        if (cached is not Texture2D tex || tex.Id == 0 || tex.Width <= 0 || tex.Height <= 0)
            return;

        Rectangle src;
        if (atlasRef.IsAtlasTile)
        {
            float tileW = (float)tex.Width / atlasRef.Cols;
            float tileH = (float)tex.Height / atlasRef.Rows;
            src = new Rectangle(atlasRef.Col * tileW, atlasRef.Row * tileH, tileW, tileH);
        }
        else
        {
            src = new Rectangle(0f, 0f, tex.Width, tex.Height);
        }

        Raylib.DrawTexturePro(tex, src, new Rectangle(x, y, width, height), Vector2.Zero, 0f, tint);
    }

    private static Texture2D? LoadUiTexture(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        string[] candidates =
        [
            normalized,
            Path.Combine("Assets", normalized),
            Path.Combine(Directory.GetCurrentDirectory(), "Assets", normalized),
            Path.Combine(AppContext.BaseDirectory, "Assets", normalized),
            Path.Combine(Directory.GetCurrentDirectory(), "package", "Assets", normalized),
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            string full = candidates[i];
            if (!File.Exists(full))
                continue;

            var tex = Raylib.LoadTexture(full);
            if (tex.Id != 0)
            {
                Raylib.SetTextureFilter(tex, TextureFilter.Point);
                return tex;
            }
        }

        return null;
    }

    public void BeginScissor(int x, int y, int width, int height)
        => _scissors.Push(x, y, width, height);

    public void EndScissor()
        => _scissors.Pop();

    public bool PushScissor(int x, int y, int width, int height)
        => _scissors.Push(x, y, width, height);

    public void PopScissor()
        => _scissors.Pop();

    public void ResetScissors()
        => _scissors.Reset();

    public void SetScissorViewport(int width, int height)
        => _scissors.SetViewport(width, height);

    public (float X, float Y, bool Visible) WorldToScreen(Vector3 worldPos, Camera3D camera)
    {
        if (!Raylib.IsWindowReady())
            return (0f, 0f, false);

        var forward = Vector3.Normalize(camera.Target - camera.Position);
        bool inFront = Vector3.Dot(worldPos - camera.Position, forward) > 0.05f;
        var projected = Raylib.GetWorldToScreen(worldPos, camera);
        return (projected.X, projected.Y, inFront);
    }

    public ScreenUiInputSnapshot PollUiInput(bool pointerEnabled, bool keyboardEnabled)
    {
        _keyScratch.Clear();
        _textScratch.Clear();

        if (!Raylib.IsWindowReady())
            return new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, Array.Empty<string>(), string.Empty);

        float mx = -99999f;
        float my = -99999f;
        bool down = false;
        bool pressed = false;
        bool released = false;
        const float wheel = 0f; // The input registry supplies wheel movement to the overlay.

        if (pointerEnabled)
        {
            var pos = Raylib.GetMousePosition();
            mx = pos.X;
            my = pos.Y;
            down = Raylib.IsMouseButtonDown(MouseButton.Left);
            pressed = Raylib.IsMouseButtonPressed(MouseButton.Left);
            released = Raylib.IsMouseButtonReleased(MouseButton.Left);
        }

        if (keyboardEnabled)
        {
            bool ctrlDown = Raylib.IsKeyDown(KeyboardKey.LeftControl) || Raylib.IsKeyDown(KeyboardKey.RightControl);
            if (ctrlDown)
            {
                if (Raylib.IsKeyPressed(KeyboardKey.V)) _keyScratch.Add("Ctrl+V");
                if (Raylib.IsKeyPressed(KeyboardKey.C)) _keyScratch.Add("Ctrl+C");
            }

            for (int i = 0; i < UiKeys.Length; i++)
            {
                var (key, name, allowRepeat) = UiKeys[i];
                if (Raylib.IsKeyPressed(key) || (allowRepeat && Raylib.IsKeyPressedRepeat(key)))
                    _keyScratch.Add(name);
            }

            // Drain Raylib Unicode character queue for smooth text typing
            int cp = Raylib.GetCharPressed();
            while (cp > 0)
            {
                if (!ctrlDown && cp >= 32 && cp <= 0x10FFFF)
                    _textScratch.Append(char.ConvertFromUtf32(cp));
                cp = Raylib.GetCharPressed();
            }
        }
        else
        {
            // Keep Raylib's char queue drained so stale keys never burst into an Input when focused later
            while (Raylib.GetCharPressed() > 0) { }
        }

        return new ScreenUiInputSnapshot(
            mx, my, down, pressed, released, wheel,
            _keyScratch.Count > 0 ? _keyScratch.ToArray() : Array.Empty<string>(),
            _textScratch.Length > 0 ? _textScratch.ToString() : string.Empty);
    }
}

/// <summary>
/// Topmost 2D screen overlay layer sitting above the 3D scene graph.
/// Provides raw <c>Screen.Draw.*</c> immediate-mode primitives for debug/custom HUD drawing
/// AND owns the lifecycle, input routing, and rendering of retained <c>lib.LunarUI</c> root panels.
/// </summary>
public sealed class ScreenOverlay
{
    private static readonly Logger _logger = new("ScreenOverlay");

    private sealed class DrawHook
    {
        internal Closure Callback = null!;
        internal bool AfterUI;
        internal int Id;
    }

    /// <summary>Inclusive current-thread managed allocations for one diagnostic render phase.</summary>
    public readonly record struct RenderAllocationSample(string Phase, int HookId, long Bytes);
    private readonly List<RenderAllocationSample> _renderAllocationSamples = new();
    private int _nextDrawHookId;
    /// <summary>Opt-in diagnostic sampling; disabled by default. Samples are replaced each frame.</summary>
    public bool ProfileRenderAllocations { get; set; }
    public IReadOnlyList<RenderAllocationSample> RenderAllocationSamples => _renderAllocationSamples;

    private sealed class DismissCapture
    {
        internal Closure Callback = null!;
        internal DynValue? Owner;
    }

    private readonly IScreenDrawBackend _backend;
    private readonly TokenRegistry _tokenRegistry;
    private readonly List<DrawHook> _drawHooks = new();
    private readonly List<DynValue> _uiRoots = new();
    private readonly List<DismissCapture> _dismissCaptures = new();
    private DrawHook[]? _drawHooksSnapshot;
    private DismissCapture[]? _dismissCapturesSnapshot;
    private readonly LeaseToken _legacyCursorToken;
    private IDisposable? _legacyCursorClaim;
    private IDisposable? _textInputClaim;

    // Reused MoonSharp tables for the per-frame UI bridge. Lua only consumes these
    // synchronously inside the input/render pass, so recycling avoids allocating a
    // fresh table graph (roots/viewport/input/keys/dismiss) on every frame.
    private Table? _viewportTable;
    private Table? _rootsTable;
    private int _rootsTableCount;
    private Table? _keysTable;
    private int _keysTableCount;
    private Table? _dismissTable;
    private Table? _inputTable;

    private LuaState? _lua;
    private Closure? _uiInputFn;
    private Closure? _uiRenderFn;
    private Closure? _uiLayoutFn;
    private Closure? _uiRenderOnlyFn;
    private Closure? _uiSetFocusFn;
    private Closure? _uiCancelPointerFn;
    private bool _uiInitFailed;
    private bool _suppressCharInputThisFrame;
    private Camera3D _lastCamera;
    private bool _hasCamera;
    private bool _lastCursorUnlocked;

    public TokenGate CursorGate { get; } = new("Screen.Cursor");
    public LeaseToken TextInputToken { get; }
    public bool ConsumedPointer { get; private set; }
    public bool ConsumedKeyboard { get; private set; }
    public bool ConsumedTextInput { get; private set; }
    public bool LuaCursorUnlockRequested => CursorGate.IsActive;
    public int RootCount => _uiRoots.Count;

    public ScreenOverlay(IScreenDrawBackend? backend = null, TokenRegistry? tokenRegistry = null)
    {
        _backend = backend ?? RaylibScreenDrawBackend.Instance;
        _tokenRegistry = tokenRegistry ?? Tokens.Default;
        TextInputToken = _tokenRegistry.GetOrCreate("ui_text_input", "Focused LunarUI text input");
        _legacyCursorToken = _tokenRegistry.GetOrCreate("screen_cursor", "Explicit Screen.SetCursorUnlocked lease");
        CursorGate.BindToken(TextInputToken);
        CursorGate.BindToken(_legacyCursorToken);
    }

    [LuaBindingGroup("Screen")]
    [LuaBinding("Screen.Draw.Rect", "x:number;y:number;w:number;h:number;c:any", "void", "rect.")]
    [LuaBinding("Screen.Draw.RectangleRec", "rectDv:any;c:any", "void", "rectangle rec.")]
    [LuaBinding("Screen.Draw.RectLines", "x:number;y:number;w:number;h:number;thick:number;c:any", "void", "rect lines.")]
    [LuaBinding("Screen.Draw.RectangleLinesEx", "rectDv:any;thick:number;c:any", "void", "rectangle lines ex.")]
    [LuaBinding("Screen.Draw.Line", "x1:number;y1:number;x2:number;y2:number;thick:number;c:any", "void", "line.")]
    [LuaBinding("Screen.Draw.Circle", "cx:number;cy:number;r:number;c:any", "void", "circle.")]
    [LuaBinding("Screen.Draw.CircleLines", "cx:number;cy:number;r:number;c:any", "void", "circle lines.")]
    [LuaBinding("Screen.Draw.Text", "text:string;x:number;y:number;size:number;c:any", "void", "text.")]
    [LuaBinding("Screen.Draw.MeasureText", "text:string;size:number", "integer", "measure text.")]
    [LuaBinding("Screen.Draw.Texture", "spec:string;x:number;y:number;w:number;h:number;tint:any", "void", "texture.")]
    [LuaBinding("Screen.Draw.PushScissor", "x:number;y:number;w:number;h:number", "boolean", "push scissor.")]
    [LuaBinding("Screen.Draw.PopScissor", "", "void", "pop scissor.")]
    [LuaBinding("Screen.Draw.BeginScissor", "x:number;y:number;w:number;h:number", "void", "begin scissor.")]
    [LuaBinding("Screen.Draw.BeginScissorMode", "x:number;y:number;w:number;h:number", "void", "begin scissor mode.")]
    [LuaBinding("Screen.Draw.EndScissor", "", "void", "end scissor.")]
    [LuaBinding("Screen.Draw.EndScissorMode", "", "void", "end scissor mode.")]
    [LuaBinding("Screen.GetWidth", "", "integer", "get width.")]
    [LuaBinding("Screen.GetHeight", "", "integer", "get height.")]
    [LuaBinding("Screen.GetSize", "", "integer, integer", "get size.")]
    [LuaBinding("Screen.WorldToScreen", "wx:number;wy:number;wz:number", "number, number, boolean", "world to screen.")]
    [LuaBinding("Screen.OnDraw", "fn:function;afterUI?:boolean|nil", "function", "on draw.")]
    [LuaBinding("Screen.SetCursorUnlocked", "bool:boolean", "void", "set cursor unlocked.")]
    [LuaBinding("Screen.IsCursorUnlocked", "", "boolean", "is cursor unlocked.")]
    [LuaBinding("Screen.IsPointerOverUI", "", "boolean", "is pointer over ui.")]
    [LuaBinding("Screen.IsKeyboardCaptured", "", "boolean", "is keyboard captured.")]
    [LuaBinding("Screen.IsTextInputActive", "", "boolean", "is text input active.")]
    [LuaBinding("Screen.AddRoot", "root:any", "any", "add root.")]
    [LuaBinding("Screen.RemoveRoot", "root:any", "boolean", "remove root.")]
    [LuaBinding("Screen.ClearRoots", "", "void", "clear roots.")]
    [LuaBinding("Screen.ClearFocus", "", "void", "clear focus.")]
    [LuaBinding("Screen.Focus", "element:any", "void", "focus.")]
    [LuaBinding("Screen.RootCount", "", "integer", "root count.")]
    [LuaBinding("Screen.GetClipboard", "", "string", "get clipboard.")]
    [LuaBinding("Screen.SetClipboard", "text:string", "void", "set clipboard.")]
    [LuaBinding("Screen.PushDismissCapture", "fn:function;owner?:table|nil", "function", "push dismiss capture.")]
    public void BindLua(LuaState lua)
    {
        _lua = lua ?? throw new ArgumentNullException(nameof(lua));
        ResetCachedUiTables();
        var script = lua.Global.Script;
        CursorGate.BindLua(lua, "Screen.Cursor", _tokenRegistry);

        // ---- Screen.Draw.* immediate-mode 2D primitives ----
        lua.RegisterFunction("Screen.Draw.Rect", new Action<float, float, float, float, DynValue>((x, y, w, h, c) =>
            _backend.DrawRect(x, y, w, h, ParseColor(c))));

        lua.RegisterFunction("Screen.Draw.RectangleRec", new Action<DynValue, DynValue>((rectDv, c) =>
        {
            if (TryParseRect(rectDv, out float x, out float y, out float w, out float h))
                _backend.DrawRect(x, y, w, h, ParseColor(c));
        }));

        lua.RegisterFunction("Screen.Draw.RectLines", new Action<float, float, float, float, float, DynValue>((x, y, w, h, thick, c) =>
            _backend.DrawRectLines(x, y, w, h, thick, ParseColor(c))));

        lua.RegisterFunction("Screen.Draw.RectangleLinesEx", new Action<DynValue, float, DynValue>((rectDv, thick, c) =>
        {
            if (TryParseRect(rectDv, out float x, out float y, out float w, out float h))
                _backend.DrawRectLines(x, y, w, h, thick, ParseColor(c));
        }));

        lua.RegisterFunction("Screen.Draw.Line", new Action<float, float, float, float, float, DynValue>((x1, y1, x2, y2, thick, c) =>
            _backend.DrawLine(x1, y1, x2, y2, thick, ParseColor(c))));

        lua.RegisterFunction("Screen.Draw.Circle", new Action<float, float, float, DynValue>((cx, cy, r, c) =>
            _backend.DrawCircle(cx, cy, r, ParseColor(c))));

        lua.RegisterFunction("Screen.Draw.CircleLines", new Action<float, float, float, DynValue>((cx, cy, r, c) =>
            _backend.DrawCircleLines(cx, cy, r, ParseColor(c))));

        lua.RegisterFunction("Screen.Draw.Text", new Action<string, float, float, float, DynValue>((text, x, y, size, c) =>
            _backend.DrawText(text ?? string.Empty, (int)MathF.Floor(x), (int)MathF.Floor(y), Math.Max(1, (int)MathF.Floor(size)), ParseColor(c))));

        lua.RegisterFunction("Screen.Draw.MeasureText", new Func<string, float, int>((text, size) =>
            _backend.MeasureText(text ?? string.Empty, Math.Max(1, (int)MathF.Floor(size)))));

        lua.RegisterFunction("Screen.Draw.Texture", new Action<string, float, float, float, float, DynValue>((spec, x, y, w, h, tint) =>
            _backend.DrawTexture(spec ?? string.Empty, x, y, w, h, ParseColor(tint))));

        lua.RegisterFunction("Screen.Draw.PushScissor", new Func<float, float, float, float, bool>((x, y, w, h) =>
            _backend.PushScissor((int)MathF.Floor(x), (int)MathF.Floor(y), (int)MathF.Ceiling(w), (int)MathF.Ceiling(h))));
        lua.RegisterFunction("Screen.Draw.PopScissor", new Action(_backend.PopScissor));

        lua.RegisterFunction("Screen.Draw.BeginScissor", new Action<float, float, float, float>((x, y, w, h) =>
            _backend.PushScissor((int)MathF.Floor(x), (int)MathF.Floor(y), (int)MathF.Ceiling(w), (int)MathF.Ceiling(h))));
        lua.RegisterFunction("Screen.Draw.BeginScissorMode", new Action<float, float, float, float>((x, y, w, h) =>
            _backend.PushScissor((int)MathF.Floor(x), (int)MathF.Floor(y), (int)MathF.Ceiling(w), (int)MathF.Ceiling(h))));

        lua.RegisterFunction("Screen.Draw.EndScissor", new Action(_backend.PopScissor));
        lua.RegisterFunction("Screen.Draw.EndScissorMode", new Action(_backend.PopScissor));

        // ---- Screen.* viewport, camera projection, cursor & draw hook API ----
        lua.RegisterFunction("Screen.GetWidth", new Func<int>(_backend.GetWidth));
        lua.RegisterFunction("Screen.GetHeight", new Func<int>(_backend.GetHeight));
        lua.RegisterFunction("Screen.GetSize", new Func<DynValue>(() =>
            DynValue.NewTuple(DynValue.NewNumber(_backend.GetWidth()), DynValue.NewNumber(_backend.GetHeight()))));

        lua.RegisterFunction("Screen.WorldToScreen", new Func<float, float, float, DynValue>((wx, wy, wz) =>
        {
            if (!_hasCamera)
                return DynValue.NewTuple(DynValue.NewNumber(0), DynValue.NewNumber(0), DynValue.False);
            var (sx, sy, vis) = _backend.WorldToScreen(new Vector3(wx, wy, wz), _lastCamera);
            return DynValue.NewTuple(DynValue.NewNumber(sx), DynValue.NewNumber(sy), DynValue.NewBoolean(vis));
        }));

        lua.RegisterFunction("Screen.OnDraw", new Func<DynValue, bool?, DynValue>((fn, afterUI) =>
        {
            if (fn is null || fn.Type != DataType.Function)
                throw new ScriptRuntimeException("Screen.OnDraw expects a function callback.");

            var hook = new DrawHook { Callback = fn.Function, AfterUI = afterUI ?? false, Id = ++_nextDrawHookId };
            _drawHooks.Add(hook);
            _drawHooksSnapshot = null;
            return DynValue.NewCallback((_, _) =>
            {
                if (_drawHooks.Remove(hook))
                    _drawHooksSnapshot = null;
                return DynValue.Nil;
            });
        }));

        lua.RegisterFunction("Screen.SetCursorUnlocked", new Action<bool>(SetLegacyCursorUnlocked));
        lua.RegisterFunction("Screen.IsCursorUnlocked", new Func<bool>(() => CursorGate.IsActive || _lastCursorUnlocked));
        lua.RegisterFunction("Screen.IsPointerOverUI", new Func<bool>(() => ConsumedPointer));
        lua.RegisterFunction("Screen.IsKeyboardCaptured", new Func<bool>(() => ConsumedKeyboard));
        lua.RegisterFunction("Screen.IsTextInputActive", new Func<bool>(() => ConsumedTextInput));

        // ---- Retained LunarUI root management ----
        lua.RegisterFunction("Screen.AddRoot", new Func<DynValue, DynValue>(root =>
        {
            if (root is null || root.Type != DataType.Table)
                throw new ScriptRuntimeException("Screen.AddRoot expects a LunarUIPanel table.");

            if (!ContainsRoot(root))
                _uiRoots.Add(root);
            return root;
        }));

        lua.RegisterFunction("Screen.RemoveRoot", new Func<DynValue, bool>(root =>
        {
            if (root is null || root.Type != DataType.Table)
                return false;
            return RemoveRoot(root);
        }));

        lua.RegisterFunction("Screen.ClearRoots", new Action(() =>
        {
            _uiRoots.Clear();
            _dismissCaptures.Clear();
            _dismissCapturesSnapshot = null;
            ClearFocus();
        }));

        lua.RegisterFunction("Screen.ClearFocus", new Action(ClearFocus));
        lua.RegisterFunction("Screen.Focus", new Action<DynValue>(Focus));
        lua.RegisterFunction("Screen.RootCount", new Func<int>(() => _uiRoots.Count));
        lua.RegisterFunction("Screen.PushDismissCapture", new Func<DynValue, DynValue?, DynValue>((fn, owner) =>
        {
            if (fn is null || fn.Type != DataType.Function)
                throw new ScriptRuntimeException("Screen.PushDismissCapture expects a function callback.");

            var capture = new DismissCapture
            {
                Callback = fn.Function,
                Owner = owner is not null && !owner.IsNil() ? owner : null,
            };
            if (IsCaptureOwnerActive(capture.Owner))
            {
                _dismissCaptures.Add(capture);
                _dismissCapturesSnapshot = null;
            }
            return DynValue.NewCallback((_, _) =>
            {
                if (_dismissCaptures.Remove(capture))
                    _dismissCapturesSnapshot = null;
                return DynValue.Nil;
            });
        }));
        lua.RegisterFunction("Screen.__TryDismissCaptures", new Func<bool>(TryDismissCaptures));
        lua.RegisterFunction("Screen.__ExpireInactiveDismissCaptures", new Action(ExpireInactiveDismissCaptures));
        lua.RegisterFunction("Screen.__SuppressFrameText", new Func<bool>(() => _suppressCharInputThisFrame));

        lua.RegisterFunction("Screen.GetClipboard", new Func<string>(() =>
            Raylib.IsWindowReady() ? (Raylib.GetClipboardText_() ?? string.Empty) : string.Empty));
        lua.RegisterFunction("Screen.SetClipboard", new Action<string>(text =>
        {
            if (Raylib.IsWindowReady())
                Raylib.SetClipboardText(text ?? string.Empty);
        }));
    }

    /// <summary>Focuses a specific LunarUI element (e.g. Console Input on open), auto-unlocking cursor if it captures text input.</summary>
    public void Focus(DynValue element)
    {
        if (element is null || element.IsNil())
        {
            ClearFocus();
            return;
        }

        if (!EnsureUiContextReady() || _uiSetFocusFn is null)
            return;

        try
        {
            _uiSetFocusFn.Call(element);
            ConsumedKeyboard = true;
            ConsumedTextInput = element.Type == DataType.Table && element.Table.Get("capturesTextInput").CastToBool();
            SyncTextInputToken(ConsumedTextInput);
            // Suppress stray toggle-key character (e.g. '`') on the exact frame an Input is focused
            _suppressCharInputThisFrame = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to focus LunarUI element: {ex.Message}");
        }
    }

    /// <summary>Clears active LunarUI focus (e.g. when re-locking cursor or closing a modal).</summary>
    public void ClearFocus()
    {
        if (_uiSetFocusFn is not null)
        {
            try
            {
                _uiSetFocusFn.Call(DynValue.Nil);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to clear LunarUI focus: {ex.Message}");
            }
        }

        ConsumedKeyboard = false;
        ConsumedTextInput = false;
        SyncTextInputToken(false);
    }

    /// <summary>Cancels any active pointer capture/hover cleanly (e.g. when cursor re-locks mid-drag) without moving coordinates.</summary>
    public void CancelPointer()
    {
        if (_uiCancelPointerFn is not null)
        {
            try
            {
                _uiCancelPointerFn.Call();
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to cancel LunarUI pointer state: {ex.Message}");
            }
        }

        ConsumedPointer = false;
    }

    // Action dispatch can request focus after ProcessInput already ran. That frame's
    // text has been polled; do not carry the focus request into the next poll.
    public void BeginFrame() => _suppressCharInputThisFrame = false;

    /// <summary>
    /// Runs the retained UI input pass at the frame's normal input point, before gameplay
    /// action dispatch. Dismissal is resolved inside the same pass as pointer/text/key
    /// routing, so focus and editing state are current-frame. Returns whether UI consumed
    /// the dismiss intent and whether its chord must be claimed from action dispatch.
    /// </summary>
    public ScreenUiInputResult ProcessInput(bool cursorUnlocked, bool dismissPressed, InputChord? dismissChord,
        bool consoleToggleGrave = false, KeyBindingRegistry? input = null)
    {
        // On unlocked -> locked transition, cancel active drags/hovers cleanly BEFORE polling
        // so dragged windows never jump to off-screen coordinates, and clear non-text button focus.
        if (_lastCursorUnlocked && !cursorUnlocked)
        {
            CancelPointer();
            if (!ConsumedTextInput)
                ClearFocus();
        }
        _lastCursorUnlocked = cursorUnlocked;

        ExpireInactiveDismissCaptures();
        var rootsTable = BuildRootsTable();
        if (rootsTable is null || !EnsureUiContextReady() || _uiInputFn is null)
        {
            ClearConsumedInput();
            ClearFocus();
            return dismissPressed && TryDismissCaptures()
                ? ScreenUiInputResult.None with { DismissHandled = true, DismissReserved = true }
                : ScreenUiInputResult.None;
        }

        var script = rootsTable.OwnerScript;
        var viewport = GetViewportTable(script);

        bool pollKeyboard = cursorUnlocked || ConsumedTextInput;
        var polled = _backend.PollUiInput(pointerEnabled: cursorUnlocked, keyboardEnabled: pollKeyboard);

        var keysTable = _keysTable;
        if (keysTable is null || !ReferenceEquals(keysTable.OwnerScript, script))
            _keysTable = keysTable = new Table(script);
        int keyCount = polled.Keys.Count;
        for (int i = 0; i < keyCount; i++)
            keysTable[i + 1] = polled.Keys[i];
        for (int i = keyCount; i < _keysTableCount; i++)
            keysTable[i + 1] = DynValue.Nil;
        _keysTableCount = keyCount;

        var dismissTable = _dismissTable;
        if (dismissTable is null || !ReferenceEquals(dismissTable.OwnerScript, script))
            _dismissTable = dismissTable = new Table(script);
        dismissTable["pressed"] = false;
        dismissTable["pointer"] = false;
        dismissTable["wheel"] = dismissChord?.Wheel.HasValue == true;
        dismissTable["key"] = DynValue.Nil;
        dismissTable["protectText"] = false;
        dismissTable["printable"] = false;
        if (dismissPressed)
        {
            dismissTable["pressed"] = true;
            dismissTable["pointer"] = dismissChord?.Mouse.HasValue == true;
            if (dismissChord is { } chord)
            {
                if (chord.Key is { } key)
                    dismissTable["key"] = key == KeyboardKey.KpEnter ? "Enter" : key.ToString();
                dismissTable["protectText"] = UiDismiss.ShouldStayInTextEditing(chord);
                dismissTable["printable"] = UiDismiss.HasPrintableKey(chord);
            }
        }

        var inputTable = _inputTable;
        if (inputTable is null || !ReferenceEquals(inputTable.OwnerScript, script))
            _inputTable = inputTable = new Table(script);
        inputTable["pointerActive"] = cursorUnlocked;
        inputTable["x"] = polled.MouseX;
        inputTable["y"] = polled.MouseY;
        inputTable["down"] = polled.Down;
        inputTable["pressed"] = polled.Pressed;
        inputTable["released"] = polled.Released;
        float wheel = cursorUnlocked ? (input?.GetMouseWheelMove() ?? polled.Wheel) : 0f;
        inputTable["wheel"] = wheel;
        inputTable["keys"] = keysTable;
        inputTable["text"] = polled.Text;
        inputTable["consoleToggleGrave"] = consoleToggleGrave;
        inputTable["dismiss"] = dismissTable;

        try
        {
            var consumed = _uiInputFn.Call(rootsTable, viewport, inputTable);
            if (consumed.Type == DataType.Table)
            {
                ConsumedPointer = consumed.Table.Get("pointer").CastToBool();
                ConsumedKeyboard = consumed.Table.Get("keyboard").CastToBool();
                ConsumedTextInput = consumed.Table.Get("textInput").CastToBool();
                SyncTextInputToken(ConsumedTextInput);
                // Even a stationary frame over a wheel target breaks gameplay accumulation.
                if (consumed.Table.Get("wheelOwned").CastToBool())
                    input?.ReserveWheel();
                bool consumedWheel = consumed.Table.Get("wheelConsumed").CastToBool();
                return new ScreenUiInputResult(
                    consumed.Table.Get("dismiss").CastToBool(),
                    consumed.Table.Get("dismissReserved").CastToBool(),
                    ConsumedPointer,
                    consumed.Table.Get("pointerPress").CastToBool(),
                    ConsumedKeyboard,
                    ConsumedTextInput,
                    consumedWheel);
            }
        }
        catch (ScriptRuntimeException ex)
        {
            string stack = ex.CallStack is { Count: > 0 }
                ? string.Join(" <- ", ex.CallStack.Select(static f => $"{f.Name ?? "?"}@{f.Location}"))
                : string.Empty;
            _logger.LogError($"LunarUI input error: {ex.DecoratedMessage} | {stack}");
        }
        catch (Exception ex)
        {
            _logger.LogError($"LunarUI input exception: {ex.Message}");
        }

        ClearConsumedInput();
        ClearFocus();
        // Lua may have already acted on a press or scrolled before failing.
        if (wheel != 0f)
            input?.ReserveWheel();
        return ScreenUiInputResult.None with { DismissReserved = dismissPressed, ConsumedWheel = wheel != 0f };
    }

    private void ClearConsumedInput()
    {
        ConsumedPointer = false;
        ConsumedKeyboard = false;
        ConsumedTextInput = false;
        SyncTextInputToken(false);
    }

    /// <summary>
    /// Draws the 2D overlay pass: raw pre-UI draw hooks, retained LunarUI roots, and post-UI
    /// draw hooks. Call inside BeginDrawing/EndDrawing; input was already handled by ProcessInput.
    /// </summary>
    public void RenderFrame(Camera3D? camera = null)
    {
        _renderAllocationSamples.Clear();
        if (camera.HasValue)
        {
            _lastCamera = camera.Value;
            _hasCamera = true;
        }

        _backend.SetScissorViewport(_backend.GetWidth(), _backend.GetHeight());
        try
        {
            RunDrawHooks(afterUI: false);
            if (_lua is not null && _uiRoots.Count > 0 && EnsureUiContextReady() && _uiRenderFn is not null)
            {
                var rootsTable = BuildRootsTable();
                if (rootsTable is not null)
                {
                    var viewport = GetViewportTable(_lua.Global.Script);
                    try
                    {
                        if (ProfileRenderAllocations && _uiLayoutFn is not null && _uiRenderOnlyFn is not null)
                        {
                            long start = GC.GetAllocatedBytesForCurrentThread();
                            try { _uiLayoutFn.Call(rootsTable, viewport); }
                            finally { RecordRenderAllocation("ui.layout", 0, start); }
                            start = GC.GetAllocatedBytesForCurrentThread();
                            try { _uiRenderOnlyFn.Call(rootsTable, viewport); }
                            finally { RecordRenderAllocation("ui.render", 0, start); }
                        }
                        else
                            _uiRenderFn.Call(rootsTable, viewport);
                    }
                    catch (ScriptRuntimeException ex)
                    {
                        string stack = ex.CallStack is { Count: > 0 }
                            ? string.Join(" <- ", ex.CallStack.Select(static f => $"{f.Name ?? "?"}@{f.Location}"))
                            : string.Empty;
                        _logger.LogError($"LunarUI render error: {ex.DecoratedMessage} | {stack}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"LunarUI render exception: {ex.Message}");
                    }
                }
            }
            RunDrawHooks(afterUI: true);
        }
        finally
        {
            _backend.ResetScissors();
        }
    }

    public void ClearAll()
    {
        _drawHooks.Clear();
        _drawHooksSnapshot = null;
        _uiRoots.Clear();
        _dismissCaptures.Clear();
        _dismissCapturesSnapshot = null;
        ResetCachedUiTables();
        _uiInputFn = null;
        _uiRenderFn = null;
        _uiLayoutFn = null;
        _uiRenderOnlyFn = null;
        _uiSetFocusFn = null;
        _uiCancelPointerFn = null;
        _uiInitFailed = false;
        _suppressCharInputThisFrame = false;
        _legacyCursorClaim?.Dispose();
        _legacyCursorClaim = null;
        _textInputClaim?.Dispose();
        _textInputClaim = null;
        CursorGate.Clear();
        ConsumedPointer = false;
        ConsumedKeyboard = false;
        ConsumedTextInput = false;
    }

    private void SetLegacyCursorUnlocked(bool unlocked)
    {
        if (unlocked)
            _legacyCursorClaim ??= _legacyCursorToken.Acquire("Screen", "SetCursorUnlocked");
        else
        {
            _legacyCursorClaim?.Dispose();
            _legacyCursorClaim = null;
        }
    }

    private void SyncTextInputToken(bool active)
    {
        if (active)
            _textInputClaim ??= TextInputToken.Acquire("ScreenOverlay", "FocusedInput");
        else if (_textInputClaim is not null)
        {
            _textInputClaim.Dispose();
            _textInputClaim = null;
        }
    }

    private void RunDrawHooks(bool afterUI)
    {
        if (_drawHooks.Count == 0)
            return;

        var snapshot = _drawHooksSnapshot ??= _drawHooks.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (snapshot[i].AfterUI != afterUI)
                continue;
            try
            {
                if (ProfileRenderAllocations)
                {
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    try { snapshot[i].Callback.Call(); }
                    finally { RecordRenderAllocation(afterUI ? "hook.after" : "hook.before", snapshot[i].Id, start); }
                }
                else
                    snapshot[i].Callback.Call();
            }
            catch (ScriptRuntimeException ex)
            {
                _logger.LogError($"Screen.OnDraw Lua error: {ex.DecoratedMessage}");
            }
            catch (Exception ex)
            {
                _logger.LogError($"Screen.OnDraw exception: {ex.Message}");
            }
        }
    }

    private void RecordRenderAllocation(string phase, int hookId, long start)
        => _renderAllocationSamples.Add(new RenderAllocationSample(phase, hookId,
            GC.GetAllocatedBytesForCurrentThread() - start));

    /// <summary>
    /// Gives registered dismiss captures (for example Settings key-rebind listening) first
    /// refusal inside the same LunarUI input pass. Called from Context:Update via the bridge.
    /// </summary>
    private bool TryDismissCaptures()
    {
        if (_dismissCaptures.Count == 0)
            return false;

        var snapshot = _dismissCapturesSnapshot ??= _dismissCaptures.ToArray();
        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            var capture = snapshot[i];
            if (!_dismissCaptures.Contains(capture))
                continue;
            if (!IsCaptureOwnerActive(capture.Owner))
            {
                if (_dismissCaptures.Remove(capture))
                    _dismissCapturesSnapshot = null;
                continue;
            }

            try
            {
                if (capture.Callback.Call().CastToBool())
                    return true;
            }
            catch (ScriptRuntimeException ex)
            {
                if (_dismissCaptures.Remove(capture))
                    _dismissCapturesSnapshot = null;
                _logger.LogError($"Screen dismiss capture Lua error: {ex.DecoratedMessage}");
            }
            catch (Exception ex)
            {
                if (_dismissCaptures.Remove(capture))
                    _dismissCapturesSnapshot = null;
                _logger.LogError($"Screen dismiss capture exception: {ex.Message}");
            }
        }
        return false;
    }

    /// <summary>
    /// Captures may be scoped to the UI layer that owns them. Once that layer is hidden,
    /// destroyed or reset, the capture must stop consuming dismiss presses.
    /// </summary>
    private bool IsCaptureOwnerActive(DynValue? owner)
    {
        // Unscoped captures are owned by their explicit unsubscribe/ClearRoots lifetime.
        if (owner is null || owner.IsNil())
            return true;
        if (owner.Type != DataType.Table)
            return false;

        var current = owner.Table;
        while (current is not null)
        {
            var destroyed = current.Get("destroyed");
            var visible = current.Get("visible");
            // A supplied owner must be a real LunarUI element; missing state is treated as
            // invalid so a stale/incorrect owner cannot swallow dismissal forever.
            if (destroyed.Type == DataType.Nil || visible.Type == DataType.Nil)
                return false;
            if (destroyed.CastToBool() || !visible.CastToBool())
                return false;

            var parent = current.Get("parent");
            if (parent.Type == DataType.Table)
            {
                current = parent.Table;
                continue;
            }

            // The top of the owner chain must still be a registered screen root.
            for (int i = 0; i < _uiRoots.Count; i++)
            {
                if (ReferenceEquals(_uiRoots[i].Table, current))
                    return true;
            }
            return false;
        }

        return false;
    }

    private void ExpireInactiveDismissCaptures()
    {
        if (_dismissCaptures.RemoveAll(capture => !IsCaptureOwnerActive(capture.Owner)) > 0)
            _dismissCapturesSnapshot = null;
    }

    private Table GetViewportTable(Script script)
    {
        var table = _viewportTable;
        if (table is null || !ReferenceEquals(table.OwnerScript, script))
            _viewportTable = table = new Table(script);
        table["x"] = 0;
        table["y"] = 0;
        table["width"] = _backend.GetWidth();
        table["height"] = _backend.GetHeight();
        return table;
    }

    private void ClearRootsTable()
    {
        var rootsTable = _rootsTable;
        if (rootsTable is null)
            return;
        for (int i = 0; i < _rootsTableCount; i++)
            rootsTable[i + 1] = DynValue.Nil;
        _rootsTableCount = 0;
    }

    private void ResetCachedUiTables()
    {
        _viewportTable = null;
        _rootsTable = null;
        _rootsTableCount = 0;
        _keysTable = null;
        _keysTableCount = 0;
        _dismissTable = null;
        _inputTable = null;
    }

    private Table? BuildRootsTable()
    {
        if (_lua is null)
            return null;

        // Prune destroyed roots automatically.
        for (int i = _uiRoots.Count - 1; i >= 0; i--)
        {
            var r = _uiRoots[i];
            if (r.Type != DataType.Table || r.Table.Get("destroyed").Boolean)
                _uiRoots.RemoveAt(i);
        }

        if (_uiRoots.Count == 0)
        {
            ClearRootsTable();
            return null;
        }

        var script = _lua.Global.Script;
        var rootsTable = _rootsTable;
        if (rootsTable is null || !ReferenceEquals(rootsTable.OwnerScript, script))
            _rootsTable = rootsTable = new Table(script);
        int count = _uiRoots.Count;
        for (int i = 0; i < count; i++)
            rootsTable[i + 1] = _uiRoots[i];
        for (int i = count; i < _rootsTableCount; i++)
            rootsTable[i + 1] = DynValue.Nil;
        _rootsTableCount = count;
        return rootsTable;
    }

    private bool EnsureUiContextReady()
    {
        if (_uiInputFn is not null)
            return true;
        if (_uiInitFailed || _lua is null)
            return false;

        try
        {
            var bridge = _lua.Global.DoString(@"
                local UI = require('lib.LunarUI')
                local ctx = UI.Context({
                    screen = Screen,
                    dismissCaptures = function() return Screen.__TryDismissCaptures() end,
                    suppressFrameText = function() return Screen.__SuppressFrameText() end,
                    isConsoleCloseToggleActive = function()
                        local ok, console = pcall(require, 'GUI.Console')
                        return ok and type(console) == 'table' and console._unsubKey and console.IsOpen()
                    end,
                })
                return {
                    input = function(roots, viewport, input) return ctx:Input(roots, viewport, input) end,
                    render = function(roots, viewport) ctx:EnsureLayout(roots, viewport); ctx:Render(roots, viewport) end,
                    layout = function(roots, viewport) ctx:EnsureLayout(roots, viewport) end,
                    renderOnly = function(roots, viewport) ctx:Render(roots, viewport) end,
                    setFocus = function(el) ctx:SetFocus(el) end,
                    cancelPointer = function() ctx:CancelPointer() end,
                }
            ", "ScreenOverlay:InitLunarUI");

            if (bridge.Type == DataType.Table)
            {
                _uiInputFn = bridge.Table.Get("input").Function;
                _uiRenderFn = bridge.Table.Get("render").Function;
                _uiLayoutFn = bridge.Table.Get("layout").Function;
                _uiRenderOnlyFn = bridge.Table.Get("renderOnly").Function;
                _uiSetFocusFn = bridge.Table.Get("setFocus").Function;
                _uiCancelPointerFn = bridge.Table.Get("cancelPointer").Function;
                if (_uiInputFn is not null)
                    return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to initialize lib.LunarUI context: {ex.Message}");
        }

        _uiInitFailed = true;
        return false;
    }

    private bool ContainsRoot(DynValue root)
    {
        for (int i = 0; i < _uiRoots.Count; i++)
        {
            if (ReferenceEquals(_uiRoots[i].Table, root.Table))
                return true;
        }
        return false;
    }

    private bool RemoveRoot(DynValue root)
    {
        for (int i = 0; i < _uiRoots.Count; i++)
        {
            if (ReferenceEquals(_uiRoots[i].Table, root.Table))
            {
                _uiRoots.RemoveAt(i);
                ExpireInactiveDismissCaptures();
                return true;
            }
        }
        return false;
    }

    private static bool TryParseRect(DynValue dv, out float x, out float y, out float w, out float h)
    {
        x = y = w = h = 0f;
        if (dv is null || dv.IsNil()) return false;
        if (dv.Type == DataType.Table)
        {
            var t = dv.Table;
            x = (float)(t.Get("x").CastToNumber() ?? t.Get(1).CastToNumber() ?? 0.0);
            y = (float)(t.Get("y").CastToNumber() ?? t.Get(2).CastToNumber() ?? 0.0);
            w = (float)(t.Get("width").CastToNumber() ?? t.Get("w").CastToNumber() ?? t.Get(3).CastToNumber() ?? 0.0);
            h = (float)(t.Get("height").CastToNumber() ?? t.Get("h").CastToNumber() ?? t.Get(4).CastToNumber() ?? 0.0);
            return true;
        }
        if (dv.Type == DataType.UserData && dv.UserData.Object is Rectangle rect)
        {
            x = rect.X; y = rect.Y; w = rect.Width; h = rect.Height;
            return true;
        }
        return false;
    }

    private static Color ParseColor(DynValue? dv)
    {
        if (dv is null || dv.IsNil())
            return Color.White;
        if (dv.Type == DataType.UserData && dv.UserData.Object is Color c)
            return c;
        if (dv.Type == DataType.Table)
        {
            var t = dv.Table;
            int r = (int)Math.Clamp(t.Get("r").CastToNumber() ?? t.Get(1).CastToNumber() ?? 255.0, 0.0, 255.0);
            int g = (int)Math.Clamp(t.Get("g").CastToNumber() ?? t.Get(2).CastToNumber() ?? 255.0, 0.0, 255.0);
            int b = (int)Math.Clamp(t.Get("b").CastToNumber() ?? t.Get(3).CastToNumber() ?? 255.0, 0.0, 255.0);
            int a = (int)Math.Clamp(t.Get("a").CastToNumber() ?? t.Get(4).CastToNumber() ?? 255.0, 0.0, 255.0);
            return new Color(r, g, b, a);
        }
        return Color.White;
    }
}
