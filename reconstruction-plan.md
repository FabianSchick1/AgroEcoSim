# Plan: city reconstruction from point clouds and photos

## Context

The side task in `task-description-nikolas.md` is a reconstruction pipeline for city scans. The alignment work it depends on is done (`4247200`), and only the "LiDAR reconstruction execution model" question is still open there. No scan exists yet. It will be a point cloud plus photos. The result should be an **alternative to the city datasets** (CityGML buildings, tree register, terrain), not another mesh beside them.

**Status, December 2026: steps 1 to 6 are implemented.** Step 7 waits for the real scan. `AGENTS.md`, "Buildings, trees and ground from a scan", describes the result and its measurements. What differs from this plan:

- Ground is found as the lowest surfaces that run on without a step, not with a cloth simulation: a cloth sags into large roofs.
- Relief is made of boxes in front of the wall, not of a height field.
- Trees in photogrammetry are told from roofs by their shape. The scattering this plan relies on only exists in laser scans.
- LAZ is read with `Unofficial.laszip.netstandard` (LGPL-2.1). The first choice reads wrong colours.
- Three targets are missed: 92 % of the seen walls lie within 10 cm instead of 95 %; 76 % of the trees found from above are within 0.5 m of their place (88 % from the street) instead of all; and from the street 87 % of the trees are found instead of 90 %.

---

## Decisions (Nikolas, December 2026)

| Question | Decision |
| --- | --- |
| Input | Any point cloud, optionally with photos. Nothing is tied to one dataset. |
| Purpose | Alternative source for buildings, trees and ground. |
| Without the city model | Works alone when the scan has map coordinates. Its buildings then take over the city model's role, including facade alignment. A scan without coordinates needs the city model once, to find its place. |
| Building geometry | Flat walls and roofs with sharp edges, plus a light mesh for what stands out (balconies, cornices, bays). A detailed surface mesh stays possible as a later second method. |
| Unseen parts | Closed simply, marked as guessed, share reported. The city model's shape is used there if it is loaded. |
| Trees | Trunk plus a closed shape that follows the scanned crown. Opaque, as today. |
| Ground | One ground surface. Roads and surfaces still come from the FMZK and are laid onto it. |
| Photos | Colour only. One colour per vertex, no textures. |
| Area | About one city tile (500 x 500 m), finer near the facade. |
| Where it runs | In the server, in C#, as a background job. The same code runs from the command line. |

## How it fits into what exists

**One result file, three layers.** The FMZK file already yields two layers, told apart by `kind` (`IEnvironmentSource.UsesKind`). A reconstruction does the same: one stored result file yields `buildings`, `trees` and `terrain` as ordinary `EnvironmentDataset`s. Facade alignment, cut-out, draping, picking, hiding, light and collision then work on them with few changes.

**Runs depend on the result, never on the scan.** The result file is content-addressed like every other dataset (`models/<sha>.env.gz`), so a stored run rebuilds without repeating the reconstruction. Raw scans can be deleted at any time.

**One active source per category.** City data and scan show the same houses, so only one of them may be simulated. A finished reconstruction becomes the active source for its categories, and each section of the Environment tab gets a "City data / Scan" switch. The inactive source can still be shown for comparison.

The existing category `Reconstruction` (meshes such as the RealityScan tile) stays as it is.

## Pipeline

All numbers are starting values, to be calibrated in step 7.

