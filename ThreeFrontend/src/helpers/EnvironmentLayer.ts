import { Signal, signal } from "@preact/signals";
import { Obstacle, ObstacleGroup } from "./Obstacle";
import { makeSelectionPalette } from "../render/core/SelectionPalette";
import { fromHex, RGB, srgbToLinear } from "../render/core/Color";
import { ObstacleCategory } from "./ObstacleCategory";
import { rotateY } from "../render/core/GroupPicker";
import type { ReconstructionReport } from "./Scans";

export { ObstacleCategory, rotateY };

/** Labels for the Environment tab, by category. */
export const categoryLabels: Record<ObstacleCategory, string> = {
    [ObstacleCategory.Generic]: "Simple obstacles",
    [ObstacleCategory.Building]: "Buildings",
    [ObstacleCategory.Facade]: "Facade",
    [ObstacleCategory.Tree]: "Trees",
    [ObstacleCategory.Road]: "Roads",
    [ObstacleCategory.Surface]: "Surfaces",
    [ObstacleCategory.Terrain]: "Terrain",
    [ObstacleCategory.Reconstruction]: "Reconstructions",
};

/** The `Kind` a layer of this category is uploaded and requested as. */
export const categoryKinds: Partial<Record<ObstacleCategory, string>> = {
    [ObstacleCategory.Building]: "buildings",
    [ObstacleCategory.Tree]: "trees",
    [ObstacleCategory.Terrain]: "terrain",
    [ObstacleCategory.Road]: "roads",
    [ObstacleCategory.Surface]: "surfaces",
    [ObstacleCategory.Reconstruction]: "reconstructions",
};

export function categoryOfKind(kind: string | undefined): ObstacleCategory {
    for (const [category, name] of Object.entries(categoryKinds))
        if (name === kind) return Number(category) as ObstacleCategory;
    return ObstacleCategory.Building;
}

export type EnvironmentReport = {
    objects: number;
    triangles: number;
    onTerrain: number;
    onBuildings: number;
    onNothing: number;
    unknownSize: number;
    checkedBuildings: number;
    median: number | null;
    p90: number | null;
    signedMedian: number | null;
    /** For a layer that was reconstructed from a scan. */
    reconstruction?: ReconstructionReport | null;
};

/** Base colour of an imported layer, by category. */
const categoryColors: Partial<Record<ObstacleCategory, string>> = {
    [ObstacleCategory.Building]: "#857f76",
    [ObstacleCategory.Tree]: "#4f7a3a",
    [ObstacleCategory.Terrain]: "#6f7560",
    [ObstacleCategory.Road]: "#55555b",
    [ObstacleCategory.Surface]: "#a29e94",
    [ObstacleCategory.Reconstruction]: "#9a8d7c",
};

const classColors = new Map<string, string>([
    ["Fahrbahn", "#4b4b50"],
    ["Gehsteig", "#8e8c88"],
    ["Gehweg, Radweg", "#9a8f80"],
    ["Zebrastreifen", "#d0d0d0"],
    ["Ruhender Verkehr", "#5e5e66"],
    ["Verkehrsinsel", "#9b9b8e"],
    ["Fußgängerzone", "#a39a8a"],
    ["Private Verkehrsfläche", "#77736c"],
    ["Sonstige Verkehrsfläche", "#77736c"],
    ["Fahrbahnschwelle", "#6a6a6a"],
    ["Schienenbereich", "#6b5a4c"],
    ["Gleiskörper Wiener Linien", "#6b5a4c"],
    ["Gleiskörper Bahn", "#6b5a4c"],
    ["Befestigte Fläche", "#a29e94"],
    ["Innenhof", "#b2aa98"],
    ["Grünfläche", "#6f9a52"],
    ["Sonstige Grünfläche", "#7fa062"],
    ["Wiese", "#86ad5e"],
    ["Wald", "#4e7a3c"],
    ["Sportfeld", "#9c6b4a"],
    ["Natürliches Gewässer", "#5a86b0"],
    ["Sonstige Gewässerfläche", "#5a86b0"],
    ["Gerinne", "#5a86b0"],
    ["Schwimmbecken", "#6aa6d0"],
    ["Baustelle", "#b09a6e"],
]);

