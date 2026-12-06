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

using System.Numerics;
using LunarRay.Core.Networking;
using Raylib_cs;

namespace LunarRay.Core.Rendering;

public sealed class RemotePlayerAvatarState
{
    public uint NetId { get; init; }
    public string DisplayName { get; set; } = "Player";
    public Vector3 Position { get; set; }
    public Vector3 TargetPosition { get; set; }
    public float Yaw { get; set; }
    public float TargetYaw { get; set; }
    public float Pitch { get; set; }
    public float TargetPitch { get; set; }
    public float WalkPhase { get; set; }
    public float MoveSpeed { get; set; }
    public bool IsGrounded { get; set; }
}

/// <summary>
/// Renders replicated multiplayer players as articulated Minecraft-style blocky humanoids
/// with smooth transform interpolation, walk-cycle limb swing, and projected 2D nametags.
/// </summary>
public sealed class RemotePlayerRenderer
{
    private static readonly Color[] ShirtPalette =
    [
        new(54, 152, 224, 255),  // Cyan/Steve blue
        new(214, 78, 72, 255),   // Crimson
        new(72, 184, 108, 255),  // Emerald
        new(224, 168, 56, 255),  // Gold
        new(164, 96, 218, 255),  // Violet
        new(232, 122, 62, 255),  // Tangerine
    ];

    private static readonly Color SkinColor = new(235, 194, 158, 255);
    private static readonly Color HairColor = new(56, 40, 28, 255);
    private static readonly Color PantsColor = new(44, 58, 128, 255);
    private static readonly Color ShoeColor = new(42, 42, 48, 255);
    private static readonly Color EyeWhite = new(245, 245, 248, 255);
    private static readonly Color EyePupil = new(34, 54, 96, 255);

    private readonly Dictionary<uint, RemotePlayerAvatarState> _avatars = new();
    private readonly List<uint> _pruneScratch = [];

    public IReadOnlyDictionary<uint, RemotePlayerAvatarState> Avatars => _avatars;

