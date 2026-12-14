#!/usr/bin/env python3
"""Estimate tangent-space normal maps from RGB textures (not true geometry)."""
import argparse
import math
from pathlib import Path
import numpy as np
from PIL import Image
from scipy.ndimage import gaussian_filter


def normal_tile(rgb, strength, fine, coarse, detail, suppress, wrap, directx, invert,
                *, wrap_x=False, alpha=None):
    lum = rgb @ np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)
    high = rgb.max(axis=2)
    sat = (high - rgb.min(axis=2)) / np.maximum(high, 1e-6)
    mode = ('wrap' if wrap else 'reflect', 'wrap' if wrap or wrap_x else 'reflect')

    def blur(values, sigma):
        if alpha is None:
            return gaussian_filter(values, sigma, mode=mode)
        # Transparent RGB is arbitrary. Weight each sample by its coverage.
        coverage = gaussian_filter(alpha, sigma, mode=mode)
        total = gaussian_filter(values * alpha, sigma, mode=mode)
        return total / np.maximum(coverage, 1e-8)

    # Blend saturated paint/emissive pixels toward local background luminance.
    weight = suppress * sat
    background = blur(lum, coarse)
    height = lum * (1 - weight) + background * weight
    height = detail * blur(height, fine) + (1-detail) * blur(height, coarse)
    if invert:
        height = -height
    def gradient(axis):
        if mode[axis] == 'reflect':
            return np.gradient(height, axis=axis)
        return (np.roll(height, -1, axis=axis) - np.roll(height, 1, axis=axis)) / 2

    dx, dy = gradient(1), gradient(0)
    n = np.stack((-dx * strength, dy * strength * (-1 if directx else 1), np.ones_like(dx)), axis=-1)
    n /= np.linalg.norm(n, axis=-1, keepdims=True)
    return np.clip(np.rint((n * .5 + .5) * 255), 0, 255).astype(np.uint8)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('input', type=Path)
    p.add_argument('output', type=Path, help='Output PNG')
    p.add_argument('--tiles', default='1x1', help='Atlas columns x rows, e.g. 2x2 (default: 1x1)')
    p.add_argument('--strength', type=float, default=8, help='Normal intensity (default: 8)')
    p.add_argument('--fine', type=float, default=1.2, help='Fine Gaussian sigma in pixels (default: 1.2)')
    p.add_argument('--coarse', type=float, default=4, help='Coarse Gaussian sigma in pixels (default: 4)')
    p.add_argument('--detail', type=float, default=.65, help='Fine-scale blend, 0..1 (default: .65)')
    p.add_argument('--suppress-color', type=float, default=.8, help='Saturation-based relief suppression, 0..1 (default: .8)')
    p.add_argument('--format', choices=['opengl','directx'], default='opengl', help='Green channel convention')
    edges = p.add_mutually_exclusive_group()
    edges.add_argument('--wrap', action='store_true', help='Repeat each tile on both axes')
    edges.add_argument('--wrap-x', action='store_true', help='Repeat each tile horizontally only')
    p.add_argument('--preserve-alpha', action='store_true',
                   help='Mask height filtering and copy source alpha for layered textures')
    p.add_argument('--invert-height', action='store_true', help='Reverse raised/recessed relief')
    a = p.parse_args()
    try:
        cols, rows = map(int, a.tiles.lower().split('x'))
        if min(cols, rows) < 1: raise ValueError()
    except ValueError:
        p.error('--tiles must be positive columns x rows, e.g. 2x2')
    if not all(math.isfinite(v) for v in (a.strength,a.fine,a.coarse,a.detail,a.suppress_color)) or min(a.strength,a.fine,a.coarse)<0 or not 0<=a.detail<=1 or not 0<=a.suppress_color<=1:
        p.error('strength and sigmas must be finite and nonnegative; blend and suppression must be in 0..1')
    if a.input.resolve() == a.output.resolve(): p.error('input and output must differ')
    if a.output.suffix.lower() != '.png': p.error('output must be PNG')
    with Image.open(a.input) as im:
        rgb = np.asarray(im.convert('RGB'), dtype=np.float32)/255
        alpha = np.asarray(im.convert('RGBA').getchannel('A')) if a.preserve_alpha else None
    h,w = rgb.shape[:2]
    if w%cols or h%rows or min(w//cols,h//rows)<2: p.error('image must divide evenly into tiles of at least 2x2 pixels')
    tw,th = w//cols,h//rows
    out = np.empty((h,w,3),dtype=np.uint8)
    for y in range(0,h,th):
        for x in range(0,w,tw):
            s = np.s_[y:y+th,x:x+tw]
            out[s] = normal_tile(
                rgb[s], a.strength, a.fine, a.coarse, a.detail, a.suppress_color,
                a.wrap, a.format == 'directx', a.invert_height, wrap_x=a.wrap_x,
                alpha=alpha[s].astype(np.float32)/255 if alpha is not None else None)
    if alpha is not None:
        out[alpha == 0] = (128, 128, 255)
        out = np.dstack((out, alpha))
    a.output.parent.mkdir(parents=True,exist_ok=True)
    Image.fromarray(out).save(a.output)
    print(f'Saved {a.output} ({w}x{h}, {cols}x{rows} tiles, {a.format})')

if __name__ == '__main__':
    main()
