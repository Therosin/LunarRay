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

namespace LunarRay.Core.World;

/// <summary>
/// Phase 0 Lua binder scaffold for biome queries.
/// </summary>
public static class BiomeLuaBinder
{
    private static IBiomeProvider _provider = NoOpBiomeProvider.Instance;

    public static void SetProvider(IBiomeProvider? provider)
    {
        _provider = provider ?? NoOpBiomeProvider.Instance;
    }

    [LuaBindingGroup("Biomes")]
    [LuaBinding("World.Biomes.GetAt", "x:number;z:number", "string", "get at.")]
    public static bool BindLua(LuaState lua)
    {
        if (lua == null) throw new ArgumentNullException(nameof(lua));

        try
        {
            lua.RegisterFunction("World.Biomes.GetAt", new Func<float, float, string>((x, z) =>
                _provider.GetBiomeAt(x, z)));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