    public void SyncFromSession(MultiplayerClientSession session, float dt)
    {
        ArgumentNullException.ThrowIfNull(session);
        float safeDt = Math.Clamp(dt, 0f, 0.1f);
        uint? localNetId = session.LocalJoinInfo?.NetId;

        foreach (var kv in session.PlayerStates)
        {
            uint netId = kv.Key;
            if (localNetId.HasValue && netId == localNetId.Value)
                continue;

            var s = kv.Value;
            string name = session.PlayerNames.TryGetValue(netId, out var display) && !string.IsNullOrWhiteSpace(display)
                ? display
                : $"Player#{netId}";

            if (!_avatars.TryGetValue(netId, out var avatar))
            {
                var initPos = new Vector3(s.X ?? 0f, s.Y ?? 0f, s.Z ?? 0f);
                avatar = new RemotePlayerAvatarState
                {
                    NetId = netId,
                    DisplayName = name,
                    Position = initPos,
                    TargetPosition = initPos,
                    Yaw = s.Yaw ?? 0f,
                    TargetYaw = s.Yaw ?? 0f,
                    Pitch = s.Pitch ?? 0f,
                    TargetPitch = s.Pitch ?? 0f,
                    IsGrounded = ((s.Flags ?? 0) & 1) != 0,
                };
                _avatars[netId] = avatar;
                continue;
            }

            avatar.DisplayName = name;
            var prevTarget = avatar.TargetPosition;
            var nextTarget = new Vector3(
                s.X ?? prevTarget.X,
                s.Y ?? prevTarget.Y,
                s.Z ?? prevTarget.Z);
            avatar.TargetPosition = nextTarget;
            avatar.TargetYaw = s.Yaw ?? avatar.TargetYaw;
            avatar.TargetPitch = s.Pitch ?? avatar.TargetPitch;
            avatar.IsGrounded = ((s.Flags ?? 0) & 1) != 0;

            float distSq = Vector3.DistanceSquared(avatar.Position, nextTarget);
            if (distSq > 64f)
            {
                avatar.Position = nextTarget;
                avatar.Yaw = avatar.TargetYaw;
                avatar.Pitch = avatar.TargetPitch;
            }
            else if (safeDt > 0f)
            {
                float alpha = 1f - MathF.Exp(-14f * safeDt);
                var prevPos = avatar.Position;
                avatar.Position = Vector3.Lerp(prevPos, nextTarget, alpha);
                avatar.Yaw = LerpAngleRad(avatar.Yaw, avatar.TargetYaw, alpha);
                avatar.Pitch = avatar.Pitch + ((avatar.TargetPitch - avatar.Pitch) * alpha);

                float horizDist = new Vector2(avatar.Position.X - prevPos.X, avatar.Position.Z - prevPos.Z).Length();
                float instSpeed = horizDist / MathF.Max(safeDt, 0.001f);
                avatar.MoveSpeed = avatar.MoveSpeed + ((instSpeed - avatar.MoveSpeed) * Math.Clamp(safeDt * 12f, 0f, 1f));
                if (avatar.MoveSpeed > 0.15f)
                    avatar.WalkPhase += MathF.Min(avatar.MoveSpeed, 12f) * safeDt * 1.9f;
            }
        }

        _pruneScratch.Clear();
        foreach (uint netId in _avatars.Keys)
        {
            if (!session.PlayerStates.ContainsKey(netId) || (localNetId.HasValue && netId == localNetId.Value))
                _pruneScratch.Add(netId);
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
            _avatars.Remove(_pruneScratch[i]);
    }

    public void Clear() => _avatars.Clear();

    public void Draw3D()
    {
        if (!Raylib.IsWindowReady() || _avatars.Count == 0)
            return;

        foreach (var avatar in _avatars.Values)
            DrawBlockyAvatar(avatar);
    }

    public void DrawNametags2D(Camera3D camera, float maxDistance = 48f)
    {
        if (!Raylib.IsWindowReady() || _avatars.Count == 0)
            return;

        var forward = Vector3.Normalize(camera.Target - camera.Position);
        float maxDistSq = maxDistance * maxDistance;

        foreach (var avatar in _avatars.Values)
        {
            var headAnchor = avatar.Position + new Vector3(0f, 2.08f, 0f);
            var delta = headAnchor - camera.Position;
            if (delta.LengthSquared() > maxDistSq)
                continue;
            if (Vector3.Dot(delta, forward) <= 0.1f)
                continue;

            var screenPos = Raylib.GetWorldToScreen(headAnchor, camera);
            if (!float.IsFinite(screenPos.X) || !float.IsFinite(screenPos.Y))
                continue;

            int fontSize = 15;
            int tw = Raylib.MeasureText(avatar.DisplayName, fontSize);
            int padX = 7;
            int boxW = tw + (padX * 2);
            int boxH = 22;
            int rx = (int)MathF.Round(screenPos.X - (boxW * 0.5f));
            int ry = (int)MathF.Round(screenPos.Y - boxH);

            Raylib.DrawRectangle(rx, ry, boxW, boxH, new Color(12, 16, 24, 185));
            Raylib.DrawRectangleLines(rx, ry, boxW, boxH, new Color(90, 175, 245, 160));
            Raylib.DrawText(avatar.DisplayName, rx + padX, ry + 3, fontSize, Color.RayWhite);
        }
    }

    private static void DrawBlockyAvatar(RemotePlayerAvatarState avatar)
    {
        Color shirt = ShirtPalette[avatar.NetId % (uint)ShirtPalette.Length];
        float yawDeg = -avatar.Yaw * (180f / MathF.PI);
        float pitchDeg = Math.Clamp(avatar.Pitch * (180f / MathF.PI), -75f, 75f);

        float swingAmp = Math.Clamp(avatar.MoveSpeed / 5.5f, 0f, 1f) * 38f;
        float legSwing = MathF.Sin(avatar.WalkPhase) * swingAmp;
        float armSwing = -legSwing * 0.85f;

        Rlgl.PushMatrix();
        Rlgl.Translatef(avatar.Position.X, avatar.Position.Y, avatar.Position.Z);
        Rlgl.Rotatef(yawDeg, 0f, 1f, 0f);

        // Legs (hip pivot at Y = 0.64; total leg height = 0.64)
        DrawLimb(zOffset: -0.115f, pivotY: 0.64f, rotZDeg: legSwing, upperColor: PantsColor, upperH: 0.50f, lowerColor: ShoeColor, lowerH: 0.14f, widthX: 0.21f, widthZ: 0.21f);
        DrawLimb(zOffset: 0.115f, pivotY: 0.64f, rotZDeg: -legSwing, upperColor: PantsColor, upperH: 0.50f, lowerColor: ShoeColor, lowerH: 0.14f, widthX: 0.21f, widthZ: 0.21f);

        // Torso (Y = 0.64 .. 1.30)
        Raylib.DrawCube(new Vector3(0f, 0.97f, 0f), 0.24f, 0.66f, 0.46f, shirt);
        Raylib.DrawCubeWires(new Vector3(0f, 0.97f, 0f), 0.242f, 0.662f, 0.462f, new Color(20, 24, 34, 150));

        // Arms (shoulder pivot at Y = 1.26)
        DrawLimb(zOffset: -0.34f, pivotY: 1.26f, rotZDeg: armSwing, upperColor: shirt, upperH: 0.30f, lowerColor: SkinColor, lowerH: 0.32f, widthX: 0.20f, widthZ: 0.20f);
        DrawLimb(zOffset: 0.34f, pivotY: 1.26f, rotZDeg: -armSwing, upperColor: shirt, upperH: 0.30f, lowerColor: SkinColor, lowerH: 0.32f, widthX: 0.20f, widthZ: 0.20f);

        // Head (neck pivot at Y = 1.30; +X is forward look direction)
        Rlgl.PushMatrix();
        Rlgl.Translatef(0f, 1.30f, 0f);
        Rlgl.Rotatef(pitchDeg, 0f, 0f, 1f);
        Raylib.DrawCube(new Vector3(0f, 0.23f, 0f), 0.44f, 0.44f, 0.44f, SkinColor);
        // Hair cap & back
        Raylib.DrawCube(new Vector3(0f, 0.41f, 0f), 0.455f, 0.11f, 0.455f, HairColor);
        Raylib.DrawCube(new Vector3(-0.18f, 0.24f, 0f), 0.10f, 0.40f, 0.45f, HairColor);
        // Eyes on +X face
        Raylib.DrawCube(new Vector3(0.222f, 0.25f, -0.095f), 0.015f, 0.06f, 0.08f, EyeWhite);
        Raylib.DrawCube(new Vector3(0.225f, 0.25f, -0.080f), 0.016f, 0.05f, 0.045f, EyePupil);
        Raylib.DrawCube(new Vector3(0.222f, 0.25f, 0.095f), 0.015f, 0.06f, 0.08f, EyeWhite);
        Raylib.DrawCube(new Vector3(0.225f, 0.25f, 0.080f), 0.016f, 0.05f, 0.045f, EyePupil);
        Raylib.DrawCubeWires(new Vector3(0f, 0.23f, 0f), 0.444f, 0.444f, 0.444f, new Color(20, 24, 34, 150));
        Rlgl.PopMatrix();

        Rlgl.PopMatrix();
    }

    private static void DrawLimb(
        float zOffset,
        float pivotY,
        float rotZDeg,
        Color upperColor,
        float upperH,
        Color lowerColor,
        float lowerH,
        float widthX,
        float widthZ)
    {
        Rlgl.PushMatrix();
        Rlgl.Translatef(0f, pivotY, zOffset);
        Rlgl.Rotatef(rotZDeg, 0f, 0f, 1f);
        Raylib.DrawCube(new Vector3(0f, -upperH * 0.5f, 0f), widthX, upperH, widthZ, upperColor);
        Raylib.DrawCube(new Vector3(0f, -upperH - (lowerH * 0.5f), 0f), widthX, lowerH, widthZ, lowerColor);
        Rlgl.PopMatrix();
    }

    private static float LerpAngleRad(float from, float to, float t)
    {
        float diff = (to - from) % MathF.Tau;
        if (diff > MathF.PI) diff -= MathF.Tau;
        if (diff < -MathF.PI) diff += MathF.Tau;
        return from + (diff * t);
    }
}
