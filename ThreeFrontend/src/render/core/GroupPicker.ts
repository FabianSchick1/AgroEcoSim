//Which named object of a merged mesh a ray hits. Renderer-neutral; no three.
//
//An imported layer is one mesh and one draw call, so a pick on it says "the buildings" and
//nothing more. Telling the buildings apart is a second, CPU step: the ray against each object's
//bounding box first, then only against the triangles of the objects whose box it enters, nearest
//box first. For a city tile that is eighty boxes and a few hundred triangles per mouse move,
//where testing the whole mesh would be thirty-six thousand.

import type { MeshData } from './Geometry';
import type { Ray } from './Ray';

export type PickableGroup = { vertexFirst: number; vertexCount: number; indexFirst: number; indexCount: number };

/** Six floats per group: min x, y, z, max x, y, z. Built once per mesh. */
const boxes = new WeakMap<MeshData, Float32Array>();

function groupBoxes(mesh: MeshData, groups: PickableGroup[]): Float32Array {
    let result = boxes.get(mesh);
    if (result && result.length === groups.length * 6) return result;
    result = new Float32Array(groups.length * 6);
    const p = mesh.positions;
    for (let g = 0; g < groups.length; ++g) {
        let minX = Infinity, minY = Infinity, minZ = Infinity, maxX = -Infinity, maxY = -Infinity, maxZ = -Infinity;
        const end = groups[g].vertexFirst + groups[g].vertexCount;
        for (let v = groups[g].vertexFirst; v < end; ++v) {
            const x = p[3 * v], y = p[3 * v + 1], z = p[3 * v + 2];
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
        }
        result.set([minX, minY, minZ, maxX, maxY, maxZ], g * 6);
    }
    boxes.set(mesh, result);
    return result;
}

export function rotateY(x: number, z: number, turn: number) {
    const c = Math.cos(turn), s = Math.sin(turn);
    return { x: x * c + z * s, z: -x * s + z * c };
}

/** The bounding box of one group, in the mesh's own space. */
export function groupBounds(mesh: MeshData, groups: PickableGroup[], group: number) {
    const b = groupBoxes(mesh, groups);
    const i = group * 6;
    return { min: { x: b[i], y: b[i + 1], z: b[i + 2] }, max: { x: b[i + 3], y: b[i + 4], z: b[i + 5] } };
}

/**
 * The nearest group a ray hits, or undefined.
 *
 * @param ray    In the MESH's space: the caller subtracts the layer's translation first.
 * @param hidden One byte per group, non-zero for one that is not drawn and so cannot be picked.
 */
export function pickGroup(
    mesh: MeshData, groups: PickableGroup[], ray: Ray, hidden?: Uint8Array): { group: number; t: number } | undefined
{
    const b = groupBoxes(mesh, groups);
    const ox = ray.o.x, oy = ray.o.y, oz = ray.o.z;
    const dx = ray.d.x, dy = ray.d.y, dz = ray.d.z;
    const ix = 1 / dx, iy = 1 / dy, iz = 1 / dz;

    //Boxes the ray enters, with the distance at which it does.
    const hits: number[] = [];
    const enter: number[] = [];
    for (let g = 0; g < groups.length; ++g) {
        if (hidden?.[g]) continue;
        const i = g * 6;
        let t0 = (b[i] - ox) * ix, t1 = (b[i + 3] - ox) * ix;
        let near = Math.min(t0, t1), far = Math.max(t0, t1);
        t0 = (b[i + 1] - oy) * iy; t1 = (b[i + 4] - oy) * iy;
        near = Math.max(near, Math.min(t0, t1)); far = Math.min(far, Math.max(t0, t1));
        t0 = (b[i + 2] - oz) * iz; t1 = (b[i + 5] - oz) * iz;
        near = Math.max(near, Math.min(t0, t1)); far = Math.min(far, Math.max(t0, t1));
        //NaN (a ray along a face of a flat box) fails both comparisons and is skipped.
        if (!(far >= Math.max(near, 0))) continue;
        hits.push(g);
        enter.push(Math.max(near, 0));
    }
    if (hits.length === 0) return undefined;
    const order = hits.map((_, i) => i).sort((p, q) => enter[p] - enter[q]);

    const p = mesh.positions;
    const index = mesh.indices;
    let best = Infinity;
    let bestGroup = -1;
    for (const o of order) {
        //Every later box starts further away than the hit already found.
        if (enter[o] > best) break;
        const group = groups[hits[o]];
        const end = group.indexFirst + group.indexCount;
        for (let i = group.indexFirst; i + 2 < end; i += 3) {
            const a = 3 * index[i], bb = 3 * index[i + 1], c = 3 * index[i + 2];
            //Moeller-Trumbore, both faces: winding of imported geometry is not to be trusted.
            const e1x = p[bb] - p[a], e1y = p[bb + 1] - p[a + 1], e1z = p[bb + 2] - p[a + 2];
            const e2x = p[c] - p[a], e2y = p[c + 1] - p[a + 1], e2z = p[c + 2] - p[a + 2];
            const hx = dy * e2z - dz * e2y, hy = dz * e2x - dx * e2z, hz = dx * e2y - dy * e2x;
            const det = e1x * hx + e1y * hy + e1z * hz;
            if (Math.abs(det) < 1e-12) continue;
            const inv = 1 / det;
            const sx = ox - p[a], sy = oy - p[a + 1], sz = oz - p[a + 2];
            const u = (sx * hx + sy * hy + sz * hz) * inv;
            if (u < 0 || u > 1) continue;
            const qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x;
            const v = (dx * qx + dy * qy + dz * qz) * inv;
            if (v < 0 || u + v > 1) continue;
            const t = (e2x * qx + e2y * qy + e2z * qz) * inv;
            if (t > 1e-6 && t < best) { best = t; bestGroup = hits[o]; }
        }
    }
    return bestGroup >= 0 ? { group: bestGroup, t: best } : undefined;
}