1. **Read and thin.** Points are streamed, cut to the area and reduced to one point per cell: 5 cm within 50 m of the facade, 10 cm up to 150 m, 20 cm beyond. At most 30 million points are kept; above that the cells grow.
2. **Place.** Clouds in map coordinates are used as they are, or converted with `GeoProjection`. If the city model is loaded, `LayerRegistration` checks them. Clouds without coordinates are placed by it, or refused.
3. **Ground.** Cloth simulation filter, then a simplified TIN (5 cm error) in 100 m cells like `TerrainTinSource`. Areas under buildings are interpolated and marked as guessed.
4. **Classify.** Classes in the file are used when present. Otherwise: large flat patches are building, scattered points are vegetation, and small things below 2 m (cars, people, poles) are dropped and counted.
5. **Buildings.**
   - Region growing finds planes. Nearly coplanar ones are merged. Right angles are *not* forced: the FAV11 front really turns by 3 degrees.
   - Wall lines divide the map into cells. A minimum cut decides which cells are inside, from roof points, ground points and walls. Each inside cell gets its roof plane. Buildings are therefore closed by construction.
   - Blocks are split into houses by the city model's footprints if loaded (keeping its ids), otherwise at steps of the roof line.
   - Relief: where points lie more than 15 cm off a wall, that patch is replaced by a simplified height field over the wall. Reliefs are stored as kind "other", so facade alignment only sees the flat walls.
6. **Trees.** Crowns are separated by trunks and height maxima. Each crown is a sphere mesh of 320 triangles whose radius follows the points in every direction. Trunk as in `TreeCatalogSource`.
7. **Colour.** Median colour of the points around each vertex. Walls within 100 m of the facade are subdivided to 2 m so that coarse variation shows.
   - **Photos are only needed for clouds without colour.** At one colour per vertex they add nothing to a cloud that already has it. They need known camera positions; computing those is not part of this.

Budget: at most 400,000 triangles for buildings and 800,000 in total, below the existing limit of 1 million per layer. The same input and settings must give the same bytes, whatever the thread count.

## Code

New, in `Agro/Environment/Reconstruction/`:

| Part | Content |
| --- | --- |
| `IPointSource` and readers | Blocks of points with optional normals, colour and class. First PLY, LAS/LAZ, XYZ text. Also points sampled from a mesh, for testing. |
| `ThinnedCloud`, `GroundFilter`, `PlaneSegmentation`, `BuildingBuilder`, `WallRelief`, `TreeBuilder`, `CloudColours`, `PhotoColours` | One class per stage. `BuildingBuilder` sits behind an interface, so that a detailed surface mesh can be added as a second method. |
| `Reconstructor` | Runs the stages, reports progress, can be cancelled. |
| `ReconstructionSource` | Result file format, and the `IEnvironmentSource` that reads it. |

New, in `AgroServer/`:

- `ScanStore`: files of a scan, streamed to disk under `runstore/scans/` with a size budget of their own. Today's upload reads the whole body into memory and stops at 1 GB.
- `ReconstructionRunner`: one job at a time, leaves cores free for simulations, survives a browser reload.
- `Controllers/Reconstructions.cs`: upload, start, progress, cancel, delete.

Changes to existing code:

- `EnvironmentFormats.All`: one more entry. `EnvironmentBuffer.Add` accepts only `Surface` as a second kind; use the format's categories instead.
- `EnvironmentDataset`, `LayerCutout`, `EnvironmentLayerSerializer`, `BinaryReader.readEnvironmentLayer`: optional colour and a "guessed" value per vertex, as blob version 2. Layers without them stay at version 1, byte for byte.
- `EnvironmentLayer.ts`: use the colours through the existing `Obstacle.vertexAlbedo`.
- `appstate.ts`: active source per category in `buildingExtent()`, `groundHashes()`, facade alignment and `requestBody()`. `layerQuery()` always sends the kind for scan layers. The facade cut-out applies to all layers of a scan. The "load the buildings first" checks no longer apply to scans with coordinates.
- `Environment.tsx`: a "Scan" section with drop zone, area, start/cancel, progress and report; a "show guessed parts" switch.
- `Agro/Program.cs`: `--reconstruct` and `--reconstruction-selftest`.

Reused: `GeoProjection`, `FrameDocument`, `LayerPlacement`, `LayerRegistration`, `KdTree`, `PolygonTriangulator`, `GroundModel`, `FmzkSource.Subdivide`, `RayScene`.

