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

using LunarRay.Core.World.Content;
using Raylib_cs;

namespace LunarRay.Core.World;

/// <summary>
/// Runtime GPU texture atlas packing composited 32x32 voxel face tiles into 64x64 wrap-padded slots
/// (16px periodic border padding on every side inside a 1024x1024 Texture2D = 256 tile slots).
/// Paired with explicit textureGrad() sampling in TerrainLightingShader, this provides
/// GL_TEXTURE_2D_ARRAY-grade tiling with mipmaps & anisotropic filtering, zero seam bleeding,
/// and 1 batched draw call per chunk pass.
/// </summary>
public sealed class TerrainTextureAtlas : IDisposable
{
    public const int TileSize = 32;
    public const int PadPixels = 16;
    public const int SlotSize = TileSize + (PadPixels * 2); // 64x64 per padded slot
    public const int GridDim = 16;                          // 16x16 = 256 tile slots
    public const int AtlasSize = GridDim * SlotSize;        // 1024x1024 RGBA8 (~4 MiB VRAM)
    public const int MaxTiles = GridDim * GridDim;

    private readonly Dictionary<string, int> _tileIndexByKey = new(StringComparer.Ordinal);
    private readonly byte[] _atlasRgba = new byte[AtlasSize * AtlasSize * 4];
    private readonly byte[] _slotUpload = new byte[SlotSize * SlotSize * 4];
    private Texture2D _texture;
    private int _uploadedSlots;
    private bool _mipmapsEnabled = true;
    private TextureFilter _filterMode = TextureFilter.Anisotropic4X;
    private int _nextSlot;

    public int TileCount => _nextSlot;
    public bool IsReady => _texture.Id > 0;
    public Texture2D Texture => _texture;

    public bool TryGetTileIndex(string materialKey, out int tileIndex)
        => _tileIndexByKey.TryGetValue(materialKey, out tileIndex);

    /// <summary>
    /// Resolves (or allocates and composites) a material key into a stable 0..255 atlas tile slot.
    /// Marks the GPU atlas dirty so FlushToGpu() uploads the updated atlas cleanly before drawing.
    /// </summary>
    public bool TryGetOrAddTile(
        string materialKey,
        LayeredTextureCompositor compositor,
        WorldContentRegistry? registry,
        out int tileIndex)
    {
        if (_tileIndexByKey.TryGetValue(materialKey, out tileIndex))
            return true;

        if (_nextSlot >= MaxTiles)
        {
            tileIndex = 0;
            return false;
        }

        if (!compositor.TryComposeTileRgba32(materialKey, registry, TileSize, out var tileRgba))
        {
            tileIndex = 0;
            return false;
        }

        tileIndex = AllocateSlot(materialKey, tileRgba);
        return true;
    }

    /// <summary>
    /// Allocates a slot directly from a 32x32 RGBA8 pixel buffer (also used by unit tests).
    /// </summary>
    public int AllocateSlot(string materialKey, ReadOnlySpan<byte> tileRgba32x32)
    {
        if (_tileIndexByKey.TryGetValue(materialKey, out int existing))
            return existing;

        if (_nextSlot >= MaxTiles)
            throw new InvalidOperationException($"TerrainTextureAtlas capacity ({MaxTiles} tiles) exceeded.");
        if (tileRgba32x32.Length != TileSize * TileSize * 4)
            throw new ArgumentException($"Expected {TileSize * TileSize * 4} RGBA bytes for {TileSize}x{TileSize} tile.", nameof(tileRgba32x32));

        int slot = _nextSlot++;
        _tileIndexByKey[materialKey] = slot;
        WriteWrappedSlot(slot, tileRgba32x32);
        return slot;
    }