/** Colours of the per-object highlights, linear RGB. */
export const highlightColors: Record<'hover' | 'select' | 'facade', RGB> = {
    hover: fromHex("#a8a091"),
    select: fromHex("#b8842a"),
    facade: fromHex("#3f7d43"),
};

/**
 * Where the scene sits in a projected coordinate system. Mirrors `GeoReferenceRequest`.
 *
 * Doubles, which a JS number is: a Gauss-Krueger northing is around 340,000 m and must not pass
 * through a float before the origin has been subtracted from it.
 */
export type GeoReference = { crs: string; originE: number; originN: number; originH: number; rotation?: number };

/**
 * Where a file without map coordinates belongs. Mirrors `LayerPlacement` on the server, which applies it:
 * `target = pivotTarget + scale * rotation * (source - pivotSource)`, target in easting, northing, height.
 */
export type LayerPlacement = { crs?: string; pivotSource: number[]; pivotTarget: number[]; rotation: number[]; scale: number };

/** A box taken out of a layer because the facade's own model fills it. Mirrors `LayerCutout` on the server. */
export type LayerCutout = {
    e: number; n: number;
    /** Grid bearing of the depth axis, degrees clockwise from north. */
    bearing: number;
    width: number; depth: number; bottom: number; top: number;
    /** Ids of the objects it applies to; undefined for the whole layer. */
    objects?: string[];
};

/** How the server placed a mesh, and how sure it is. Mirrors `LayerAlignment`. */
export type LayerAlignment = {
    state: 'declared' | 'refined' | 'fitted' | 'unchecked' | 'rejected';
    message: string;
    placement?: LayerPlacement | null;
    found?: number | null;
    residual?: number | null;
    edgeError?: number | null;
    deviation?: number | null;
    drift?: number | null;
};

//A stored request spells its members PivotSource, a session and the live server pivotSource.
const member = (json: any, name: string) => json?.[name] ?? json?.[name[0].toUpperCase() + name.slice(1)];
const numbers = (value: any, count: number) => Array.isArray(value) && value.length === count && value.every(Number.isFinite);

export function readPlacement(json: any): LayerPlacement | undefined {
    const pivotSource = member(json, 'pivotSource'), pivotTarget = member(json, 'pivotTarget');
    const rotation = member(json, 'rotation'), scale = member(json, 'scale');
    if (!numbers(pivotSource, 3) || !numbers(pivotTarget, 3) || !numbers(rotation, 9) || !(scale > 0)) return undefined;
    return { crs: member(json, 'crs') ?? undefined, pivotSource, pivotTarget, rotation, scale };
}

export function readCutout(json: any): LayerCutout | undefined {
    const box = ['e', 'n', 'bearing', 'width', 'depth', 'bottom', 'top'].map(name => member(json, name));
    if (!numbers(box, 7)) return undefined;
    const [e, n, bearing, width, depth, bottom, top] = box;
    return { e, n, bearing, width, depth, bottom, top, objects: member(json, 'objects') ?? undefined };
}

/** One object of a layer as the blob describes it. */
export type EnvironmentObjectInfo = {
    id: string;
    name: string;
    vertexFirst: number;
    vertexCount: number;
    indexFirst: number;
    /** Index entries per surface kind, in storage order: wall, roof, ground, other. */
    indexCounts: [number, number, number, number];
    /** Height above its own ground, metres. */
    height: number;
    /** Height of its lowest point in the dataset's height system. */
    groundHeight: number;
    roofType: string;
    parts: number;
};

/** A decoded environment layer blob; see `BinaryReader.readEnvironmentLayer`. */
export type EnvironmentLayerData = {
    version: number;
    hash: string;
    category: ObstacleCategory;
    name: string;
    crs: string;
    anchorE: number;
    anchorN: number;
    anchorH: number;
    /** Min easting, northing, height, then max. */
    envelope: number[];
    /** WGS84 degrees of the anchor, NaN when the coordinate system is not a known one. */
    latitude: number;
    longitude: number;
    /** Scene axes (+X east, +Y up, -Z north), relative to the anchor. */
    positions: Float32Array;
    indices: number[];
    objects: EnvironmentObjectInfo[];
    /** Red, green, blue and `AppearanceFlags` per vertex. Only layers from a scan have it. */
    appearance?: Uint8Array;
};

