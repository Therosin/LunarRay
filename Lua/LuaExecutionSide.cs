/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

namespace LunarRay.Lua;

[Flags]
public enum LuaExecutionSide
{
    Client = 1,
    Server = 2,
    Standalone = Client | Server,
}