    public unsafe void FlushToGpu(bool generateMipmaps, TextureFilter filterMode)
    {
        if (!Raylib.IsWindowReady())
            return;

        bool mipmapsChanged = _mipmapsEnabled != generateMipmaps;
        bool settingsChanged = mipmapsChanged || _filterMode != filterMode;
        bool pixelsChanged = _uploadedSlots != _nextSlot;
        if (!pixelsChanged && _texture.Id > 0 && !settingsChanged)
            return;

        bool createTexture = _texture.Id == 0 || _filterMode != filterMode || (mipmapsChanged && !generateMipmaps);
        if (createTexture)
        {
            Texture2D replacement;
            fixed (byte* ptr = _atlasRgba)
            {
                replacement = Raylib.LoadTextureFromImage(new Image
                {
                    Data = ptr,
                    Width = AtlasSize,
                    Height = AtlasSize,
                    Mipmaps = 1,
                    Format = PixelFormat.UncompressedR8G8B8A8,
                });
            }
            if (replacement.Id == 0)
                return;
            if (_texture.Id != 0)
                Raylib.UnloadTexture(_texture);
            _texture = replacement;
            Raylib.SetTextureWrap(_texture, TextureWrap.Clamp);
        }
        else if (pixelsChanged)
        {
            const int rowBytes = SlotSize * 4;
            if (_nextSlot - _uploadedSlots > 32)
            {
                fixed (byte* pixels = _atlasRgba)
                    Raylib.UpdateTexture(_texture, pixels);
            }
            else
            {
                for (int slot = _uploadedSlots; slot < _nextSlot; slot++)
                {
                    int x = (slot % GridDim) * SlotSize;
                    int y = (slot / GridDim) * SlotSize;
                    for (int row = 0; row < SlotSize; row++)
                        _atlasRgba.AsSpan(((y + row) * AtlasSize + x) * 4, rowBytes)
                            .CopyTo(_slotUpload.AsSpan(row * rowBytes, rowBytes));
                    Raylib.UpdateTextureRec<byte>(_texture, new Rectangle(x, y, SlotSize, SlotSize), _slotUpload);
                }
            }
        }

        if (generateMipmaps && (createTexture || pixelsChanged || mipmapsChanged))
            Raylib.GenTextureMipmaps(ref _texture);
        if (createTexture || settingsChanged || (generateMipmaps && pixelsChanged))
            Raylib.SetTextureFilter(_texture, !generateMipmaps && filterMode == TextureFilter.Trilinear
                ? TextureFilter.Bilinear : filterMode);
        _mipmapsEnabled = generateMipmaps;
        _filterMode = filterMode;
        _uploadedSlots = _nextSlot;
    }

    /// <summary>
    /// Reads back a pixel from the CPU staging atlas (used by unit tests to verify wrap padding).
    /// </summary>
    public (byte R, byte G, byte B, byte A) SampleStagingPixel(int atlasX, int atlasY)
    {
        int x = Math.Clamp(atlasX, 0, AtlasSize - 1);
        int y = Math.Clamp(atlasY, 0, AtlasSize - 1);
        int i = ((y * AtlasSize) + x) * 4;
        return (_atlasRgba[i], _atlasRgba[i + 1], _atlasRgba[i + 2], _atlasRgba[i + 3]);
    }

    private void WriteWrappedSlot(int slot, ReadOnlySpan<byte> tileRgba)
    {
        int gx = slot % GridDim;
        int gy = slot / GridDim;
        int dstBaseX = gx * SlotSize;
        int dstBaseY = gy * SlotSize;

        // Fill the entire 64x64 padded slot by periodically wrapping the 32x32 tile
        // so inner [16..48] holds the tile and all 16px margins seamlessly tile across wrap edges & mip levels!
        for (int sy = 0; sy < SlotSize; sy++)
        {
            int srcY = ((sy - PadPixels) % TileSize + TileSize) % TileSize;
            int dstRow = (dstBaseY + sy) * AtlasSize;
            int srcRow = srcY * TileSize;

            for (int sx = 0; sx < SlotSize; sx++)
            {
                int srcX = ((sx - PadPixels) % TileSize + TileSize) % TileSize;
                int si = (srcRow + srcX) * 4;
                int di = (dstRow + dstBaseX + sx) * 4;
                _atlasRgba[di] = tileRgba[si];
                _atlasRgba[di + 1] = tileRgba[si + 1];
                _atlasRgba[di + 2] = tileRgba[si + 2];
                _atlasRgba[di + 3] = tileRgba[si + 3];
            }
        }
    }

    public void Dispose()
    {
        if (_texture.Id > 0 && Raylib.IsWindowReady())
            Raylib.UnloadTexture(_texture);
        _texture = default;
        _tileIndexByKey.Clear();
        _nextSlot = 0;
        _uploadedSlots = 0;
    }
}
