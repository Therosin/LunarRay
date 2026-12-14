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
using LunarRay.Lua;
using MoonSharp.Interpreter;
using System.Text.Json;

namespace LunarRay.Core.Networking;

public sealed partial class ServerWorldHost
{
    public sealed record InteractRequest(string EntityId);
    public sealed record ActionResponse(bool Ok, string? Error);

    private string HandleInteractRequest(NetMessage message, string json)
    {
        if (!_players.TryGetValue(message.SenderPeerId, out var session) || !session.IsClientReady)
            return JsonSerializer.Serialize(new ActionResponse(false, "Player is not ready."), JsonOpts);
        InteractRequest? request;
        try { request = JsonSerializer.Deserialize<InteractRequest>(json, JsonOpts); }
        catch { request = null; }
        if (request is null || string.IsNullOrWhiteSpace(request.EntityId))
            return JsonSerializer.Serialize(new ActionResponse(false, "Invalid interaction request."), JsonOpts);
        var target = EntityManager.Get(request.EntityId);
        if (target is null || Vector3.DistanceSquared(session.Node.Position, target.Position) > _settings.EditReach * _settings.EditReach)
            return JsonSerializer.Serialize(new ActionResponse(false, "Target is missing or out of reach."), JsonOpts);
        var context = PlayerEvent(session);
        context.Set("entityId", DynValue.NewString(target.EntityId));
        if (!EmitServerEvent("player.before_interact", context, decision: true))
            return JsonSerializer.Serialize(new ActionResponse(false, context.Get("reason").CastToString() ?? "Interaction rejected."), JsonOpts);
        if (!ReferenceEquals(EntityManager.Get(target.EntityId), target)
            || Vector3.DistanceSquared(session.Node.Position, target.Position) > _settings.EditReach * _settings.EditReach)
            return JsonSerializer.Serialize(new ActionResponse(false, "Target changed or moved out of reach."), JsonOpts);
        bool ok = EntityManager.Interact(target.EntityId, session.ActorId, out string? error);
        if (ok) EmitServerEvent("player.interacted", context);
        return JsonSerializer.Serialize(new ActionResponse(ok, error), JsonOpts);
    }

    private readonly SortedDictionary<int, (string Event, string Owner, DynValue Handler)> _serverHandlers = new();
    private int _nextServerHandler;
    private bool _disposing;

