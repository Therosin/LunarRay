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

namespace LunarRay.Core.World.Editor;

public sealed record OctreeEditorHistoryEntry(
    IOctreeEditCommand Forward,
    IOctreeEditCommand Inverse,
    string? StateHashAfter);

public sealed class OctreeEditorCommandHistory
{
    private readonly List<OctreeEditorHistoryEntry> _entries = new();
    private int _cursor;

    public int Capacity { get; }
    public int Count => _entries.Count;
    public int UndoCount => _cursor;
    public int RedoCount => _entries.Count - _cursor;
    public bool CanUndo => _cursor > 0;
    public bool CanRedo => _cursor < _entries.Count;

    public OctreeEditorCommandHistory(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");
        Capacity = capacity;
    }

    public void Clear()
    {
        _entries.Clear();
        _cursor = 0;
    }

    public void Push(OctreeEditorHistoryEntry entry)
    {
        if (_cursor < _entries.Count)
            _entries.RemoveRange(_cursor, _entries.Count - _cursor);

        _entries.Add(entry);
        _cursor++;

        if (_entries.Count > Capacity)
        {
            int removeCount = _entries.Count - Capacity;
            _entries.RemoveRange(0, removeCount);
            _cursor = Math.Max(0, _cursor - removeCount);
        }
    }

    public bool TryUndo(Func<IOctreeEditCommand, OctreeEditCommandResult> executor, out OctreeEditCommandResult result, out string? failure)
    {
        if (!CanUndo)
        {
            result = new OctreeEditCommandResult(false, "Undo stack is empty.", null, null);
            failure = result.Failure;
            return false;
        }

        _cursor--;
        var entry = _entries[_cursor];
        result = executor(entry.Inverse);
        if (!result.Success)
        {
            _cursor++;
            failure = result.Failure ?? "Undo command failed.";
            return false;
        }

        failure = null;
        return true;
    }

    public bool TryRedo(Func<IOctreeEditCommand, OctreeEditCommandResult> executor, out OctreeEditCommandResult result, out string? failure)
    {
        if (!CanRedo)
        {
            result = new OctreeEditCommandResult(false, "Redo stack is empty.", null, null);
            failure = result.Failure;
            return false;
        }

        var entry = _entries[_cursor];
        result = executor(entry.Forward);
        if (!result.Success)
        {
            failure = result.Failure ?? "Redo command failed.";
            return false;
        }

        _cursor++;
        failure = null;
        return true;
    }
}

