# LunarRay tools

## Generate normal maps

[gen-normals.py](gen-normals.py) estimates tangent-space normals from texture brightness. It processes each atlas tile independently so a neighbouring tile cannot affect its edges. Painted highlights and shadows can still produce apparent bumps.

Run these PowerShell examples from the repository root. The tool uses **NumPy**, **Pillow** and **SciPy**. With uv, this command provisions Python 3.12 and the dependencies in an isolated environment and prints the available options.

```powershell
uv run --python 3.12 --with numpy --with pillow --with scipy python tools/gen-normals.py --help
```

If you already have a Python environment, install the packages with `python -m pip install numpy pillow scipy` and run `python tools/gen-normals.py` directly.

### Generate one sheet

Start from the base colour PNG. Save the companion beside it with the suffix `_NRM.png`. The tool creates missing output directories and replaces an existing output file.

```powershell
$atlas = "package/Assets/Textures/Atlas/LunarRay"
uv run --python 3.12 --with numpy --with pillow --with scipy python tools/gen-normals.py "$atlas/earth.png" "$atlas/earth_NRM.png" --tiles 2x2 --wrap
```

- `--tiles` takes columns × rows. Match the YAML grid, such as `2x4` for the indicator lamps. The default is `1x1`. Tiles must divide the image evenly and measure at least 2×2 pixels.
- Use `--wrap` for repeating terrain or `--wrap-x` for cover strips that repeat horizontally. Omit both for framed devices and isolated decals.
- Use `--preserve-alpha` on transparent sheets. It ignores hidden colours when estimating height and copies the original alpha so ore and cover overlays leave the underlying normals visible.
- The default is `--format opengl`. Use `--format directx` to flip the green channel. Use `--invert-height` to swap raised and recessed features.
- Reduce `--strength` from 8 for flatter relief. The fine and coarse blur radii are controlled by `--fine 1.2` and `--coarse 4` in pixels. Increasing `--detail` from 0.65 favours finer features. Increasing `--suppress-color` from 0.8 reduces relief from saturated paint and lights. Both blend values range from 0 to 1.

### Rebuild the LunarRay set

This regenerates all 16 companion sheets from the named base textures. It skips emissive maps and existing normal maps as inputs.

```powershell
$atlas = "package/Assets/Textures/Atlas/LunarRay"
$jobs = @(
    @{ Names = "earth arid alpine meadow wilds bark rings"; Options = "--tiles 2x2 --wrap" }
    @{ Names = "canopy"; Options = "--tiles 2x2 --wrap --preserve-alpha" }
    @{ Names = "cover-sides"; Options = "--tiles 2x3 --wrap-x --preserve-alpha" }
    @{ Names = "ore"; Options = "--tiles 2x3 --preserve-alpha" }
    @{ Names = "automation outpost scout logic-controls"; Options = "--tiles 2x2" }
    @{ Names = "indicator-lamps logic-buttons"; Options = "--tiles 2x4" }
)
foreach ($job in $jobs) {
    $options = $job.Options.Split(" ")
    foreach ($name in $job.Names.Split(" ")) {
        uv run --python 3.12 --with numpy --with pillow --with scipy python tools/gen-normals.py "$atlas/$name.png" "$atlas/${name}_NRM.png" @options
        if ($LASTEXITCODE) { throw "Failed to generate $name" }
    }
}
```