/** What the scan says about a vertex. Mirrors the constants of `EnvironmentDataset`. */
export const AppearanceFlags = { guessed: 1, coloured: 2 };

/** One object of a layer in the editor: what the blob says plus what the user set. */
export class EnvironmentObject {
    readonly info: EnvironmentObjectInfo;
    readonly index: number;
    visible = signal(true);
    /** Part of the simulated scene: shades and stops plants. */
    simulate = signal(true);
    /**
     * The building that carries the green facade. Its wall exists twice once the facade's own
     * model is loaded, and the generalised wall of the city model would stand among the trays.
     * After the alignment the box of the model is cut out of the building; until then the whole
     * building leaves the simulation.
     */
    facade = signal(false);

    constructor(info: EnvironmentObjectInfo, index: number) {
        this.info = info;
        this.index = index;
    }
}

let nextLayerUid = 0;

/**
 * One imported dataset in the scene: a merged mesh, the objects it is made of, and the switches
 * that decide whether it is drawn and whether it takes part in the simulation.
 *
 * The mesh is an ordinary `Obstacle('mesh')` with a group table, one group per object, so the
 * renderers, the obstacle mapping and the picking treat it exactly like the imported facade.
 * This class is the structure on top: which dataset it is, and what each object is set to.
 */
export class EnvironmentLayer {
    readonly uid = nextLayerUid++;
    readonly hash: string;
    readonly category: ObstacleCategory;
    readonly name: string;
    readonly crs: string;
    readonly anchorE: number;
    readonly anchorN: number;
    readonly anchorH: number;
    readonly envelope: number[];
    readonly latitude: number;
    readonly longitude: number;
    readonly objects: EnvironmentObject[];
    /** The mesh every renderer draws. Undefined for a layer whose dataset could not be fetched. */
    readonly obstacle: Obstacle | undefined;
    /** The blob it was decoded from, kept so a saved session can carry the layer with it. */
    readonly blob: Uint8Array | undefined;

    visible = signal(true);
    simulate = signal(true);
    categoryVisible = true;
    extent: number[] | undefined;
    ground: string[] | undefined;
    /** Only for a file that is not in map coordinates. */
    placement: LayerPlacement | undefined;
    cutout: LayerCutout | undefined;
    alignment: LayerAlignment | undefined;
    /** The scan's colours; see `EnvironmentLayerData.appearance`. */
    private readonly appearance: Uint8Array | undefined;
    /** The switches of a layer whose dataset could not be fetched, kept for when it can. */
    kept: Partial<EnvironmentLayerDescriptor> | undefined;
    report = signal<EnvironmentReport | undefined>(undefined);
    /** Index of the object under the cursor, or -1. */
    hovered = signal(-1);
    /** Index of the selected object, or -1. */
    selected = signal(-1);
    /** Bumped whenever any object's switches change; what the list and the renderers watch. */
    revision = signal(0);

    constructor(data: EnvironmentLayerData, blob?: Uint8Array) {
        this.hash = data.hash;
        this.category = data.category;
        this.name = data.name;
        this.crs = data.crs;
        this.anchorE = data.anchorE;
        this.anchorN = data.anchorN;
        this.anchorH = data.anchorH;
        this.envelope = data.envelope;
        this.latitude = data.latitude;
        this.longitude = data.longitude;
        this.objects = data.objects.map((info, i) => new EnvironmentObject(info, i));
        this.blob = blob;
        this.appearance = data.appearance;

        if (data.positions.length > 0 && data.indices.length > 0) {
            const obstacle = new Obstacle('mesh', 0, 0, 0, 0, 0, 0, 0, 0, data.positions, data.indices);
            obstacle.category = data.category;
            obstacle.layer = this;
            obstacle.palette = makeSelectionPalette(categoryColors[data.category] ?? "#999");
            obstacle.groups = data.objects.map((o): ObstacleGroup => ({
                //The name the SERVER gives the obstacle this object becomes, so a measurement
                //keyed by obstacle name finds its vertices here.
                name: obstacleName(data.category, o.id),
                vertexFirst: o.vertexFirst,
                vertexCount: o.vertexCount,
                indexFirst: o.indexFirst,
                indexCount: o.indexCounts[0] + o.indexCounts[1] + o.indexCounts[2] + o.indexCounts[3],
            }));
            obstacle.groupHidden = new Uint8Array(data.objects.length);
            if (data.category === ObstacleCategory.Tree && obstacle.meshData?.colors) {
                paintTrees(obstacle.meshData.colors, data);
                obstacle.vertexAlbedo = true;
            }
            if ((data.category === ObstacleCategory.Road || data.category === ObstacleCategory.Surface) && obstacle.meshData?.colors) {
                paintClasses(obstacle.meshData.colors, data);
                obstacle.vertexAlbedo = true;
            }
            if (data.appearance && obstacle.meshData?.colors) {
                if (data.category !== ObstacleCategory.Tree) paintClasses(obstacle.meshData.colors, data);
                this.plain = obstacle.meshData.colors.slice();
                obstacle.vertexAlbedo = true;
                paintScan(obstacle.meshData.colors, this.plain, data.appearance, false);
            }
            this.obstacle = obstacle;
        }
    }

