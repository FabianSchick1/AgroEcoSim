import { ObstacleCategory } from "./ObstacleCategory";
import type { EnvironmentLayer } from "./EnvironmentLayer";

/** Where a layer comes from: the city's data, or a scan. */
export type LayerOrigin = 'city' | 'scan';

/** What a scan supplies. The city's data show the same houses, trees and ground, so only one of the two may count. */
export const sharedCategories = [ObstacleCategory.Building, ObstacleCategory.Terrain, ObstacleCategory.Tree];

export const isShared = (category: ObstacleCategory) => sharedCategories.includes(category);

export const originOf = (layer: EnvironmentLayer): LayerOrigin => layer.isScan ? 'scan' : 'city';

/** The sources of a category that are loaded. */
export function loadedOrigins(layers: readonly EnvironmentLayer[], category: ObstacleCategory): LayerOrigin[] {
    const loaded = layers.filter(l => l.category === category && !l.isMissing).map(originOf);
    return (['city', 'scan'] as const).filter(origin => loaded.includes(origin));
}

/** The source that counts: the chosen one, or the only one there is. */
export function activeOrigin(layers: readonly EnvironmentLayer[], category: ObstacleCategory, chosen: LayerOrigin): LayerOrigin {
    const loaded = loadedOrigins(layers, category);
    return loaded.length === 1 ? loaded[0] : chosen;
}

/**
 * The source a stored run used. Its request only says which layers were simulated.
 *
 * The layers of the other source are "not simulated" there whatever their own switch was, so they get it back.
 */
export function readOrigin(layers: readonly EnvironmentLayer[], category: ObstacleCategory): LayerOrigin | undefined {
    if (loadedOrigins(layers, category).length < 2) return undefined;
    const loaded = layers.filter(l => l.category === category && !l.isMissing);
    const simulated = (origin: LayerOrigin) => loaded.some(l => originOf(l) === origin && l.simulate.peek());
    const chosen: LayerOrigin = simulated('scan') || !simulated('city') ? 'scan' : 'city';
    for (const layer of loaded)
        if (originOf(layer) !== chosen) layer.simulate.value = true;
    return chosen;
}

/** Whether two layers show mostly the same place: more than half of the smaller one. Envelopes are min E, N, H, max E, N, H. */
export function samePlace(a: readonly number[], b: readonly number[]) {
    const overlap = Math.max(0, Math.min(a[3], b[3]) - Math.max(a[0], b[0])) * Math.max(0, Math.min(a[4], b[4]) - Math.max(a[1], b[1]));
    const area = (e: readonly number[]) => (e[3] - e[0]) * (e[4] - e[1]);
    return overlap > 0.5 * Math.min(area(a), area(b));
}
