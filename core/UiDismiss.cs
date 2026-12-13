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

namespace LunarRay.Core;

/// <summary>What the contextual dismiss intent should do for the current frame.</summary>
public enum UiDismissOutcome
{
    /// <summary>No dismiss press, or a gameplay action must stay gated.</summary>
    Ignored,
    /// <summary>A UI layer or capture consumed the press; do not pause/unpause.</summary>
    UiConsumed,
    /// <summary>No UI consumed the press while playing; open the pause menu.</summary>
    Pause,
    /// <summary>No UI consumed the press while paused; resume play.</summary>
    Resume,
}

/// <summary>
/// Resolves the generic dismiss intent. Dismissal belongs to the UI system first: the
/// topmost dismissible layer (or a registered capture such as key-rebind listening)
/// consumes it, and only an unconsumed press falls back to pause/unpause. Gameplay
/// suppression still blocks opening the pause menu, but never blocks resuming.
/// </summary>
public static class UiDismiss
{
    /// <summary>
    /// True when a chord produces ordinary text while typing: printable keys without
    /// Ctrl/Alt. Shift is allowed because Shift+letter is still text; Ctrl/Alt chords are
    /// treated as commands and may still dismiss from a focused field.
    /// </summary>
    public static bool IsTextProducing(InputChord chord)
        => !chord.Ctrl && !chord.Alt && HasPrintableKey(chord);

    /// <summary>
    /// True when text editing should keep the chord. Escape always remains a contextual
    /// dismiss; text-editing keys (printable keys without Ctrl/Alt, plus Enter, Tab,
    /// Backspace, Delete, arrows, Home/End and text navigation keys) stay with the field.
    /// Function keys and Ctrl/Alt letter commands still dismiss.
    /// </summary>
    public static bool ShouldStayInTextEditing(InputChord chord)
    {
        if (!chord.Key.HasValue)
            return false;
        var key = chord.Key.Value;
        if (key == KeyboardKey.Escape)
            return false;
        if (key is KeyboardKey.Enter or KeyboardKey.KpEnter or KeyboardKey.Tab
            or KeyboardKey.Backspace or KeyboardKey.Delete or KeyboardKey.Insert
            or KeyboardKey.Left or KeyboardKey.Right or KeyboardKey.Up or KeyboardKey.Down
            or KeyboardKey.Home or KeyboardKey.End or KeyboardKey.PageUp or KeyboardKey.PageDown)
            return true;
        return !chord.Ctrl && !chord.Alt && HasPrintableKey(chord);
    }

    /// <summary>
    /// True when the chord's primary key is printable, even when combined with Ctrl/Alt.
    /// Used to suppress the character for a consumed command chord such as Ctrl+J.
    /// </summary>
    public static bool HasPrintableKey(InputChord chord)
    {
        if (!chord.Key.HasValue)
            return false;
        var key = chord.Key.Value;
        if (key == KeyboardKey.Space || key == KeyboardKey.Apostrophe || key == KeyboardKey.Comma
            || key == KeyboardKey.Minus || key == KeyboardKey.Period || key == KeyboardKey.Slash
            || key == KeyboardKey.Semicolon || key == KeyboardKey.Equal || key == KeyboardKey.LeftBracket
            || key == KeyboardKey.Backslash || key == KeyboardKey.RightBracket || key == KeyboardKey.Grave)
            return true;
        if (key >= KeyboardKey.A && key <= KeyboardKey.Z)
            return true;
        if (key >= KeyboardKey.Zero && key <= KeyboardKey.Nine)
            return true;
        if (key >= KeyboardKey.Kp0 && key <= KeyboardKey.Kp9)
            return true;
        return key is KeyboardKey.KpDecimal or KeyboardKey.KpAdd or KeyboardKey.KpSubtract
            or KeyboardKey.KpMultiply or KeyboardKey.KpDivide or KeyboardKey.KpEqual;
    }

    public static UiDismissOutcome Resolve(bool pressed, bool consumedByUi, bool paused, bool gameplaySuppressed)
    {
        if (!pressed)
            return UiDismissOutcome.Ignored;
        if (consumedByUi)
            return UiDismissOutcome.UiConsumed;
        if (paused)
            return UiDismissOutcome.Resume;
        if (gameplaySuppressed)
            return UiDismissOutcome.Ignored;
        return UiDismissOutcome.Pause;
    }
}