    /** Colours for what the scan gives none. */
    private plain: Float32Array | undefined;

    /** Whether this layer comes from a scan, and not from the city's data. */
    get isScan() { return this.appearance !== undefined || this.kept?.scan === true; }

    /** Marks the parts the scan does not show, whose shape was guessed, or gives them their own colour back. */
    markGuessed(on: boolean) {
        const o = this.obstacle;
        if (!o?.meshData?.colors || !this.appearance || !this.plain) return;
        paintScan(o.meshData.colors, this.plain, this.appearance, on);
        ++o.colorRevision;
        o.display.value = o.display.peek() + 1;
    }

    /** A layer known only by its description: its dataset is no longer on the server. */
    static missing(hash: string, name: string, category: ObstacleCategory, kept?: Partial<EnvironmentLayerDescriptor>): EnvironmentLayer {
        const layer = EnvironmentLayer.empty(hash, name, category);
        layer.missing = true;
        layer.kept = kept;
        return layer;
    }

    /** A mesh the server has but could not place. */
    static unplaced(hash: string, name: string, category: ObstacleCategory, alignment: LayerAlignment): EnvironmentLayer {
        const layer = EnvironmentLayer.empty(hash, name, category);
        layer.alignment = alignment;
        layer.simulate.value = false;
        return layer;
    }

    private static empty(hash: string, name: string, category: ObstacleCategory) {
        return new EnvironmentLayer({
            version: 0, hash, category, name, crs: "", anchorE: 0, anchorN: 0, anchorH: 0,
            envelope: [0, 0, 0, 0, 0, 0], latitude: NaN, longitude: NaN,
            positions: new Float32Array(0), indices: [], objects: [],
        });
    }

    private missing = false;

    get isMissing() { return this.missing; }
    /** A mesh without a trustworthy place. It is neither drawn nor simulated. */
    get isUnplaced() { return !this.missing && this.category === ObstacleCategory.Reconstruction && this.placement === undefined; }
    /** A placed mesh too large for this viewport. It cannot be simulated either. */
    get isUndrawn() { return !this.missing && !this.isUnplaced && this.obstacle === undefined; }

    /** Places the mesh for a scene origin: the anchor's offset from it, in scene axes. */
    place(origin: GeoReference | undefined) {
        const o = this.obstacle;
        if (!o) return;
        const e = origin?.originE ?? this.anchorE, n = origin?.originN ?? this.anchorN, h = origin?.originH ?? this.anchorH;
        const turn = (origin?.rotation ?? 0) * Math.PI / 180;
        const p = toScene(this.anchorE - e, this.anchorN - n, turn);
        o.px.value = p.x;
        o.py.value = this.anchorH - h;
        o.pz.value = p.z;
        o.rotationY.value = turn;
    }

