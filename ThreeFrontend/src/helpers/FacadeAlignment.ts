import { GeoReference, LayerCutout, readCutout } from "./EnvironmentLayer";

export type FacadeReference = { latitude?: number; longitude?: number; facing?: number; label?: string };

/** The model's wall plane and its box, in the scene. Mirrors `FacadeShape` on the server. */
export type FacadeShape = { minX: number; maxX: number; planeZ: number; minY: number; maxY: number; minZ: number; maxZ: number };

export function facadeShape(positions: ArrayLike<number>, indices: ArrayLike<number>): FacadeShape | undefined {
    let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity, minZ = Infinity, maxZ = -Infinity;
    const planes: { z: number; area: number }[] = [];
    let total = 0;
    for (let t = 0; t + 2 < indices.length; t += 3) {
        const a = 3 * indices[t], b = 3 * indices[t + 1], c = 3 * indices[t + 2];
        for (const v of [a, b, c]) {
            if (positions[v] < minX) minX = positions[v];
            if (positions[v] > maxX) maxX = positions[v];
            if (positions[v + 1] < minY) minY = positions[v + 1];
            if (positions[v + 1] > maxY) maxY = positions[v + 1];
            if (positions[v + 2] < minZ) minZ = positions[v + 2];
            if (positions[v + 2] > maxZ) maxZ = positions[v + 2];
        }
        const ex = positions[b] - positions[a], ey = positions[b + 1] - positions[a + 1], ez = positions[b + 2] - positions[a + 2];
        const fx = positions[c] - positions[a], fy = positions[c + 1] - positions[a + 1], fz = positions[c + 2] - positions[a + 2];
        const nx = ey * fz - ez * fy, ny = ez * fx - ex * fz, nz = ex * fy - ey * fx;
        const length = Math.hypot(nx, ny, nz);
        if (!(length > 0) || nz / length <= 0.95) continue;
        const area = 0.5 * length;
        planes.push({ z: (positions[a + 2] + positions[b + 2] + positions[c + 2]) / 3, area });
        total += area;
    }
    if (planes.length === 0 || !(maxX > minX)) return undefined;
    planes.sort((p, q) => p.z - q.z);
    let accumulated = 0;
    for (const plane of planes) {
        accumulated += plane.area;
        if (accumulated >= 0.5 * total) return { minX, maxX, planeZ: plane.z, minY, maxY, minZ, maxZ };
    }
    return { minX, maxX, planeZ: planes[planes.length - 1].z, minY, maxY, minZ, maxZ };
}

const finite = (v: any): number | undefined => typeof v === 'number' && Number.isFinite(v) ? v : undefined;

export function readSiteReference(json: any): FacadeReference | undefined {
    const geo = json?.georeference ?? json?.geoReference ?? json;
    const latitude = finite(geo?.latitude), longitude = finite(geo?.longitude);
    if (latitude === undefined || longitude === undefined) return undefined;
    const label = json?.buildingInfo?.name ?? json?.buildingInfo?.buildingId;
    return { latitude, longitude, facing: finite(geo?.azimuthDegrees ?? geo?.facing), label: typeof label === 'string' ? label : undefined };
}

const pick = (json: any, name: string) => json?.[name] ?? json?.[name[0].toUpperCase() + name.slice(1)];

export class FacadeAlignment {
    geoReference!: GeoReference;
    layerHash = "";
    buildingId = "";
    wallFacing = 0;
    wallLength = 0;
    facadeWidth = 0;
    gapStart = 0;
    gapEnd = 0;
    planeDeviation = 0;
    /** Height of the wall's lowest point. */
    groundHeight = 0;
    /** Height of the terrain in front of the wall, when a terrain is loaded; it becomes Y = 0 then. */
    terrainHeight: number | undefined;
    heightUncertainty: number | undefined;
    /** Uncertainty of the wall's direction in degrees, and what it moves 300 m away. */
    facingUncertainty: number | undefined;
    offsetAt300: number | undefined;
    /** Height of the wall above its foot. */
    wallTop: number | undefined;
    /** Width of the piece of wall the model stands for, and the factor that would make the model as wide. */
    targetWidth: number | undefined;
    sizeFactor: number | undefined;
    /** The box the model fills, to be taken out of the buildings. */
    cutout: LayerCutout | undefined;
    hintDistance: number | undefined;
    hintAlong: number | undefined;
    facingError: number | undefined;
    latitude: number | undefined;
    longitude: number | undefined;

    static from(json: any): FacadeAlignment {
        const result = new FacadeAlignment();
        const g = pick(json, 'geoReference');
        result.geoReference = {
            crs: pick(g, 'crs') ?? '',
            originE: pick(g, 'originE'),
            originN: pick(g, 'originN'),
            originH: pick(g, 'originH'),
            rotation: pick(g, 'rotation') ?? 0,
        };
        if (!Number.isFinite(result.geoReference.originE) || !Number.isFinite(result.geoReference.originN))
            throw new Error('The alignment carries no origin.');
        result.layerHash = pick(json, 'layerHash') ?? '';
        result.buildingId = pick(json, 'buildingId') ?? '';
        for (const key of ['wallFacing', 'wallLength', 'facadeWidth', 'gapStart', 'gapEnd', 'planeDeviation', 'groundHeight'] as const)
            result[key] = finite(pick(json, key)) ?? 0;
        for (const key of ['hintDistance', 'hintAlong', 'facingError', 'latitude', 'longitude', 'terrainHeight', 'heightUncertainty',
            'facingUncertainty', 'offsetAt300', 'wallTop', 'targetWidth', 'sizeFactor'] as const)
            result[key] = finite(pick(json, key));
        result.cutout = readCutout(pick(json, 'cutout'));
        return result;
    }
}
