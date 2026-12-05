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

using System.Numerics;

namespace LunarRay.Core.AI;

public sealed class Stimulus
{
    public long Id { get; init; }
    public double At { get; init; }
    public string Kind { get; init; } = string.Empty;
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public Vector3? WorldPos { get; init; }
    public float Radius { get; init; } = 20f;
    public bool Loud { get; init; }
    public float Intensity { get; init; } = 0.5f;
    public string? ActorId { get; init; }
    public string? TargetId { get; init; }
    public string? EntityId { get; init; }
    public string? SituationId { get; init; }
    public string? ItemId { get; init; }
}

/// <summary>
/// Ring-buffered world event bus for NPC perception and dialogue triggers.
/// </summary>
public sealed class StimulusBus
{
    public const int DefaultCapacity = 256;

    private readonly List<Stimulus> _buffer = new(DefaultCapacity);
    private readonly int _capacity;
    private long _nextId = 1;

    public long LatestId => _nextId - 1;

    public StimulusBus(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(16, capacity);
    }

    public Stimulus Emit(
        double now,
        string kind,
        IReadOnlyList<string>? tags = null,
        Vector3? worldPos = null,
        float radius = 20f,
        bool loud = false,
        float intensity = 0.5f,
        string? actorId = null,
        string? targetId = null,
        string? entityId = null,
        string? situationId = null,
        string? itemId = null)
    {
        var stimulus = new Stimulus
        {
            Id = _nextId++,
            At = now,
            Kind = kind,
            Tags = tags ?? Array.Empty<string>(),
            WorldPos = worldPos,
            Radius = MathF.Max(1f, radius),
            Loud = loud,
            Intensity = Math.Clamp(intensity, 0f, 1f),
            ActorId = actorId,
            TargetId = targetId,
            EntityId = entityId,
            SituationId = situationId,
            ItemId = itemId,
        };

        _buffer.Add(stimulus);
        if (_buffer.Count > _capacity)
            _buffer.RemoveAt(0);

        return stimulus;
    }

    public void ReadSince(long lastConsumedId, List<Stimulus> destination)
    {
        destination.Clear();
        for (int i = 0; i < _buffer.Count; i++)
        {
            if (_buffer[i].Id > lastConsumedId)
                destination.Add(_buffer[i]);
        }
    }

    public void Clear()
    {
        _buffer.Clear();
    }
}
