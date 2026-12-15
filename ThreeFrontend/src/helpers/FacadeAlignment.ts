import type { GeoReference } from "./EnvironmentLayer";

export type FacadeReference = { latitude?: number; longitude?: number; facing?: number; label?: string };

export type FacadeShape = { minX: number; maxX: number; planeZ: number };

export function facadeShape(positions: ArrayLike<number>, indices: ArrayLike<number>): FacadeShape | undefined {
    let minX = Infinity, maxX = -Infinity;
    const planes: { z: number; area: number }[] = [];
    let total = 0;
    for (let t = 0; t + 2 < indices.length; t += 3) {
        const a = 3 * indices[t], b = 3 * indices[t + 1], c = 3 * indices[t + 2];
        for (const v of [a, b, c]) {
            if (positions[v] < minX) minX = positions[v];
            if (positions[v] > maxX) maxX = positions[v];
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
        if (accumulated >= 0.5 * total) return { minX, maxX, planeZ: plane.z };
    }
    return { minX, maxX, planeZ: planes[planes.length - 1].z };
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
    groundHeight = 0;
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
        for (const key of ['hintDistance', 'hintAlong', 'facingError', 'latitude', 'longitude'] as const)
            result[key] = finite(pick(json, key));
        return result;
    }
}
