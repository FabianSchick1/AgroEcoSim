import { Signal, signal } from "@preact/signals";
import { Obstacle, ObstacleGroup } from "./Obstacle";
import { makeSelectionPalette } from "../render/core/SelectionPalette";
import { fromHex, RGB } from "../render/core/Color";
import { ObstacleCategory } from "./ObstacleCategory";
import { rotateY } from "../render/core/GroupPicker";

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
};

/** The `Kind` a layer of this category is uploaded and requested as. */
export const categoryKinds: Partial<Record<ObstacleCategory, string>> = {
    [ObstacleCategory.Building]: "buildings",
    [ObstacleCategory.Tree]: "trees",
    [ObstacleCategory.Terrain]: "terrain",
    [ObstacleCategory.Road]: "roads",
    [ObstacleCategory.Surface]: "surfaces",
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
};

/** Base colour of an imported layer, by category. */
const categoryColors: Partial<Record<ObstacleCategory, string>> = {
    [ObstacleCategory.Building]: "#857f76",
    [ObstacleCategory.Tree]: "#4f7a3a",
    [ObstacleCategory.Terrain]: "#6f7560",
    [ObstacleCategory.Road]: "#55555b",
    [ObstacleCategory.Surface]: "#a29e94",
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
};

/** One object of a layer in the editor: what the blob says plus what the user set. */
export class EnvironmentObject {
    readonly info: EnvironmentObjectInfo;
    readonly index: number;
    visible = signal(true);
    /** Part of the simulated scene: shades and stops plants. */
    simulate = signal(true);
    /**
     * The building that carries the green facade. It exists twice once the facade's own model
     * is loaded, so marking it also takes it out of the simulation - the generalised block of
     * the city model would otherwise stand in front of the trays.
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
            this.obstacle = obstacle;
        }
    }

    /** A layer known only by its description: its dataset is no longer on the server. */
    static missing(hash: string, name: string, category: ObstacleCategory): EnvironmentLayer {
        return new EnvironmentLayer({
            version: 0, hash, category, name, crs: "", anchorE: 0, anchorN: 0, anchorH: 0,
            envelope: [0, 0, 0, 0, 0, 0], latitude: NaN, longitude: NaN,
            positions: new Float32Array(0), indices: [], objects: [],
        });
    }

    get isMissing() { return this.obstacle === undefined; }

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

    /** Marks or unmarks the facade building; marking also takes it out of the simulation. */
    setFacade(item: EnvironmentObject, facade: boolean) {
        item.facade.value = facade;
        item.simulate.value = !facade;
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
};

export function describeLayer(layer: EnvironmentLayer): EnvironmentLayerDescriptor {
    return {
        hash: layer.hash,
        kind: categoryKinds[layer.category] ?? "buildings",
        name: layer.name,
        visible: layer.visible.peek(),
        simulate: layer.simulate.peek(),
        hidden: layer.objects.filter(o => !o.visible.peek()).map(o => o.info.id),
        excluded: layer.excludedIds(),
        facade: layer.facadeIds(),
        extent: layer.extent,
        ground: layer.ground,
    };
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
