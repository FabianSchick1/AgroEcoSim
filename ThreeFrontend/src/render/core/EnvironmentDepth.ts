import { ObstacleCategory } from '../../helpers/ObstacleCategory';
import { CAMERA_FAR, CAMERA_NEAR } from './Mat4';

/** Flat map overlays need a deterministic order, independent of upload/draw order. */
export function environmentDepthRank(category: ObstacleCategory): number {
    return category === ObstacleCategory.Road ? 2 : category === ObstacleCategory.Surface ? 1 : 0;
}

/** Keep the field's close-up frustum; city views need precision at their target distance. */
export function environmentCameraNear(distance: number, far: number, near: number): number {
    return far > CAMERA_FAR ? Math.max(CAMERA_NEAR, Math.min(distance / 100, far / 10)) : near;
}
