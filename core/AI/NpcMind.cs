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

public sealed class EntityMemoryEntry
{
    public string EntityId { get; set; } = string.Empty;
    public string PrefabId { get; set; } = string.Empty;
    public Vector3 LastPosition { get; set; }
    public double LastSeenAt { get; set; }
    public int Uses { get; set; }
    public int Witnessed { get; set; }
    public bool IsAlive { get; set; } = true;
}

public sealed class EpisodicMemoryEntry
{
    public double At { get; set; }
    public string Kind { get; set; } = string.Empty;
    public float Salience { get; set; }
    public string? EntityId { get; set; }
    public Vector3? Position { get; set; }
    public List<string> Tags { get; set; } = [];
}

public sealed class AcquaintanceEntry
{
    public string EntityId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public double FirstMetAt { get; set; }
    public double LastSeenAt { get; set; }
    public float Familiarity { get; set; } // 0..1
    public float Trust { get; set; }       // -1..1
    public int SharedEvents { get; set; }
}

public sealed class ActiveSituationEntry
{
    public double EnteredAt { get; set; }
    public double? ExitCandidateAt { get; set; }
}

public sealed class EmotionState
{
    public float Stress { get; set; }
    public float Excitement { get; set; }
    public float Frustration { get; set; }
    public float Boredom { get; set; }

    public EmotionState Clone() => new()
    {
        Stress = Stress,
        Excitement = Excitement,
        Frustration = Frustration,
        Boredom = Boredom,
    };
}

public sealed class NpcMindSnapshot
{
    public int Version { get; init; } = 1;
    public EmotionState Emotion { get; init; } = new();
    public List<EntityMemoryEntry> Entities { get; init; } = [];
    public List<EpisodicMemoryEntry> Memories { get; init; } = [];
    public List<AcquaintanceEntry> Acquaintances { get; init; } = [];
    public Dictionary<string, double> SituationCooldowns { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> RecentLineIds { get; init; } = [];
}

/// <summary>
/// Bounded, serializable per-NPC mental state: seen entities, episodic memories,
/// social acquaintances, emotional state, active situations, and dialogue history.
/// </summary>
public sealed class NpcMind
{
    public const int MaxEntityMemories = 40;
    public const int MaxEpisodicMemories = 24;
    public const int MaxAcquaintances = 12;
    public const int MaxRecentLines = 24;

