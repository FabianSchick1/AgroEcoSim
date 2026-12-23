# Task Description — Nikolas

Reference document for future agents working on Nikolas's workstream in **GreenFDT** (`plant-growth-project`).
See also `AGENTS.md` (especially the **Environment layers: imported surroundings** section) for general repository conventions, build commands, and simulator invariants.

---

## 1. Task Overview

### Original Assignment (German)

> Alle Datensätze müssen mit Alignment/Fitting in ein einheitliches Koordinatensystem und zu passender Größe angepasst werden. Es wird außerdem zwischen Umgebungsgebäuden und der Fascade unterschieden. Die Fascadengeometrie (.obj Format), muss auch an die größe der Umgebungsgebäude angepasst werden. Daten werden nicht im Projekt gespeichert sondern müssen mit UI einmalig geladen werden. Daten stellen wir dir bereit.

### Primary Task (Highest Priority): Multi-Modal Dataset Alignment & Fitting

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
- **Current status**: Waiting for the LiDAR dataset (not yet available).
- Key requirements when data arrives:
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
  `Generic = 0, Building, Facade, Tree, Road, Surface, Terrain` (wire order—append only, never reorder).

### Existing Key Files

| Area | Files | Current Responsibility |
| --- | --- | --- |
| **Environment sources & parsing** | `Agro/Environment/EnvironmentSource.cs`, `CityGmlReader.cs`, `PolygonTriangulator.cs`, `TreeCatalogSource.cs`, `TerrainTinSource.cs`, `FmzkSource.cs` | Auto-detects & parses Vienna CityGML buildings, Baumkataster GeoJSON trees, DXF `3DFACE` TIN terrain, and FMZK Shapefile ZIP (roads + surfaces). |
| **Dataset & scene placement** | `Agro/Environment/EnvironmentDataset.cs`, `GroundModel.cs`, `GeoProjection.cs`, `EnvironmentLayerSerializer.cs` | Stores double-precision vertices, computes anchor/envelope, projects between EPSG 31254–31259 / 25832–25833 / 32632–32633 and WGS84, grounds trees/roads on TIN or building plinths, serializes anchor-relative float blobs. |
| **Facade alignment** | `Agro/Environment/FacadeAlignment.cs`, `ThreeFrontend/src/helpers/FacadeAlignment.ts` | `POST /simulation/environment/align`: finds vertical CityGML wall runs near a WGS84 reference (`fav11_site_reference.json`) or marked facade buildings, aligns wall plane + rotation + horizontal position + ground height. Rigid only (no scaling). |
| **Facade OBJ & soil import** | `AgroServer/Services/TerrainBuffer.cs`, `Agro/SoilFormationsList.cs`, `ThreeFrontend/src/components/hud/FieldModelUpload.tsx`, `ThreeFrontend/src/helpers/ObjParser.ts` | Uploads facade `.obj` to `POST /simulation/terrain`, converts coordinates via hardcoded `RH_rightPX_upPZ` and `scale = 1f`, splits soil trays (`*_S<digit>`) from facade obstacles (`ObstacleCategory.Facade`). |
| **Server caching & API** | `AgroServer/Services/EnvironmentBuffer.cs`, `AgroServer/Controllers/Simulation.cs`, `AgroServer/Services/RunStore.cs`, `Agro/RequestModels/EnvironmentRequest.cs`, `Agro/Initialize.cs` | Content-addressed upload (`POST /simulation/environment`), stored in `runstore/models/<sha>.env.gz`, 512 MB LRU parsed cache, `GET /environment/{hash}` & `/report`, refuses runs with missing simulated datasets. |
| **Frontend state & UI** | `ThreeFrontend/src/components/hud/Environment.tsx`, `ThreeFrontend/src/helpers/EnvironmentLayer.ts`, `ThreeFrontend/src/appstate.ts` | Environment tab with per-category drop zones, show/sim/facade toggles, Georeference panel, site-reference JSON loader, Align button, and alignment/plinth diagnostics. |

---

## 3. Gap Analysis: What Is Missing or Suboptimal for This Task

Future agents should focus on the following architectural gaps between the existing Vienna-specific baseline and the full task requirements:

