/**
 * What kind of thing an obstacle or a layer is.
 *
 * Mirrors `ObstacleCategory` in AgentsSystem/IObstacle.cs. The ORDER is the wire format: the
 * value is a byte in the environment layer blob. Append, never reorder.
 *
 * In a module of its own because both `Obstacle` and `EnvironmentLayer` need the value, and they
 * import each other.
 */
export enum ObstacleCategory { Generic = 0, Building, Facade, Tree, Road, Surface, Terrain, Reconstruction }