    public Dictionary<string, EntityMemoryEntry> Entities { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<EpisodicMemoryEntry> Memories { get; } = [];
    public Dictionary<string, AcquaintanceEntry> Acquaintances { get; } = new(StringComparer.OrdinalIgnoreCase);
    public EmotionState Emotion { get; } = new();
    public EmotionState EmotionPeaks { get; } = new();
    public Dictionary<string, ActiveSituationEntry> Situations { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, double> SituationCooldowns { get; } = new(StringComparer.OrdinalIgnoreCase);

    public double LastSpokeAt { get; set; } = -1000.0;
    public List<string> RecentLineIds { get; } = [];
    public Dictionary<string, double> PoolCooldowns { get; } = new(StringComparer.OrdinalIgnoreCase);

    public double LastPerceptionAt { get; set; }
    public long LastConsumedStimulusId { get; set; }

    public static float PhaseFromId(string id)
    {
        int hash = 0;
        for (int i = 0; i < id.Length; i++)
            hash = unchecked((hash * 31) + id[i]);
        uint magnitude = (uint)(hash < 0 ? -(long)hash : hash);
        return (magnitude % 500u) / 1000f;
    }

    public EntityMemoryEntry NoteEntity(
        string entityId,
        string prefabId,
        Vector3 position,
        bool isAlive,
        double now)
    {
        if (!Entities.TryGetValue(entityId, out var mem))
        {
            mem = new EntityMemoryEntry
            {
                EntityId = entityId,
                PrefabId = prefabId,
            };
            Entities[entityId] = mem;
        }

        mem.LastPosition = position;
        mem.LastSeenAt = now;
        mem.IsAlive = isAlive;
        PruneEntities();
        return mem;
    }

    public void AddMemory(EpisodicMemoryEntry entry)
    {
        // Deduplicate recent identical events within 12s
        for (int i = Memories.Count - 1; i >= 0; i--)
        {
            var existing = Memories[i];
            if (string.Equals(existing.Kind, entry.Kind, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.EntityId ?? string.Empty, entry.EntityId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                (entry.At - existing.At) < 12.0)
            {
                existing.At = entry.At;
                existing.Position = entry.Position;
                existing.Tags = [.. entry.Tags];
                existing.Salience = MathF.Max(existing.Salience, entry.Salience);
                Memories.RemoveAt(i);
                Memories.Add(existing);
                return;
            }
        }

        Memories.Add(entry);
        PruneMemories();
    }

    public AcquaintanceEntry NoteAcquaintance(string entityId, string displayName, double now, float familiarityDelta = 0.04f)
    {
        if (!Acquaintances.TryGetValue(entityId, out var acq))
        {
            acq = new AcquaintanceEntry
            {
                EntityId = entityId,
                DisplayName = displayName,
                FirstMetAt = now,
                LastSeenAt = now,
                Familiarity = familiarityDelta,
                Trust = 0f,
            };
            Acquaintances[entityId] = acq;
            PruneAcquaintances();
            return acq;
        }

        acq.DisplayName = string.IsNullOrWhiteSpace(displayName) ? acq.DisplayName : displayName;
        acq.LastSeenAt = now;
        acq.Familiarity = Math.Clamp(acq.Familiarity + familiarityDelta, 0f, 1f);
        acq.SharedEvents++;
        return acq;
    }

    public void RecordRecentLine(string lineKey)
    {
        if (string.IsNullOrWhiteSpace(lineKey))
            return;
        RecentLineIds.Remove(lineKey);
        RecentLineIds.Add(lineKey);
        while (RecentLineIds.Count > MaxRecentLines)
            RecentLineIds.RemoveAt(0);
    }

    public void Prune()
    {
        PruneEntities();
        PruneMemories();
        PruneAcquaintances();
    }

    private void PruneEntities()
    {
        if (Entities.Count <= MaxEntityMemories)
            return;

        var toRemove = Entities.Values
            .OrderBy(static e => e.LastSeenAt)
            .Take(Entities.Count - MaxEntityMemories)
            .Select(static e => e.EntityId)
            .ToArray();

        for (int i = 0; i < toRemove.Length; i++)
            Entities.Remove(toRemove[i]);
    }

    private void PruneMemories()
    {
        while (Memories.Count > MaxEpisodicMemories)
        {
            // Evict lowest salience (breaking ties by oldest)
            int dropIdx = 0;
            for (int i = 1; i < Memories.Count; i++)
            {
                if (Memories[i].Salience < Memories[dropIdx].Salience ||
                    (MathF.Abs(Memories[i].Salience - Memories[dropIdx].Salience) < 1e-4f && Memories[i].At < Memories[dropIdx].At))
                {
                    dropIdx = i;
                }
            }
            Memories.RemoveAt(dropIdx);
        }
    }

    private void PruneAcquaintances()
    {
        if (Acquaintances.Count <= MaxAcquaintances)
            return;

        var toRemove = Acquaintances.Values
            .OrderBy(static a => a.Familiarity)
            .ThenBy(static a => a.LastSeenAt)
            .Take(Acquaintances.Count - MaxAcquaintances)
            .Select(static a => a.EntityId)
            .ToArray();

        for (int i = 0; i < toRemove.Length; i++)
            Acquaintances.Remove(toRemove[i]);
    }

    public NpcMindSnapshot CreateSnapshot() => new()
    {
        Emotion = Emotion.Clone(),
        Entities = Entities.Values.Select(CopyEntity).ToList(),
        Memories = Memories.Select(CopyMemory).ToList(),
        Acquaintances = Acquaintances.Values.Select(CopyAcquaintance).ToList(),
        SituationCooldowns = new Dictionary<string, double>(SituationCooldowns, StringComparer.OrdinalIgnoreCase),
        RecentLineIds = [.. RecentLineIds],
    };

    private static EntityMemoryEntry CopyEntity(EntityMemoryEntry e) => new()
    {
        EntityId = e.EntityId,
        PrefabId = e.PrefabId,
        LastPosition = e.LastPosition,
        LastSeenAt = e.LastSeenAt,
        Uses = e.Uses,
        Witnessed = e.Witnessed,
        IsAlive = e.IsAlive,
    };

    private static EpisodicMemoryEntry CopyMemory(EpisodicMemoryEntry m) => new()
    {
        At = m.At,
        Kind = m.Kind,
        Salience = m.Salience,
        EntityId = m.EntityId,
        Position = m.Position,
        Tags = [.. m.Tags],
    };

    private static AcquaintanceEntry CopyAcquaintance(AcquaintanceEntry a) => new()
    {
        EntityId = a.EntityId,
        DisplayName = a.DisplayName,
        FirstMetAt = a.FirstMetAt,
        LastSeenAt = a.LastSeenAt,
        Familiarity = a.Familiarity,
        Trust = a.Trust,
        SharedEvents = a.SharedEvents,
    };

    public void Hydrate(NpcMindSnapshot snapshot)
    {
        Entities.Clear();
        Memories.Clear();
        Acquaintances.Clear();
        SituationCooldowns.Clear();
        RecentLineIds.Clear();

        Emotion.Stress = Math.Clamp(snapshot.Emotion.Stress, 0f, 1f);
        Emotion.Excitement = Math.Clamp(snapshot.Emotion.Excitement, 0f, 1f);
        Emotion.Frustration = Math.Clamp(snapshot.Emotion.Frustration, 0f, 1f);
        Emotion.Boredom = Math.Clamp(snapshot.Emotion.Boredom, 0f, 1f);

        foreach (var e in snapshot.Entities)
        {
            if (!string.IsNullOrWhiteSpace(e.EntityId))
                Entities[e.EntityId] = CopyEntity(e);
        }
        Memories.AddRange(snapshot.Memories.Select(CopyMemory));
        foreach (var a in snapshot.Acquaintances)
        {
            if (!string.IsNullOrWhiteSpace(a.EntityId))
                Acquaintances[a.EntityId] = CopyAcquaintance(a);
        }
        foreach (var kv in snapshot.SituationCooldowns)
            SituationCooldowns[kv.Key] = kv.Value;
        RecentLineIds.AddRange(snapshot.RecentLineIds);
        Prune();
    }
}