    /**
     * Pushes the switches into the mesh: which groups are hidden, which are highlighted.
     *
     * Called after any change. The renderers read plain fields off the obstacle and are told to
     * look again by its `display` signal, so a hover costs them an instance and not a buffer.
     */
    sync() {
        const o = this.obstacle;
        if (!o) return;
        const hidden = o.groupHidden!;
        let changed = false;
        for (let i = 0; i < this.objects.length; ++i) {
            const value = this.objects[i].visible.peek() ? 0 : 1;
            if (hidden[i] !== value) { hidden[i] = value; changed = true; }
        }
        if (changed) ++o.groupHiddenRevision;

        const highlights: { group: number; color: RGB }[] = [];
        const selected = this.selected.peek(), hovered = this.hovered.peek();
        for (const item of this.objects)
            if (item.facade.peek() && item.visible.peek())
                highlights.push({ group: item.index, color: highlightColors.facade });
        if (selected >= 0 && this.objects[selected]?.visible.peek())
            highlights.push({ group: selected, color: highlightColors.select });
        if (hovered >= 0 && hovered !== selected && this.objects[hovered]?.visible.peek())
            highlights.push({ group: hovered, color: highlightColors.hover });
        o.groupHighlights = highlights;

        o.visible.value = this.visible.peek() && this.categoryVisible;
        o.display.value = o.display.peek() + 1;
    }

    /** Notes a change to an object's switches and redraws. */
    touch() {
        this.revision.value = this.revision.peek() + 1;
        this.sync();
    }

    setHovered(index: number) {
        if (this.hovered.peek() === index) return;
        this.hovered.value = index;
        this.sync();
    }

    setSelected(index: number) {
        if (this.selected.peek() === index) return;
        this.selected.value = index;
        this.sync();
    }

    /** Marks or unmarks the facade building; marking also takes it out of the simulation, unless the facade is already cut out of it. */
    setFacade(item: EnvironmentObject, facade: boolean) {
        item.facade.value = facade;
        item.simulate.value = !facade || covers(this.cutout, item.info.id);
        this.touch();
    }

    /** Ids of the objects that are not simulated, for the request. */
    excludedIds(): string[] {
        return this.objects.filter(o => !o.simulate.peek()).map(o => o.info.id);
    }

    facadeIds(): string[] {
        return this.objects.filter(o => o.facade.peek()).map(o => o.info.id);
    }

    triangleCount() {
        return this.obstacle ? this.obstacle.faces.length / 3 : 0;
    }
}

export function toScene(east: number, north: number, turn: number) {
    const c = Math.cos(turn), s = Math.sin(turn);
    return { x: east * c - north * s, z: -east * s - north * c };
}

const covers = (cutout: LayerCutout | undefined, id: string) =>
    cutout !== undefined && (cutout.objects === undefined || cutout.objects.includes(id));

const radians = (degrees: number | undefined) => (degrees ?? 0) * Math.PI / 180;

/** The EPSG number out of whichever of the half dozen spellings a file used. */
export function epsgOf(crs: string | undefined) {
    return /EPSG[^0-9,]*(?:[0-9.]+[:/])?([0-9]+)(?:,|$)/i.exec(crs ?? '')?.[1];
}

/**
 * For a renderer that draws a layer's ORIGINAL file (`GET /simulation/environment/{hash}/source`):
 * `scene = matrix * (source - pivot)`.
 *
 * Subtract the pivot in doubles, or shift the vertices by it once, before anything becomes a
 * float: a mesh in map coordinates is 340,000 m from its origin, where a float resolves three
 * centimetres. The matrix is column-major, as WebGL, WebGPU and three expect it.
 *
 * Undefined for a layer without a placement, and for one placed in another coordinate system than
 * the scene's: those are converted vertex by vertex on the server and have no single matrix.
 */
export function sourceToScene(placement: LayerPlacement | undefined, origin: GeoReference | undefined): { pivot: number[]; matrix: number[] } | undefined {
    if (!placement || !origin) return undefined;
    if (placement.crs && origin.crs && epsgOf(placement.crs) !== epsgOf(origin.crs)) return undefined;
    const turn = radians(origin.rotation);
    const r = placement.rotation, k = placement.scale;
    const column = (i: number) => {
        const p = toScene(k * r[i], k * r[3 + i], turn);
        return [p.x, k * r[6 + i], p.z, 0];
    };
    const [e, n, h] = placement.pivotTarget;
    const shift = toScene(e - origin.originE, n - origin.originN, turn);
    return { pivot: placement.pivotSource, matrix: [...column(0), ...column(1), ...column(2), shift.x, h - origin.originH, shift.z, 1] };
}

