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
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.AI;

/// <summary>
/// Lightweight 3D voxel steering using OctreeCollider.MoveAndSlide until a full navmesh exists.
/// Handles gravity, step-up, yaw facing, and stuck detection (feeding Frustration).
/// </summary>
public static class NpcLocomotion
{
    private const float Gravity = -24f;
    private const float StepHeight = 1.05f;
    private const float StopDistanceSq = 1.6f * 1.6f;
    private const float MaxSubstepDt = 0.1f;

    public static void Step(
        NpcAgentComponent agent,
        EntityNode self,
        OctreeChunkStreamer? streamer,
        EntityManager? entities,
        float dt)
    {
        if (dt <= 0f)
            return;

        float remaining = dt;
        while (remaining > 1e-5f)
        {
            float stepDt = MathF.Min(remaining, MaxSubstepDt);
            StepSingle(agent, self, streamer, entities, stepDt);
            remaining -= stepDt;
        }
    }

    private static void StepSingle(
        NpcAgentComponent agent,
        EntityNode self,
        OctreeChunkStreamer? streamer,
        EntityManager? entities,
        float dt)
    {
        Vector3 feetPos = self.Position;
        Vector3 velocity = agent.Velocity;

        Vector3? target = agent.CurrentAction?.TargetCoord;
        bool shouldMove = target.HasValue && agent.CurrentAction?.Task is
            NpcTaskKind.Wander or
            NpcTaskKind.ApproachEntity or
            NpcTaskKind.InvestigateStimulus or
            NpcTaskKind.FleeDanger or
            NpcTaskKind.Socialize;

        float? yawDeg = null;
        if (shouldMove)
        {
            Vector3 toTarget = target!.Value - feetPos;
            toTarget.Y = 0f;
            float distSq = toTarget.LengthSquared();
            if (distSq <= StopDistanceSq)
            {
                velocity.X = 0f;
                velocity.Z = 0f;
                agent.ActionTimer = MathF.Min(agent.ActionTimer, 0.1f);
            }
            else
            {
                float dist = MathF.Sqrt(distSq);
                Vector3 dir = toTarget / dist;
                float speed = MathF.Min(MathF.Max(0.5f, agent.Spec.MoveSpeed), dist / dt);
                velocity.X = dir.X * speed;
                velocity.Z = dir.Z * speed;
                yawDeg = MathF.Atan2(dir.X, dir.Z) * (180f / MathF.PI);
            }
        }
        else
        {
            velocity.X = 0f;
            velocity.Z = 0f;
        }

        if (agent.IsGrounded && velocity.Y < 0f)
            velocity.Y = -0.5f;
        else
            velocity.Y = MathF.Max(-36f, velocity.Y + (Gravity * dt));

        float radius = Math.Clamp(MathF.Max(self.LocalSize.X, self.LocalSize.Z) * 0.45f, 0.22f, 1.2f);
        float height = Math.Clamp(self.LocalSize.Y, 0.8f, 3.5f);

        var move = OctreeCollider.MoveAndSlide(
            streamer,
            feetPos,
            velocity,
            radius,
            height,
            StepHeight,
            agent.IsGrounded,
            dt,
            entities,
            ignoredEntity: self);

        self.SetTransform(move.Position, yawDeg);
        agent.Velocity = move.Velocity;
        agent.IsGrounded = move.IsGrounded;

        if (shouldMove && move.HitWall && Vector3.DistanceSquared(move.Position, feetPos) < 0.0004f)
        {
            agent.StuckTime += dt;
            if (agent.StuckTime >= 1.2f)
            {
                NpcEmotion.ApplyDelta(agent.Mind.Emotion, frustration: 0.12f * (1f - (agent.Traits.Patience / 100f)));
                agent.StuckTime = 0f;
                agent.ActionTimer = 0f;
            }
        }
        else
        {
            agent.StuckTime = 0f;
        }

        // Execute interaction when arriving within range of a targeted entity
        if (entities is not null &&
            agent.CurrentAction is { Task: NpcTaskKind.InteractEntity or NpcTaskKind.ApproachEntity, TargetEntityId: { Length: > 0 } targetId } &&
            entities.TryGet(targetId, out var targetEntity) &&
            targetEntity.IsAlive)
        {
            float distSq = Vector3.DistanceSquared(self.WorldCenter, targetEntity.WorldCenter);
            if (distSq <= 2.5f * 2.5f)
            {
                if (entities.Interact(targetId, self.EntityId, out _))
                {
                    if (agent.Mind.Entities.TryGetValue(targetId, out var mem))
                        mem.Uses++;

                    entities.Ai.EmitStimulus(
                        kind: "entity_interacted",
                        tags: ["interaction"],
                        worldPos: targetEntity.WorldCenter,
                        radius: 14f,
                        intensity: 0.45f,
                        actorId: self.EntityId,
                        entityId: targetId);
                }

                agent.CurrentAction = null;
                agent.ActionTimer = 0f;
            }
        }
    }
}
