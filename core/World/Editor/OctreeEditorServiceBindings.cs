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

using LunarRay.Core.Renderer;

namespace LunarRay.Core.World.Editor;

public static class OctreeEditorServiceBindings
{
    public static OctreeEditorService CreateForRuntime(OctreeChunkStreamer streamer, int historyCapacity = 256, int targetDepth = 0)
    {
        if (streamer is null) throw new ArgumentNullException(nameof(streamer));
        var selection = OctreeEditorSelection.RootAtDepth(targetDepth);
        return new OctreeEditorService(streamer.EditableWorld, selection, historyCapacity);
    }
}