/** The cut-out as a box in the scene: discard what lies inside. Local +X is its width, +Y up, +Z its depth. */
export function cutoutInScene(cutout: LayerCutout, origin: GeoReference) {
    const turn = radians(origin.rotation);
    const centre = toScene(cutout.e - origin.originE, cutout.n - origin.originN, turn);
    return {
        centre: { x: centre.x, y: 0.5 * (cutout.bottom + cutout.top) - origin.originH, z: centre.z },
        half: { x: 0.5 * cutout.width, y: 0.5 * (cutout.top - cutout.bottom), z: 0.5 * cutout.depth },
        rotationY: Math.PI - (radians(cutout.bearing) - turn),
    };
}

/** The cut-out belongs to the facade model, which stands still in the scene when the scene is moved on the map. */
export function moveCutout(cutout: LayerCutout, from: GeoReference, to: GeoReference): LayerCutout {
    const before = radians(from.rotation), after = radians(to.rotation);
    const p = toScene(cutout.e - from.originE, cutout.n - from.originN, before);
    const c = Math.cos(after), s = Math.sin(after), rise = to.originH - from.originH;
    return {
        ...cutout,
        e: to.originE + p.x * c - p.z * s,
        n: to.originN - p.x * s - p.z * c,
        bearing: cutout.bearing + (to.rotation ?? 0) - (from.rotation ?? 0),
        bottom: cutout.bottom + rise,
        top: cutout.top + rise,
    };
}

const trunkColor = fromHex("#6b4f36");
const conifer = /^(Pinus|Picea|Abies|Taxus|Thuja|Juniperus|Cedrus|Pseudotsuga|Sequoiadendron|Chamaecyparis|Cupressus|Tsuga)\b/;
const coniferGreen = fromHex("#2a4a2c");
const youngGreen = fromHex("#6a8f45");
const crownGreens = ["#3f6630", "#4a7234", "#3a5f2e", "#557a38", "#466b33", "#50753a"].map(fromHex);

function hashOf(text: string, salt = 0) {
    let h = 2166136261 ^ salt;
    for (let i = 0; i < text.length; ++i) h = Math.imul(h ^ text.charCodeAt(i), 16777619);
    return (h >>> 0) / 4294967296;
}

const TRUNK_VERTICES = 12;

function paintClasses(colors: Float32Array, data: EnvironmentLayerData) {
    const fallback = fromHex(categoryColors[data.category] ?? "#999");
    for (const o of data.objects) {
        const hex = classColors.get(o.id);
        const c = hex ? fromHex(hex) : fallback;
        for (let v = o.vertexFirst; v < o.vertexFirst + o.vertexCount; ++v) {
            colors[3 * v] = c.r;
            colors[3 * v + 1] = c.g;
            colors[3 * v + 2] = c.b;
        }
    }
}

//no roof, wall or plant has this colour
const guessedColor = fromHex("#a3249c");
/**
 * Photographed colours already contain the light of that day, and the viewport adds its own: 3.2 times the
 * colour from above and 1.8 times on a wall. Halfway between the two, this gives back about what was photographed.
 */
const SCAN_EXPOSURE = 0.4;
const linearOfByte = Float32Array.from({ length: 256 }, (_, i) => SCAN_EXPOSURE * srgbToLinear(i / 255));

function paintScan(colors: Float32Array, plain: Float32Array, appearance: Uint8Array, markGuessed: boolean) {
    const mark = [guessedColor.r, guessedColor.g, guessedColor.b];
    for (let v = 0; 4 * v < appearance.length; ++v) {
        const flags = appearance[4 * v + 3];
        const share = markGuessed && (flags & AppearanceFlags.guessed) !== 0 ? 0.75 : 0;
        for (let k = 0; k < 3; ++k) {
            const own = (flags & AppearanceFlags.coloured) !== 0 ? linearOfByte[appearance[4 * v + k]] : plain[3 * v + k];
            colors[3 * v + k] = own + share * (mark[k] - own);
        }
    }
}

