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

namespace LunarRay.Core.World.Editor;

public sealed record OctreeEditorSelection(OctreeNodePath Path, int TargetDepth)
{
    public bool MatchesDepth => Path.Depth == TargetDepth;

    public static OctreeEditorSelection RootAtDepth(int depth)
        => new(OctreeNodePath.Root, depth);

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Path}@{TargetDepth}");
}