**Libraries.** LAZ is too complex to be worth writing again. First choice is `Altemiq.IO.Las.Compression` (MIT, .NET 8), but its pages do not say which point formats it reads, so it is tested in step 1. Fallback: `Unofficial.laszip.netstandard` (LGPL-2.1). JPEG: `StbImageSharp` (public domain or MIT). City3D, PolyFit and roofer are GPL and are not used, because this project is BSD-licensed.

## Steps

Each step ends with something that can be checked.

| Step | Content | Done when |
| --- | --- | --- |
| 1. Input and test scans | Readers, thinning, placement, command line. A synthetic scanner that ray-traces the city model, terrain and trees from a street or from above, with noise and occlusion. | Every format gives the same points; the scan of a known scene lies on it within its noise. |
| 2. Ground, end to end | Ground, classification, result file, server job, Scan section, source switch. | A dropped cloud becomes a terrain layer; a run with it can be stored and reopened. |
| 3. Buildings | Planes, closed volumes, splitting, guessed parts, use without the city model. | FAV11 aligns to the scan's wall as it does to the city model's. |
| 4. Trees | Separation, crowns, trunks. | Positions and heights match the synthetic trees. |
| 5. Relief | Balconies, cornices, bays. | Test balconies appear, flat walls stay flat, triangle budget holds. |
| 6. Colour | Colours of the cloud, then photos with camera positions. | Both renderers show the same colours; clouds without colour look as today. |
| 7. Real data | Calibrate on the real dataset, update `AGENTS.md`. | Targets below are met or corrected with measurements. |

Later, not planned here: detailed surface mesh, photo textures, classification from photos, several tiles, crowns that let light through.

## Verification

Test data until the scan arrives: synthetic scans of tiles 105079 and 105080 (exact truth known), and points sampled from `E2500_N339500/mesh.glb`. That tile contains FAV11 and can be compared with CityGML, tree register and terrain. Neither is specific to the final dataset.

| Check | Target |
| --- | --- |
| Synthetic scan, measured walls and roofs | Median error at most 3 cm, 95 % within 10 cm; at least 95 % of the seen surface found |
| Every building | Closed, outward normals, no open edges |
| Street-only scan | Missing backs and roofs closed and marked as guessed, share correct |
| Synthetic trees | 90 % found, position within 0.5 m, height within 0.5 m |
| `E2500_N339500` against CityGML | Roof heights: median difference below 0.3 m |
| FAV11 aligned to the scan instead of CityGML | Same building, direction within 0.5 degrees, wall within 0.2 m |
| Light on the FAV11 trays, 1 June, scan against city model | Mean within 5 %, differences explained |
| One tile, 30 million thinned points | At most 10 minutes and 8 GB on the development machine |
| Same scan twice, and with one thread | Identical result file |
| Scenes without a scan | Blobs and frames byte-identical to before |
| Bad input: no coordinates and no city model, empty, truncated, wrong area | Refused with a reason |

Per step: `dotnet build Agro/Agro.csproj --no-restore -m:1`, `Agro --reconstruction-selftest`, `npm run typecheck`, `npm test`, and a new `tools/visual/scan.mjs`-style harness (`cityscan.mjs`) on both renderers.

## Risks

- **Street-only scans see no roofs or courtyards.** Much of each building is then guessed. The report must say so, and loading the city model helps.
- **Connected blocks.** Without footprints, houses with equal roof heights stay one object. Marking and hiding are coarser then; light and collision are unaffected.
- **Shadows in the colours.** Scan colours contain the sun of the recording day, and the viewport adds its own. The median softens this but does not remove it.
- **Dense foliage against walls** can hide the wall or be taken for relief. The area around the facade is cut out anyway.

## Open until the data arrives

File formats, coordinate system, size and density, whether points have colour, normals or classes, and how camera positions are stored. These affect the readers and the calibration, not the design.