function paintTrees(colors: Float32Array, data: EnvironmentLayerData) {
    const p = data.positions;
    for (const o of data.objects) {
        const species = o.roofType;
        const base = conifer.test(species) ? coniferGreen
            : /Jungbaum/.test(species) ? youngGreen
            : crownGreens[Math.floor(hashOf(o.id) * crownGreens.length)];
        const tint = 0.9 + 0.2 * hashOf(o.id, 7);
        let low = Infinity, high = -Infinity;
        for (let v = o.vertexFirst + TRUNK_VERTICES; v < o.vertexFirst + o.vertexCount; ++v) {
            low = Math.min(low, p[3 * v + 1]);
            high = Math.max(high, p[3 * v + 1]);
        }
        for (let v = o.vertexFirst; v < o.vertexFirst + o.vertexCount; ++v) {
            let c = trunkColor, shade = 1;
            if (v - o.vertexFirst >= TRUNK_VERTICES) {
                const t = high > low ? (p[3 * v + 1] - low) / (high - low) : 0.5;
                shade = tint * (0.65 + 0.4 * t) * (0.92 + 0.16 * hashOf(o.id, v));
                c = base;
            }
            colors[3 * v] = c.r * shade;
            colors[3 * v + 1] = c.g * shade;
            colors[3 * v + 2] = c.b * shade;
        }
    }
}

/** The obstacle name the server builds for an object; see `EnvironmentDataset.ObstacleName`. */
export function obstacleName(category: ObstacleCategory, id: string) {
    return `${ObstacleCategory[category]}_${id}`;
}

/** What a layer needs to be rebuilt: enough for the request, a session file and a stored run. */
export type EnvironmentLayerDescriptor = {
    hash: string;
    kind: string;
    name: string;
    visible: boolean;
    simulate: boolean;
    hidden: string[];
    excluded: string[];
    facade: string[];
    extent?: number[];
    ground?: string[];
    placement?: LayerPlacement;
    cutout?: LayerCutout;
    alignment?: LayerAlignment;
    /** It comes from a scan. Only said when it does. */
    scan?: boolean;
};

export function describeLayer(layer: EnvironmentLayer): EnvironmentLayerDescriptor {
    return {
        ...layer.kept,
        hash: layer.hash,
        kind: categoryKinds[layer.category] ?? "buildings",
        name: layer.name,
        visible: layer.kept?.visible ?? layer.visible.peek(),
        simulate: layer.kept?.simulate ?? layer.simulate.peek(),
        hidden: layer.kept?.hidden ?? layer.objects.filter(o => !o.visible.peek()).map(o => o.info.id),
        excluded: layer.kept?.excluded ?? layer.excludedIds(),
        facade: layer.kept?.facade ?? layer.facadeIds(),
        extent: layer.kept?.extent ?? layer.extent,
        ground: layer.kept?.ground ?? layer.ground,
        placement: layer.kept?.placement ?? layer.placement,
        cutout: layer.kept?.cutout ?? layer.cutout,
        alignment: layer.kept?.alignment ?? layer.alignment,
        scan: layer.isScan || undefined,
    };
}

/**
 * The switches of a layer once `cutout` replaces the one it has.
 *
 * A facade building the box is cut out of can be simulated: what is left of it shades the plants
 * and no longer stands among them. Without a cut-out the whole building has to go.
 */
export function describeWithCutout(layer: EnvironmentLayer, cutout: LayerCutout | undefined): EnvironmentLayerDescriptor {
    const result = describeLayer(layer);
    const excluded = new Set(result.excluded);
    for (const id of result.facade) {
        const before = covers(layer.cutout, id), after = covers(cutout, id);
        if (after && !before) excluded.delete(id);
        else if (before && !after) excluded.add(id);
    }
    return { ...result, cutout, excluded: [...excluded] };
}

/** Applies stored switches to a freshly decoded layer. */
export function applyDescriptor(layer: EnvironmentLayer, d: Partial<EnvironmentLayerDescriptor>) {
    layer.visible.value = d.visible ?? true;
    layer.simulate.value = d.simulate ?? true;
    const hidden = new Set(d.hidden ?? []), excluded = new Set(d.excluded ?? []), facade = new Set(d.facade ?? []);
    for (const item of layer.objects) {
        item.visible.value = !hidden.has(item.info.id);
        item.simulate.value = !excluded.has(item.info.id);
        item.facade.value = facade.has(item.info.id);
    }
    layer.touch();
}
