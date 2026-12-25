# Task Description — Nikolas

Reference document for future agents working on Nikolas's workstream in **GreenFDT** (`plant-growth-project`).
See also `AGENTS.md` (especially the **Environment layers: imported surroundings** section) for general repository conventions, build commands, and simulator invariants.

---

## 1. Task Overview

### Original Assignment (German)

> Alle Datensätze müssen mit Alignment/Fitting in ein einheitliches Koordinatensystem und zu passender Größe angepasst werden. Es wird außerdem zwischen Umgebungsgebäuden und der Fascade unterschieden. Die Fascadengeometrie (.obj Format), muss auch an die größe der Umgebungsgebäude angepasst werden. Daten werden nicht im Projekt gespeichert sondern müssen mit UI einmalig geladen werden. Daten stellen wir dir bereit.

### Primary Task (Highest Priority): Multi-Modal Dataset Alignment & Fitting

**Current status**: Implemented and committed (`4247200`, December 2026). The requirements it was built to:

1. **Unified Coordinate System & Scale**:
   - All imported datasets must be aligned/fitted into a **single consistent coordinate system** so they match in **position, orientation, and size (scale)**.
   - Must support not only the currently integrated GIS formats (CityGML, GeoJSON, DXF TIN, Shapefile ZIP), but also **additional modalities** such as **point clouds**, **point cloud reconstructions**, and **arbitrary triangle meshes**.
2. **Distinction Between Surrounding Buildings and Facade**:
   - Explicitly distinguish between **surrounding buildings** (`ObstacleCategory.Building`) and the **facade geometry** (`ObstacleCategory.Facade`, `.obj` format containing trays, soil volumes, and panels).
   - The facade building in the surrounding city model must not duplicate or occlude the detailed facade geometry during simulation.
3. **Facade Geometry (`.obj`) Scaling & Fitting**:
   - The facade geometry (`.obj`) must be aligned **and size-matched** to the surrounding buildings (position, orientation, and scale/dimensions).
   - Keep physical plant-simulation constraints in mind: plants grow in **physical metres**, and seed positions (`*_seeds_*.json`) and soil volumes live in the facade coordinate frame. Any scaling/transform applied to the facade must keep soil formations, facade obstacles, and seed coordinates consistent.
4. **UI-Only Loading (No Datasets in Repository)**:
   - Datasets are **never committed or stored inside the project repository** (note: `Data/` and `runstore/` are runtime/ignored paths).
   - Datasets are provided externally and must be **loaded once through the UI** (persisted/reused via runtime server storage or session state rather than baked into source control).

### Side Task (Secondary): High-Quality City LiDAR Reconstruction

- Develop a **high-quality 3D surface reconstruction pipeline for LiDAR scans of the city**.
- **Current status**: Implemented (December 2026), **not committed yet**. A point cloud, with or without photos, becomes buildings, trees and ground
  that can be used instead of the city's data. Plan and decisions: [reconstruction-plan.md](reconstruction-plan.md). How it
  works and what was measured: `AGENTS.md`, "Buildings, trees and ground from a scan".
- So far it is tested on synthetic scans and on points sampled from the city mesh `E2500_N339500`. What is left is in section 3.
- Requirements it was built to:
  - Must integrate cleanly into the unified coordinate system and alignment pipeline from the Primary Task.
  - Must respect GreenFDT's downstream consumers:
    - **Solar irradiance / shading (`Agro/Irradiance/CpuLightSolver.cs`)**: clean geometry with consistent outward normals (for one-sided occlusion and `ObstacleLightMeter`), BVH-friendly triangle count.
    - **Viewport rendering (WebGL + WebGPU in `ThreeFrontend/`)**: manageable triangle/vertex budget and per-object/semantic grouping where useful (buildings vs. terrain vs. vegetation).
    - **Plant collision (near the facade)**: high geometric fidelity around the target facade, lighter representation for distant shading context.
  - Urban LiDAR typically benefits from a **semantic / piecewise-planar or hybrid reconstruction** (sharp planar walls/roofs for buildings, clean DTM for ground, separate vegetation handling) rather than naive global Poisson meshing, which tends to over-smooth facades and create floating blobs over occluded areas.

---

## 2. Current Codebase Baseline (What Already Exists)

A substantial foundation for georeferenced environment layers and rigid facade alignment already exists in the repository:

