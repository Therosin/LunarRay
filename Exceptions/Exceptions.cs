/**
 * Copyright (C) 2025 Theros <https://github.com/therosin>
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

namespace LunarRay.Exceptions;

public class LuaException(string message, Exception? inner = null) : Exception(message, inner) { }
public class LuaFunctionNotFoundException(string func) : LuaException($"Lua function '{func}' not found.") { }
public class LuaScriptSyntaxErrorException(string msg, Exception? inner = null) : LuaException(msg, inner) { }
public class LuaScriptRuntimeException(string msg, Exception? inner = null) : LuaException(msg, inner) { }
public class LuaScriptExecutionException(string msg, Exception? inner = null) : LuaException(msg, inner) { }
public class LuaScriptErrorException(string msg, Exception? inner = null) : LuaException(msg, inner) { }


