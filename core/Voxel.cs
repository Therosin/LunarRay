using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;

using System.Numerics;
using static Raylib_cs.Raylib;

namespace LunarRay.Core
{
    /// <summary>
    /// Simple strongly-typed storage for voxel specific data.
    /// Provides TryGet / GetOrDefault and enumeration over entries.
    /// </summary>
    public sealed class VoxelData<T> : IEnumerable<KeyValuePair<string, T>>
    {
        private readonly Dictionary<string, T> _data;

        public VoxelData()
        {
            _data = new Dictionary<string, T>(StringComparer.Ordinal);
        }

        public int Count => _data.Count;

        public void Set(string key, T value) => _data[key] = value;

        // Return a nullable out parameter so callers can observe missing/nullable values
        public bool TryGet(string key, out T? value)
        {
            if (_data.TryGetValue(key, out var v))
            {
                value = v;
                return true;
            }
            value = default;
            return false;
        }

        /// <summary>
        /// Returns the value if present, otherwise default(T).
        /// </summary>
        public T? GetOrDefault(string key) => _data.TryGetValue(key, out var v) ? v : default;

        public bool Remove(string key) => _data.Remove(key);

        public bool ContainsKey(string key) => _data.ContainsKey(key);

        public void Clear() => _data.Clear();

        public IReadOnlyDictionary<string, T> AsReadOnly() => new ReadOnlyDictionary<string, T>(_data);

