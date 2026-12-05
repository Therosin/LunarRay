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

using Raylib_cs;
using System.Numerics;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

[MoonSharpUserData]
public class Node3D : Node
{
    public Vector3 Position { get; set; } = Vector3.Zero;
    public Vector3 RotationEulerDeg { get; set; } = Vector3.Zero;
    public Vector3 Scale { get; set; } = Vector3.One;

    private Mesh? _mesh;            // static path (via Model)
    private Model? _model;

    private Mesh? _dynMesh;         // dynamic path (draw Mesh + Material)
    private Material? _dynMaterial;
    private bool _ownsDynMaterial;
    private bool _useDynamic;

    public bool HasGeometry => _mesh.HasValue || _dynMesh.HasValue;

    public Node3D() { }

    public void SetModelFromMesh(Mesh mesh)
    {
        ReleaseResources();

        _mesh = mesh;
        _model = Raylib.LoadModelFromMesh(mesh);
        _useDynamic = false;
    }

    /// <summary>
    /// Draw this node's model. Assumes caller has begun 3D mode.
    /// </summary>
    public virtual void Draw3D()
    {
        if (!Visible) return;

        if (_useDynamic && _dynMesh.HasValue && _dynMaterial.HasValue)
        {
            var transform = BuildTransform();
            Raylib.DrawMesh(_dynMesh.Value, _dynMaterial.Value, transform);
            return;
        }

        if (_model.HasValue)
        {
            var axis = Vector3.UnitY;
            Raylib.DrawModelEx(_model.Value, Position, axis, RotationEulerDeg.Y, Scale, Color.White);
        }
    }

    public void AttachDynamicMesh(Mesh mesh, Material? material = null)
    {
        // Switch to dynamic mode; release any previous mesh and owned material (never free shared cached materials).
        if (_model.HasValue) { Raylib.UnloadModel(_model.Value); _model = null; }
        if (_mesh.HasValue) { Raylib.UnloadMesh(_mesh.Value); _mesh = null; }
        if (_dynMesh.HasValue) { Raylib.UnloadMesh(_dynMesh.Value); _dynMesh = null; }
        if (_ownsDynMaterial && _dynMaterial.HasValue)
        {
            Raylib.UnloadMaterial(_dynMaterial.Value);
            _dynMaterial = null;
            _ownsDynMaterial = false;
        }

        _dynMesh = mesh;
        if (material.HasValue)
        {
            _dynMaterial = material.Value;
            _ownsDynMaterial = false;
        }
        else
        {
            _dynMaterial = Raylib.LoadMaterialDefault();
            _ownsDynMaterial = true;
        }

        _useDynamic = true;
    }

    private Matrix4x4 BuildTransform()
    {
        if (Position == Vector3.Zero && RotationEulerDeg == Vector3.Zero && Scale == Vector3.One)
            return Matrix4x4.Identity;

        static float Deg2Rad(float d) => d * (MathF.PI / 180f);
        var rot = Quaternion.CreateFromYawPitchRoll(
            Deg2Rad(RotationEulerDeg.Y),
            Deg2Rad(RotationEulerDeg.X),
            Deg2Rad(RotationEulerDeg.Z));

        // System.Numerics.Matrix4x4 uses row-vector multiplication (S * R * T),
        // and Raylib-cs DrawMesh expects column-major transpose (Matrix4x4.Transpose).
        var srt = Matrix4x4.CreateScale(Scale)
                * Matrix4x4.CreateFromQuaternion(rot)
                * Matrix4x4.CreateTranslation(Position);
        return Matrix4x4.Transpose(srt);
    }

    public virtual void Unload()
    {
        ReleaseResources();
    }

    private void ReleaseResources()
    {
        if (_model.HasValue) { Raylib.UnloadModel(_model.Value); _model = null; }
        if (_mesh.HasValue) { Raylib.UnloadMesh(_mesh.Value); _mesh = null; }
        if (_dynMesh.HasValue) { Raylib.UnloadMesh(_dynMesh.Value); _dynMesh = null; }
        if (_ownsDynMaterial && _dynMaterial.HasValue)
        {
            Raylib.UnloadMaterial(_dynMaterial.Value);
        }
        _dynMaterial = null;
        _ownsDynMaterial = false;
    }

    protected override void OnDrawInternal(float dt)
    {
        Draw3D();
        base.OnDrawInternal(dt);
    }

    protected override void OnDestroyInternal()
    {
        ReleaseResources();
        base.OnDestroyInternal();
    }
}