    [LuaBindingGroup("Server")]
    [LuaBinding("Server.On", "name:string;handler:function;owner?:string", "integer", "Subscribe in registration order. Decision handlers set cancel and reason.")]
    [LuaBinding("Server.Off", "id:integer", "boolean", "Remove a server subscription.")]
    [LuaBinding("Server.ClearOwner", "owner:string", "void", "Remove subscriptions before reloading a module.")]
    [LuaBinding("Server.GetPlayers", "", "ServerPlayerHandle[]", "Get connected players.")]
    [LuaBinding("Server.GetPlayer", "actorId:string", "ServerPlayerHandle|nil", "Find a connected player by actor ID.")]
    [LuaBinding("Server.GetPlayerByPeer", "peerId:integer", "ServerPlayerHandle|nil", "Resolve authenticated RPC/channel sender to a connected player.")]
    [LuaBinding("Server.Dispatch", "name:string;context:table;decision?:boolean", "boolean", "Dispatch a game.* event; decision errors/cancellation return false.")]
    [LuaBindingType(typeof(ServerPlayerHandle))]
    private void BindServerLua()
    {
        BindServerCommands();
        Lua.RegisterType<ServerPlayerHandle>();
        Lua.RegisterFunction("Server.GetPlayerByPeer", new Func<long, ServerPlayerHandle?>(peer =>
            _players.TryGetValue(peer, out var player) ? new ServerPlayerHandle(this, player) : null));
        Lua.RegisterFunction("Server.Dispatch", new Func<string, Table, bool?, bool>((name, context, decision) =>
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith("game.", StringComparison.Ordinal))
                throw new ScriptRuntimeException("Custom events must use the game. prefix.");
            if (context is null) throw new ScriptRuntimeException("Server.Dispatch requires a context table.");
            return EmitServerEvent(name, context, decision ?? false);
        }));
        Lua.RegisterFunction("Server.On", new Func<string, DynValue, string?, int>((name, handler, owner) =>
        {
            if (string.IsNullOrWhiteSpace(name) || handler.Type != DataType.Function)
                throw new ScriptRuntimeException("Server.On requires an event name and function.");
            int id = ++_nextServerHandler;
            _serverHandlers.Add(id, (name, owner ?? "", handler));
            return id;
        }));
        Lua.RegisterFunction("Server.Off", new Func<int, bool>(id => _serverHandlers.Remove(id)));
        Lua.RegisterFunction("Server.ClearOwner", new Action<string>(owner =>
        {
            foreach (string command in _commands.Where(p => p.Value.Owner == owner).Select(p => p.Key).ToArray())
                _commands.Remove(command);
            foreach (int id in _serverHandlers.Where(p => p.Value.Owner == owner).Select(p => p.Key).ToArray())
                _serverHandlers.Remove(id);
        }));
        Lua.RegisterFunction("Server.GetPlayer", new Func<string, ServerPlayerHandle?>(actorId =>
        {
            string normalized = (actorId ?? string.Empty).Trim();
            var session = _players.Values.FirstOrDefault(p =>
                string.Equals(p.ActorId, normalized, StringComparison.OrdinalIgnoreCase));
            return session is null ? null : new ServerPlayerHandle(this, session);
        }));
        Lua.RegisterFunction("Server.GetPlayers", new Func<Table>(() =>
        {
            var table = new Table(Lua.Global.Script);
            foreach (var session in _players.Values.OrderBy(p => p.PeerId))
                table.Append(DynValue.FromObject(Lua.Global.Script, new ServerPlayerHandle(this, session)));
            return table;
        }));
    }

    private Table ServerEvent(string key, object value)
    {
        var table = new Table(Lua.Global.Script);
        table.Set(key, DynValue.FromObject(Lua.Global.Script, value));
        return table;
    }

    private Table PlayerEvent(ServerPlayerSession session, float? dt = null)
    {
        var table = ServerEvent("player", new ServerPlayerHandle(this, session));
        table.Set("actorId", DynValue.NewString(session.ActorId));
        table.Set("peerId", DynValue.NewNumber(session.PeerId));
        if (dt.HasValue) table.Set("dt", DynValue.NewNumber(dt.Value));
        return table;
    }

    private bool EmitServerEvent(string name, Table context, bool decision = false)
    {
        foreach (var entry in _serverHandlers.Where(p => p.Value.Event == name).ToArray())
        {
            if (entry.Value.Event != name) continue;
            try { Lua.Global.Script.Call(entry.Value.Handler, DynValue.NewTable(context)); }
            catch (Exception ex)
            {
                _logger.LogError($"Server event '{name}' owner '{entry.Value.Owner}' failed: {ex.Message}");
                if (decision) return false;
            }
            if (decision && context.Get("cancel").CastToBool()) return false;
        }
        return true;
    }

    [MoonSharpUserData]
    public sealed class ServerPlayerHandle
    {
        private readonly ServerWorldHost _host;
        private readonly long _peerId;
        private readonly ServerPlayerSession _session;
        internal ServerPlayerHandle(ServerWorldHost host, ServerPlayerSession session)
        { _host = host; _peerId = session.PeerId; _session = session; }
        private ServerPlayerSession Session => IsValid()
            ? _session : throw new ScriptRuntimeException("Player is no longer connected.");
        public bool IsValid() => !_host._disposed && _host._players.TryGetValue(_peerId, out var current)
            && ReferenceEquals(current, _session);
        public void Disconnect(string reason)
        {
            _ = Session;
            LuaMainThread.Post(() =>
            {
                if (!IsValid()) return;
                _host._transport.DisconnectPeer(_peerId, reason);
                _host.HandlePeerDisconnected(_peerId);
            });
        }
        public string GetActorId() => Session.ActorId;
        public string GetPlayerId() => Session.PlayerId;
        public string GetName() => Session.DisplayName;
        public long GetPeerId() => _peerId;
        public uint GetNetId() => Session.NetId;
        public bool IsReady() => Session.IsClientReady;
        public bool IsGrounded() => Session.Node.IsGrounded;
        public Table GetVelocity() => VectorTable(Session.Node.Velocity);
        public Table GetLookDirection() => VectorTable(Session.Node.GetLookDirection());
        public Table GetInput()
        {
            var session = Session;
            var input = session.IsStepping ? session.StepInput : session.ReceivedLatestInput;
            bool fresh = input is not null && (session.IsStepping || session.TimeSinceLastInputSec <= StaleInputTimeoutSec);
            var table = new Table(_host.Lua.Global.Script);
            table.Set("forward", DynValue.NewNumber(fresh ? Math.Clamp(input!.MoveForward, -1f, 1f) : 0));
            table.Set("right", DynValue.NewNumber(fresh ? Math.Clamp(input!.MoveRight, -1f, 1f) : 0));
            table.Set("jump", DynValue.NewBoolean(fresh && input!.Jump));
            table.Set("sprint", DynValue.NewBoolean(fresh && input!.Sprint));
            table.Set("crouch", DynValue.NewBoolean(fresh && input!.Crouch));
            return table;
        }

        private Table VectorTable(Vector3 position)
        {
            var table = new Table(_host.Lua.Global.Script);
            table.Set("x", DynValue.NewNumber(position.X));
            table.Set("y", DynValue.NewNumber(position.Y));
            table.Set("z", DynValue.NewNumber(position.Z));
            return table;
        }
        public void ConfigureMovement(float walkSpeed, float sprintMultiplier, float jumpHeight, float gravity)
        {
            if (!float.IsFinite(walkSpeed) || !float.IsFinite(sprintMultiplier)
                || !float.IsFinite(jumpHeight) || !float.IsFinite(gravity)
                || walkSpeed < 0 || sprintMultiplier < 0 || jumpHeight < 0 || gravity <= 0)
                throw new ScriptRuntimeException("Movement requires finite nonnegative speeds/heights and positive gravity.");
            var node = Session.Node;
            node.WalkSpeed = walkSpeed;
            node.SprintMultiplier = sprintMultiplier;
            node.JumpHeight = jumpHeight;
            node.Gravity = gravity;
        }
        public Table GetPosition()
        {
            return VectorTable(Session.Node.Position);
        }
        public void Teleport(float x, float y, float z)
        {
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                throw new ScriptRuntimeException("Teleport coordinates must be finite.");
            var session = Session;
            session.Node.Position = new Vector3(x, y, z);
            session.Node.Velocity = Vector3.Zero;
            session.PendingJump = false;
            session.LastSyncedState = null;
        }

        // Gameplay resources mirrored from Core.Stamina / Core.Stats. The
        // controller simulates stamina; these let the authority follow it.
        public float GetStamina() => Session.Node.Stamina;
        public float GetMaxStamina() => Session.Node.MaxStamina;

        /// <summary>Restores stamina to the current cap (respawn).</summary>
        public void RefillStamina() => Session.Node.Stamina = Session.Node.MaxStamina;
        public void ConfigureResources(float maxStamina, float staminaRegen, float moveSpeedScale, float jumpHeightScale)
        {
            if (!float.IsFinite(maxStamina) || !float.IsFinite(staminaRegen)
                || !float.IsFinite(moveSpeedScale) || !float.IsFinite(jumpHeightScale))
                throw new ScriptRuntimeException("Resource configuration must be finite.");
            var node = Session.Node;
            node.MaxStamina = Math.Clamp(maxStamina, 1f, 10000f);
            node.StaminaRegen = Math.Clamp(staminaRegen, 0f, 1000f);
            node.MoveSpeedScale = Math.Clamp(moveSpeedScale, 0.1f, 10f);
            node.JumpHeightScale = Math.Clamp(jumpHeightScale, 0.1f, 10f);
            if (node.Stamina > node.MaxStamina) node.Stamina = node.MaxStamina;
        }
    }
}