1. **No Scale / Unit Fitting Anywhere (Critical Gap)**:
   - `SoilFormationsList` hardcodes `scale = 1f` at every call site (`Agro/Initialize.cs`, `AgroServer/Controllers/Simulation.cs`, `AgroServer/Hubs/Simulation.cs`).
   - `FacadeAlignment` performs **rigid alignment only**—it cannot rescale a facade `.obj` (whether due to unit mismatch like mm/cm vs. m, or fitting facade dimensions to a target building wall's width/height).
   - Seed coordinates (`uploadSeedsDistribution` in `ThreeFrontend/src/appstate.ts`) are converted assuming `scale = 1` and `RH_rightPX_upPZ`; any facade scale/transform must transform seeds and soil trays consistently.
   - `TerrainTinSource` ignores units and has no per-layer scale override.

2. **No Per-Layer Transform (Only One Global `GeoReferenceRequest`)**:
   - Currently, all environment datasets are assumed to already share exact metric coordinates and vertical datum with the buildings.
   - Non-georeferenced or independently scanned datasets (triangle meshes, photogrammetry, LiDAR point clouds/reconstructions) need a **per-layer transform** (translation, rotation, uniform/non-uniform scale, axis/handedness mapping, vertical datum offset) stored on `EnvironmentLayerRequest` and applied consistently in both `BuildObstacles` and the frontend model matrix.

3. **Rigid Facade Alignment Assumptions & Scalability**:
   - `facadeShape` assumes the `.obj` already faces `+Z` (`nz / length > 0.95`) and `TerrainBuffer` hardcodes `RH_rightPX_upPZ`. Arbitrary `.obj` models may have different up/front axes.
   - Vertical placement (`OriginH`) assumes `Y = 0` in the `.obj` equals the lowest CityGML wall vertex (no alignment against eaves/roof height, floor levels, or terrain TIN).
   - No 3D geometric registration (e.g., coarse alignment + ICP / point-to-plane / correspondence-based fitting) for datasets without `site_reference.json` or for non-planar/L-shaped facades.
   - `FacadeAlignment.Runs` uses an $O(N^2)$ pairwise loop over wall triangles—acceptable for LOD2 CityGML (~hundreds of triangles), but will stall on dense reconstructed LiDAR/photogrammetry meshes (100k+ triangles). Needs spatial hashing / BVH acceleration.
   - Manual adjustment in the UI currently exposes raw global Easting/Northing/Height/Rotation rather than local facade-relative controls (along-wall shift, depth offset, height offset, scale, orientation) or interactive landmark picking.

4. **Limited Modality & Format Support**:
   - `EnvironmentFormats.Detect` only handles 4 specific formats (CityGML, Vienna Baumkataster GeoJSON, DXF `3DFACE`, Vienna FMZK Shapefile ZIP).
   - Missing generic **triangle mesh** environment importers (`.obj`, `.ply`, `.glb`/`.gltf`, `.stl`).
   - Missing **point cloud** importers (`.las`/`.laz`, `.ply`, `.e57`, `.xyz`) and optional point-cloud preview rendering in WebGL/WebGPU.
   - `GeoProjection.cs` only supports 10 hardcoded EPSG codes (Austrian GK + UTM 32N/33N), and Shapefile `.prj` / vertical datum metadata are not parsed.
   - HTTP upload limit is 256 MB (`AgroServer/Controllers/Simulation.cs`), which raw city LiDAR files can easily exceed.

5. **Split Upload UX & Asset Reuse ("Loaded Once via UI")**:
   - Environment layers upload via `POST /simulation/environment` (content-addressed in `runstore/models/`), whereas the facade `.obj` uploads via the Terrain tab -> `POST /simulation/terrain` (`TerrainBuffer`, 5-minute single-use cache + SignalR).
   - Reloading the browser loses the loaded layer list unless restored from a run or exported session; a lightweight UI listing of already-uploaded server assets (or automatic workspace persistence) may be useful for true "load once" ergonomics.
   - Currently, buildings must be uploaded before any other environment layer (trees/terrain/roads) because `buildingExtent()` gates uploads.

---

## 4. Open Questions / Decisions Pending User Input

*(Answered by Nikolas, December 2026. The implementation is described in `AGENTS.md`, from "Aligning the facade model to the buildings" on.)*

- [x] **Facade `.obj` scaling semantics**: Convert units automatically, then show the remaining difference in size. One uniform factor fits the model to its wall, only when it is switched on. Seeds and soil always move with the facade; plants stay in real metres.
- [x] **Incoming datasets & modalities**: Triangle meshes first (`.glb`/`.gltf`, `.obj`, `.ply`, `.stl`), with or without a file that says where they belong. Point clouds and rasters come later: they have to supply points with normals and use the same alignment.
- [x] **Alignment UX**: Automatic only, with a quality report. Poor fits are refused. No sliders and no point picking.
- [x] **"Loaded once via UI" lifecycle**: Uploaded files stay on the server and are listed in the Environment tab. The browser restores its scene after a reload.
- [x] **City scan and other reconstructions**: Imported and aligned, but not used yet. Somebody else adds the rendering, in full resolution; `AGENTS.md` lists what is ready for it.
- [ ] **LiDAR reconstruction execution model**: Still open. Offline preprocessing pipeline (e.g., Python/C++ outputting meshes uploaded via UI) vs. integrated backend service, and primary target use (rendering + solar shading vs. near-facade plant collision).
