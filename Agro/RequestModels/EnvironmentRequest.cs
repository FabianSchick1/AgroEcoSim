namespace Agro;

///<summary>
///Where the scene sits in a projected coordinate system, so that georeferenced datasets -
///buildings first, later trees, roads and terrain - land in the same place without being fitted
///to each other.
///</summary>
///<remarks>
///The scene itself stays what it always was: metres, Y up, +X east and -Z north. A point of a
///dataset at easting E, northing N and height H is placed at
///<c>(E - OriginE, H - OriginH, -(N - OriginN))</c>, turned about the vertical by
///<see cref="Rotation"/> - a pure rotation of the axes plus this translation. The subtraction happens in double precision, before anything becomes a
///<c>float</c>: a Gauss-Krueger northing is around 340,000 m, where a float resolves three
///centimetres.
///
///The buildings are the yardstick. They are metric and true to the compass, so nothing about
///them is ever scaled or rotated; a dataset that is not georeferenced (a facade scan) is the one
///that gets fitted to them.
///</remarks>
public class GeoReferenceRequest
{
    ///<summary>
    ///The coordinate system the origin is given in, as the source file names it.
    ///</summary>
    ///<example>EPSG:31256</example>
    public string? Crs { get; set; }

    ///<summary>Easting of the scene origin, metres.</summary>
    public double OriginE { get; set; }

    ///<summary>Northing of the scene origin, metres.</summary>
    public double OriginN { get; set; }

    ///<summary>Height of the scene's ground level (Y = 0), metres in the dataset's height system.</summary>
    public double OriginH { get; set; }

    ///<summary>
    ///Grid bearing, degrees clockwise from north, of the scene's -Z axis. Zero keeps the scene
    ///true to the grid (+X east, -Z north); a facade model that is not aligned with the grid keeps
    ///its own axes and the datasets are turned into them instead.
    ///</summary>
    public double Rotation { get; set; }
}

///<summary>
///One imported environment dataset taking part in a run.
///</summary>
///<remarks>
///The dataset is named by the hash of its source file, not sent along: it was uploaded once
///through <c>POST /simulation/environment</c> and the server holds it. That is what lets a
///stored request rebuild its run - continue it, fork it, open it - without the browser that
///uploaded the file.
///</remarks>
public class EnvironmentLayerRequest
{
    ///<summary>SHA-256 of the source file, lower-case hex, as the upload returned it.</summary>
    public string? Hash { get; set; }

    ///<summary>What the dataset holds: "buildings", "trees", "terrain", "roads", "surfaces" or "reconstructions".</summary>
    ///<example>buildings</example>
    public string? Kind { get; set; }

    ///<summary>File name it was uploaded under; for listings only.</summary>
    public string? Name { get; set; }

    ///<summary>
    ///Whether the layer is part of the simulated scene, i.e. shades and stops plants (default:
    ///true). A layer that is not simulated is drawn and nothing else.
    ///</summary>
    public bool? Simulate { get; set; }

    ///<summary>Ids of the objects left out of the simulated scene.</summary>
    public string[]? Excluded { get; set; }

    ///<summary>
    ///Ids of the buildings that carry the green facade. They exist twice once the facade's own
    ///detailed model is loaded - as a block in the city model and as that model - and are the
    ///target the facade model is aligned to. The simulation itself uses <see cref="Cutout"/>: the
    ///building stays and shades the scene, less the box the detailed model fills. Requests from
    ///before that list the building in <see cref="Excluded"/> instead and still run as they did.
    ///</summary>
    public string[]? FacadeBuildings { get; set; }

    public double[]? Extent { get; set; }

    //Heights come from these datasets at build time rather than being baked in at upload: trees
    //dropped before the terrain move onto it when it arrives, and a stored request still rebuilds
    //exactly the heights it ran with because it names the ground it stood on.
    //A file with several kinds of layers is named with the one that is meant: "<hash>:terrain".
    public string[]? Ground { get; set; }

    ///<summary>The dataset and the kind of layer an entry of <see cref="Ground"/> names.</summary>
    public static (string Hash, string? Kind) SplitGround(string entry)
    {
        var colon = entry.IndexOf(':');
        return colon < 0 ? (entry, null) : (entry[..colon], entry[(colon + 1)..]);
    }

    ///<summary>
    ///Where a dataset without coordinates of its own belongs, as the alignment found it or its frame file
    ///declared it. Null for a dataset that is already in map coordinates.
    ///</summary>
    public LayerPlacement? Placement { get; set; }

    ///<summary>A box taken out of the layer because a more detailed model fills it.</summary>
    public LayerCutout? Cutout { get; set; }
}
