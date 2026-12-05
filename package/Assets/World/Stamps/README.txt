Place heightmap stamp YAML definitions (*.yml / *.yaml) and their grayscale PNG heightfields here.

Example stamp YAML:
  name: Deep Canyon
  category: Canyonlands
  stamp:
    source: World/Stamps/canyon_fork.png
    # mask: World/Stamps/canyon_fork_mask.png   # optional (auto edge-fade or PNG alpha if omitted)
    operation: subtract                         # add | subtract | max | min | blend | replace
    strength: 0.90
    amplitude: 36.0
    worldSize: 120
    cellSpacing: 180
    spawnChance: 0.55
    edgeFade: 0.22
    warpStrength: 0.14
    rotation: random                            # random | cardinal | none
    mirror: true
    horizontalScale: [0.85, 1.30]
    verticalScale: [0.85, 1.25]
    weight: 1.0

Preview any stamp headlessly:
  LunarRay.exe --preview-stamp "Deep Canyon" --seed 1337 --size 256