        public IEnumerator<KeyValuePair<string, T>> GetEnumerator() => _data.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class Voxel<T>
    {
        public enum VoxelCorners
        {
            TopLeftFront = 0,
            TopRightFront = 1,
            BottomLeftFront = 2,
            BottomRightFront = 3,
            TopLeftBack = 4,
            TopRightBack = 5,
            BottomLeftBack = 6,
            BottomRightBack = 7
        }

        public enum VoxelFace
        {
            Top = 0,
            Bottom = 1,
            Left = 2,
            Right = 3,
            Front = 4,
            Back = 5
        }

        public enum VoxelDirection
        {
            North,
            South,
            East,
            West,
            Up,
            Down
        }

        /// <summary>Voxel identifier.</summary>
        public int ID { get; }

        /// <summary>Human-readable name.</summary>
        public string Name { get; }

        // Small fixed-size array for materials: index by (int)face. Faster than a dictionary.
        // Null means "no material set".
        private readonly string?[] _materials = new string?[6];

        // corner positions indexed by (int)VoxelCorners.
        private readonly Vector3?[] _cornerPositions = new Vector3?[8];

        private readonly VoxelData<T> _data;

        public bool IsTransparent { get; internal set; } = false;

        #region static face/corner mappings (cached — no allocations)
        private static readonly VoxelCorners[][] s_faceCorners =
        {
        new[] { VoxelCorners.TopLeftFront, VoxelCorners.TopRightFront, VoxelCorners.TopRightBack, VoxelCorners.TopLeftBack },
        new[] { VoxelCorners.BottomLeftFront, VoxelCorners.BottomRightFront, VoxelCorners.BottomRightBack, VoxelCorners.BottomLeftBack },
        new[] { VoxelCorners.TopLeftFront, VoxelCorners.BottomLeftFront, VoxelCorners.BottomLeftBack, VoxelCorners.TopLeftBack },
        new[] { VoxelCorners.TopRightFront, VoxelCorners.BottomRightFront, VoxelCorners.BottomRightBack, VoxelCorners.TopRightBack },
        new[] { VoxelCorners.TopLeftFront, VoxelCorners.TopRightFront, VoxelCorners.BottomRightFront, VoxelCorners.BottomLeftFront },
        new[] { VoxelCorners.TopLeftBack, VoxelCorners.TopRightBack, VoxelCorners.BottomRightBack, VoxelCorners.BottomLeftBack }
    };

        private static readonly (int axis, int sign)[] s_faceAxisSign =
        {
        (1, +1), // Top -> Y +
        (1, -1), // Bottom -> Y -
        (0, -1), // Left -> X -
        (0, +1), // Right -> X +
        (2, +1), // Front -> Z +
        (2, -1)  // Back -> Z -
    };
        #endregion

        public Voxel(int id, string name, VoxelData<T>? data = null)
        {
            ID = id;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            _data = data ?? new VoxelData<T>();
        }

        public override string ToString() => $"Voxel(ID: {ID}, Name: {Name})";

        #region Materials (array-backed)
        /// <summary>Set material for a specific face (null clears).</summary>
        public void SetMaterial(VoxelFace face, string? material) => _materials[(int)face] = material;

        /// <summary>Try get material; returns false if none set.</summary>
        public bool TryGetMaterial(VoxelFace face, out string? material)
        {
            material = _materials[(int)face];
            return material is not null;
        }

        /// <summary>Get material or null if missing.</summary>
        public string? GetMaterial(VoxelFace face) => _materials[(int)face];

        /// <summary>
        /// Creates a read-only dictionary of currently-set materials.
        /// This allocates on demand — use GetMaterial/TryGetMaterial for hot paths.
        /// </summary>
        public IReadOnlyDictionary<VoxelFace, string> GetMaterialsDictionary()
        {
            var dict = new Dictionary<VoxelFace, string>(6);
            for (int i = 0; i < _materials.Length; i++)
            {
                var m = _materials[i];
                if (m is not null)
                    dict[(VoxelFace)i] = m;
            }
            return new ReadOnlyDictionary<VoxelFace, string>(dict);
        }
        #endregion

        #region Corners
        /// <summary>
        /// Indexer for corner positions. Get/set by corner enum.
        /// </summary>
        public Vector3? this[VoxelCorners corner]
        {
            get => _cornerPositions[(int)corner];
            set => _cornerPositions[(int)corner] = value;
        }

        public void SetCornerPosition(VoxelCorners corner, Vector3 position) => _cornerPositions[(int)corner] = position;

        public bool TryGetCornerPosition(VoxelCorners corner, out Vector3? position)
        {
            position = _cornerPositions[(int)corner];
            return position is not null;
        }

        /// <summary>Return a corner value or fallback to provided default.</summary>
        public Vector3 GetCornerOrDefault(VoxelCorners corner, Vector3 fallback) =>
            _cornerPositions[(int)corner] ?? fallback;

        /// <summary>
        /// Returns the 4 corners (in consistent order) for a face without allocating a new collection.
        /// Caller receives an array reference — do not modify the returned array.
        /// </summary>
        public IReadOnlyList<VoxelCorners> GetFaceCorners(VoxelFace face) => s_faceCorners[(int)face];

        /// <summary>
        /// Ensure a corner has a value; if missing it'll be set to the provided initializer.
        /// </summary>
        public void EnsureCornerExists(VoxelCorners corner, Func<Vector3> initializer)
        {
            var idx = (int)corner;
            if (_cornerPositions[idx] is null)
                _cornerPositions[idx] = initializer();
        }

        /// <summary>
        /// Convenience: initialize voxel corners as a unit cube (origin is minimum corner).
        /// The cube spans [origin, origin + Vector3.One * size].
        /// </summary>
        public void InitializeAsUnitCube(Vector3 origin, float size = 1f)
        {
            var o = origin;
            var s = size;
            // front = +Z, back = -Z (we'll treat front as origin.Z)
            _cornerPositions[(int)VoxelCorners.TopLeftFront] = new Vector3(o.X, o.Y + s, o.Z + s);
            _cornerPositions[(int)VoxelCorners.TopRightFront] = new Vector3(o.X + s, o.Y + s, o.Z + s);
            _cornerPositions[(int)VoxelCorners.BottomLeftFront] = new Vector3(o.X, o.Y, o.Z + s);
            _cornerPositions[(int)VoxelCorners.BottomRightFront] = new Vector3(o.X + s, o.Y, o.Z + s);

            _cornerPositions[(int)VoxelCorners.TopLeftBack] = new Vector3(o.X, o.Y + s, o.Z);
            _cornerPositions[(int)VoxelCorners.TopRightBack] = new Vector3(o.X + s, o.Y + s, o.Z);
            _cornerPositions[(int)VoxelCorners.BottomLeftBack] = new Vector3(o.X, o.Y, o.Z);
            _cornerPositions[(int)VoxelCorners.BottomRightBack] = new Vector3(o.X + s, o.Y, o.Z);
        }
        #endregion

        /// <summary>
        /// Pushes all corner positions of the given face along that face's axis by distance.
        /// Positive distance pushes in the face's outward direction (Top => +Y, Front => +Z, Right => +X).
        /// </summary>
        public void PushFace(VoxelFace face, float distance)
        {
            var corners = s_faceCorners[(int)face];
            var (axis, sign) = s_faceAxisSign[(int)face];
            var delta = distance * sign;

            for (int i = 0; i < corners.Length; i++)
            {
                var idx = (int)corners[i];
                var pos = _cornerPositions[idx];
                if (pos is null) continue;

                var p = pos.Value;
                switch (axis)
                {
                    case 0: p.X += delta; break;
                    case 1: p.Y += delta; break;
                    case 2: p.Z += delta; break;
                }
                _cornerPositions[idx] = p;
            }
        }

        /// <summary>
        /// Make a shallow clone: corners array copied, materials copied, voxel data shallow-referenced.
        /// Use when you need separate geometry objects quickly.
        /// </summary>
        public Voxel<T> CloneShallow()
        {
            var clone = new Voxel<T>(ID, Name, _data);
            // copy materials
            for (int i = 0; i < _materials.Length; i++) clone._materials[i] = _materials[i];
            // copy corner positions
            for (int i = 0; i < _cornerPositions.Length; i++) clone._cornerPositions[i] = _cornerPositions[i];
            clone.IsTransparent = IsTransparent;
            return clone;
        }
    }
}
