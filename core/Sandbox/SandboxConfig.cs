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

namespace LunarRay.Core.Sandbox;

public enum SandboxStatus
{
    Idle = 0,
    Running = 1,
    Yielded = 2,
    Halted = 3,
    Error = 4,
}

/// <summary>
/// Resource & execution limits for a RestrictedLuaInstance.
/// Configurable per device tier (basic microcontroller vs advanced server, drone, vehicle, NPC).
/// </summary>
public sealed record SandboxBudget(
    long InstructionsPerSlice = 5_000,
    long MaxInstructionsPerCall = 25_000,
    int MaxSliceMilliseconds = 25,
    int MaxMemoryEntries = 128,
    int MaxMemoryValueBytes = 4096,
    int MaxLogLines = 200,
    int MaxLineLength = 256,
    bool CooperativePreemption = false)
{
    public static SandboxBudget Default { get; } = new();
}

public sealed record SandboxRunResult(
    bool Ok,
    bool Yielded,
    SandboxStatus Status,
    long SlicesExecuted,
    string? ErrorMessage = null);

/// <summary>
/// Deliberately derives from System.Exception rather than MoonSharp's ScriptRuntimeException
/// so untrusted Lua code cannot trap and ignore budget exhaustion using pcall().
/// </summary>
public sealed class SandboxBudgetExceededException : Exception
{
    public SandboxBudgetExceededException(string message) : base(message) { }
}
