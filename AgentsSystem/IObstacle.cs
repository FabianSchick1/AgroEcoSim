using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgentsSystem;

/// <summary>
/// What kind of thing an obstacle is: the dataset it belongs to in the editor, and what the light
/// and collision models may one day treat differently (a tree crown is not a wall).
/// </summary>
/// <remarks>
/// The ORDER is the wire format. The value travels as a plain byte in the environment layer blob
/// and is mirrored by <c>ObstacleCategory</c> in <c>ThreeFrontend/src/helpers/EnvironmentLayer.ts</c>;
/// append new members, never reorder.
/// </remarks>
public enum ObstacleCategory : byte
{
    /// <summary>A wall or an umbrella placed by hand.</summary>
    Generic = 0,
    /// <summary>A surrounding building from a city model.</summary>
    Building = 1,
    /// <summary>The facade under study: the named objects of the imported field model that are
    /// not soil.</summary>
    Facade = 2,
    Tree = 3,
    Road = 4,
    /// <summary>A ground area that is not a road: a square, a lawn, a courtyard.</summary>
    Surface = 5,
    Terrain = 6,
    /// <summary>A mesh reconstructed from images or scans, showing whatever stood there.</summary>
    Reconstruction = 7,
}

/// <summary>
/// Where an obstacle comes from.
/// </summary>
/// <param name="Category">What kind of thing it is.</param>
/// <param name="Layer">The dataset it was imported with - the content hash of its source file -
/// or null for an obstacle that belongs to no dataset.</param>
/// <param name="ObjectId">Its identity within that dataset, a building number for instance, or
/// null.</param>
public readonly record struct ObstacleTag(ObstacleCategory Category, string? Layer = null, string? ObjectId = null);

public interface IObstacle
{
    /// <summary>
    /// Name of the obstacle. Measurement targets such as the facades of a green facade study are
    /// selected by matching a substring against it, so it carries the name of the source object
    /// (an OBJ group, for imported models). Never null.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// The category and dataset this obstacle belongs to. Purely descriptive today: every
    /// obstacle shades and stops a plant alike, whatever its tag says.
    /// </summary>
    ObstacleTag Tag { get; }

    /// <summary>
    /// Appends the obstacle's world space triangle mesh. Indices are relative to the start of
    /// <paramref name="vertices"/>, so the current count has to be added while appending.
    /// </summary>
    void AppendTriangles(List<System.Numerics.Vector3> vertices, List<int> indices);

    void ExportObj(List<System.Numerics.Vector3> points, StringBuilder obji);
    void ExportTriangles(List<System.Numerics.Vector3> points, BinaryWriter writer);
    void ExportAsPrimitivesClustered(BinaryWriter writer);
    void ExportAsPrimitivesInterleaved(BinaryWriter writer);
}
