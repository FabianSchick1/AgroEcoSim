import { MeshData } from './Geometry';

type IndexGroup = { name: string; indexFirst: number; indexCount: number };

/** Cover depth rounding and subpixel rasterization differences between coplanar triangles. */
export const OBSTACLE_MAPPING_DEPTH_UNITS = 4;
//Reversed float depth exposes interpolation roundoff that the coarser unorm buffer rounds
//away. 32 float ulps remain a few parts per million of distance, unlike 32 unorm depth units.
export const OBSTACLE_MAPPING_FLOAT_DEPTH_UNITS = 32;
//A quarter pixel of depth slope also covers the facade's very narrow rasterized triangles.
export const OBSTACLE_MAPPING_DEPTH_SLOPE = 1 / 4;

export type ObstacleMappingGeometry = {
    mesh: MeshData;
    /** Unmeasured context first, measured faces second, hidden objects last. The first two
     *  ranges are drawn, each exactly once; the third is not drawn at all. */
    contextCount: number;
    measuredCount: number;
    /** Where each group's indices start in the reordered array, by group position. */
    groupFirst: Int32Array;
    version: number;
};

const enum Draw { Context = 0, Measured = 1, Hidden = 2 }

type Cached = ObstacleMappingGeometry & {
    groups: IndexGroup[];
    values: Map<string, number> | undefined;
    hidden: Uint8Array | undefined;
    hiddenRevision: number;
    classes: Uint8Array;
};
const cache = new WeakMap<MeshData, Cached>();

/**
 * Split the draw into context, measured and hidden surfaces.
 *
 * In imported facades a tray's back and the facade panel can occupy the same plane with different
 * triangulations. Giving BOTH the same polygon offset leaves that depth tie intact. Only the
 * measured range gets a depth preference.
 *
 * Hidden objects are the third range, past the end of what is drawn. That is how one named object
 * of a merged mesh - a single building of a city model - is switched off without registering a
 * second geometry: the atlas never reclaims space, so a new mesh per toggle would grow it for as
 * long as someone keeps clicking.
 *
 * The source topology and all vertex arrays stay untouched. One extra index array is reused;
 * changing values, hovering or moving the camera does not repartition it. Both backends use the
 * same ranges, with no duplicate vertex allocation or draw call per named object.
 *
 * @param hidden One byte per group, non-zero for a hidden one, or undefined when none is.
 * @param hiddenRevision Changes whenever the caller edited `hidden` in place; the array's
 *                       identity alone cannot say so.
 */
export function obstacleMappingGeometry(
    source: MeshData, groups: IndexGroup[], values: Map<string, number> | undefined,
    hidden?: Uint8Array, hiddenRevision = 0): ObstacleMappingGeometry
{
    let result = cache.get(source);
    if (result?.groups === groups && result.values === values
        && result.hidden === hidden && result.hiddenRevision === hiddenRevision) return result;

    const classes = new Uint8Array(groups.length);
    for (let i = 0; i < groups.length; ++i)
        classes[i] = hidden?.[i] ? Draw.Hidden
            : values?.get(groups[i].name) !== undefined ? Draw.Measured : Draw.Context;
    if (result?.groups === groups && same(classes, result.classes)) {
        result.values = values;
        result.hidden = hidden;
        result.hiddenRevision = hiddenRevision;
        return result;
    }

    const triangles = source.indices.length / 3;
    const selected = new Uint8Array(triangles);
    //Which group begins at each triangle, so the reordering can report where it ended up.
    const begins = new Int32Array(triangles).fill(-1);
    groups.forEach((g, i) => {
        const first = Math.max(0, g.indexFirst / 3);
        if (g.indexCount > 0 && first < triangles) begins[first] = i;
        if (classes[i]) selected.fill(classes[i], first, (g.indexFirst + g.indexCount) / 3);
    });
    let contextCount = 0, measuredCount = 0;
    for (const v of selected) {
        if (v === Draw.Context) contextCount += 3;
        else if (v === Draw.Measured) measuredCount += 3;
    }
    if (!result) {
        result = {
            mesh: { ...source, indices: new Uint32Array(source.indices.length) },
            contextCount, measuredCount, groupFirst: new Int32Array(groups.length),
            version: 0, groups, values, hidden, hiddenRevision, classes,
        };
        cache.set(source, result);
    }
    const groupFirst = result.groupFirst.length === groups.length ? result.groupFirst : new Int32Array(groups.length);
    groupFirst.fill(-1);
    const at = [0, contextCount, contextCount + measuredCount];
    for (let t = 0; t < triangles; ++t) {
        const to = at[selected[t]];
        if (begins[t] >= 0) groupFirst[begins[t]] = to;
        for (let k = 0; k < 3; ++k) result.mesh.indices[to + k] = source.indices[t * 3 + k];
        at[selected[t]] += 3;
    }
    Object.assign(result, {
        contextCount, measuredCount, groupFirst, version: result.version + 1,
        groups, values, hidden, hiddenRevision, classes,
    });
    return result;
}

function same(a: Uint8Array, b: Uint8Array): boolean {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; ++i) if (a[i] !== b[i]) return false;
    return true;
}