### Core Conventions Already Established
- **Scene coordinate frame**: Right-handed, **metres**, `+Y` up, `+X` east, `-Z` north (when `GeoReferenceRequest.Rotation == 0`).
- **Mapping from projected GIS `(E, N, H)` to scene `(X, Y, Z)`**:
  `(E - OriginE, H - OriginH, -(N - OriginN))`, rotated around `Y` by `Rotation` (`EnvironmentDataset.ToScene`).
  Subtraction of the origin happens in `double` precision before conversion to `float` (crucial because Gauss-Krüger / UTM coordinates are $10^5\text{–}10^7\text{ m}$).
- **Buildings as the metric/compass yardstick**: Surrounding buildings define the reference coordinate frame; when aligning a facade, the **facade keeps its local axes** (`+X` along wall, `+Z` outward, `Y = 0` street level) and the **surroundings + sun azimuth rotate/translate to match it** (`GeoReferenceRequest.Rotation` + `AzimuthBase`).
- **Obstacle categories (`AgentsSystem/IObstacle.cs` & `ThreeFrontend/src/helpers/ObstacleCategory.ts`)**:
  `Generic = 0, Building, Facade, Tree, Road, Surface, Terrain, Reconstruction` (wire order—append only, never reorder).

### Existing Key Files

| Area | Files | Current Responsibility |
| --- | --- | --- |
| **Environment sources & parsing** | `Agro/Environment/EnvironmentSource.cs`, `CityGmlReader.cs`, `PolygonTriangulator.cs`, `TreeCatalogSource.cs`, `TerrainTinSource.cs`, `FmzkSource.cs` | Auto-detects & parses Vienna CityGML buildings, Baumkataster GeoJSON trees, DXF `3DFACE` TIN terrain, and FMZK Shapefile ZIP (roads + surfaces). |
| **Dataset & scene placement** | `Agro/Environment/EnvironmentDataset.cs`, `GroundModel.cs`, `GeoProjection.cs`, `EnvironmentLayerSerializer.cs` | Stores double-precision vertices, computes anchor/envelope, projects between EPSG 31254–31259 / 25832–25833 / 32632–32633 and WGS84, grounds trees/roads on TIN or building plinths, serializes anchor-relative float blobs. |
| **Facade alignment** | `Agro/Environment/FacadeAlignment.cs`, `ThreeFrontend/src/helpers/FacadeAlignment.ts` | `POST /simulation/environment/align`: finds vertical CityGML wall runs near a WGS84 reference (`fav11_site_reference.json`) or marked facade buildings, aligns wall plane + rotation + horizontal position + ground height. Works on the buildings of a scan as well. `FacadeFit.cs` finds the model's unit and up axis, and one uniform factor to fit its wall. `LayerCutout.cs` takes the model's box out of the buildings. |
| **Placing other data** | `Agro/Environment/LayerPlacement.cs`, `FrameDocument.cs`, `Registration/`, `Meshes/` | Reads `.glb`/`.gltf`, `.obj`, `.ply`, `.stl`. Every layer can carry a placement of its own, from a frame file or found by shape on the buildings. Poor fits are refused. |
| **Reconstruction of scans** | `Agro/Environment/Reconstruction/`, `AgroServer/Services/ScanStore.cs`, `ReconstructionRunner.cs`, `AgroServer/Controllers/Reconstructions.cs`, `ThreeFrontend/src/components/hud/ScanSection.tsx`, `ThreeFrontend/src/helpers/Scans.ts`, `LayerSources.ts` | Turns point clouds (`.las`, `.laz`, `.ply`, text) into a building, a tree and a terrain layer, as a background job or with `Agro --reconstruct`. The Environment tab switches between scan and city data per category. |
| **Facade OBJ & soil import** | `AgroServer/Services/TerrainBuffer.cs`, `Agro/SoilFormationsList.cs`, `ThreeFrontend/src/components/hud/FieldModelUpload.tsx`, `ThreeFrontend/src/helpers/ObjParser.ts` | Uploads facade `.obj` to `POST /simulation/terrain`, converts coordinates with the model's `FieldModelFrame` (unit, up axis, fit; the seeds use the same), splits soil trays (`*_S<digit>`) from facade obstacles (`ObstacleCategory.Facade`). |
| **Server caching & API** | `AgroServer/Services/EnvironmentBuffer.cs`, `AgroServer/Controllers/Simulation.cs`, `AgroServer/Services/RunStore.cs`, `Agro/RequestModels/EnvironmentRequest.cs`, `Agro/Initialize.cs` | Content-addressed upload (`POST /simulation/environment`), stored in `runstore/models/<sha>.env.gz`, 512 MB LRU parsed cache, `GET /environment/{hash}` & `/report`, refuses runs with missing simulated datasets. |
| **Frontend state & UI** | `ThreeFrontend/src/components/hud/Environment.tsx`, `ThreeFrontend/src/helpers/EnvironmentLayer.ts`, `ThreeFrontend/src/appstate.ts` | Environment tab with per-category drop zones, show/sim/facade toggles, Georeference panel, site-reference JSON loader, Align button, and alignment/plinth diagnostics. |

---

## 3. What Is Left

The gaps this section used to list (no scaling, no transform per layer, only four formats, no registration, slow search for
walls, layers lost on reload) are closed. `AGENTS.md` describes the solutions.

### Reconstruction

1. **Calibrate on the real scan** (step 7 of [reconstruction-plan.md](reconstruction-plan.md)). Its format, density, coordinates and
   camera positions are still unknown.
2. **Targets missed on synthetic scans**:

   | | Reached | Target |
   | --- | --- | --- |
   | Seen walls within 10 cm, from above | 92 % | 95 % |
   | Trees within 0.5 m of their place, from above | 76 % | all |
   | Trees found, from the street only | 87 % | 90 % |

3. **Checks not done yet**: the .NET 10 build; restarting the server during a reconstruction; the last step of
   `environmentlayers.mjs` (a stored run brings its layers back; set `BACKEND=localhost:7215`); the whole of `cityscan.mjs` on
   both renderers since the last change to `TreeBuilder` (WebGPU passed completely before it, and WebGL passed the parts scan,
   source, run and reload after it).
4. **Commit** the reconstruction.

### Limits worth knowing

- `GeoProjection.cs` knows ten EPSG codes (Austrian Gauss-Krüger, UTM 32N and 33N).
- Point clouds are not drawn themselves, only what was made of them. `.e57` files are not read.
- A facade is aligned to one straight wall. L-shaped models are not handled.
- Reconstructed meshes above one million triangles are placed but not drawn. Somebody else adds that renderer.

### Older faults found on the way, not fixed

- `Agro/Irradiance/ObstacleLightMeter.cs:328` tests the first obstacle's name for every obstacle. The filter for the leaf
  area index therefore selects all of them or none.
- WebGL still images with supersampling come out too dark (`ThreeRenderer.renderToPixels`). WebGPU is not affected.
- Twelve unit tests (`decodeBench`, `decodeParity`, `historyRetention`, `sceneCache`) need `/home/ubuntu/agro-fixture/session.json`
  and fail on every machine without it.

---

## 4. Open Questions / Decisions Pending User Input

*(Answered by Nikolas, December 2026. The implementation is described in `AGENTS.md`, from "Aligning the facade model to the buildings" on.)*

- [x] **Facade `.obj` scaling semantics**: Convert units automatically, then show the remaining difference in size. One uniform factor fits the model to its wall, only when it is switched on. Seeds and soil always move with the facade; plants stay in real metres.
- [x] **Incoming datasets & modalities**: Triangle meshes first (`.glb`/`.gltf`, `.obj`, `.ply`, `.stl`), with or without a file that says where they belong. Point clouds are now read by the reconstruction. Rasters are not supported.
- [x] **Alignment UX**: Automatic only, with a quality report. Poor fits are refused. No sliders and no point picking.
- [x] **"Loaded once via UI" lifecycle**: Uploaded files stay on the server and are listed in the Environment tab. The browser restores its scene after a reload.
- [x] **City scan and other reconstructions**: Imported and aligned, but not used yet. Somebody else adds the rendering, in full resolution; `AGENTS.md` lists what is ready for it.
- [x] **LiDAR reconstruction execution model**: In the server, in C#, as a background job started from the Environment tab. The same code runs from the command line. The result is an alternative source for buildings, trees and ground, used for light, collision, drawing and facade alignment. A detailed surface mesh stays possible as a later second method.
