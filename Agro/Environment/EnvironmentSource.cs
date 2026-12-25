using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AgentsSystem;

namespace Agro;

public sealed class EnvironmentBuildOptions
{
	public double[]? Extent { get; init; }
	public GroundModel? Ground { get; init; }
	public string? Crs { get; init; }
	public ObstacleCategory? Category { get; init; }
	/// <summary>Where a source without coordinates of its own belongs.</summary>
	public LayerPlacement? Placement { get; init; }
	/// <summary>A box the layer leaves free for a more detailed model.</summary>
	public LayerCutout? Cutout { get; init; }
}

public interface IEnvironmentSource
{
	string Hash { get; }
	string Name { get; }
	ObstacleCategory Category { get; }
	bool UsesExtent { get; }
	bool UsesGround { get; }
	bool UsesKind => false;
	/// <summary>Whether the file has a layer of this kind.</summary>
	bool Holds(ObstacleCategory category) => category == Category;
	/// <summary>Whether the file does not say where it belongs, so that a placement has to.</summary>
	bool UsesPlacement => false;
	long Bytes { get; }
	EnvironmentDataset Build(EnvironmentBuildOptions options);
}

public sealed class EnvironmentReport
{
	public int Objects { get; set; }
	public int Triangles { get; set; }
	public int OnTerrain { get; set; }
	public int OnBuildings { get; set; }
	public int OnNothing { get; set; }
	public int UnknownSize { get; set; }
	/// <summary>False for a mesh too large for the layer blob: placed, but neither drawn nor simulated.</summary>
	public bool Drawn { get; set; } = true;
	public int CheckedBuildings { get; set; }
	public double? Median { get; set; }
	public double? P90 { get; set; }
	public double? SignedMedian { get; set; }
	/// <summary>For a layer that was made from a scan.</summary>
	public ReconstructionReport? Reconstruction { get; set; }
}

/// <summary>
/// One kind of file the importer understands. A new modality is one more entry in <see cref="EnvironmentFormats.All"/>.
/// </summary>
/// <param name="Categories">What its layers can hold; the first is what it is when nobody says.</param>
/// <param name="Description">Completes "This is ...".</param>
/// <param name="Matches">Recognises the content, from the whole file and its first 64 KiB as text without leading white space.
/// The file's name and the section it was dropped on are not evidence.</param>
public sealed record EnvironmentFormat(ObstacleCategory[] Categories, string Description, EnvironmentFormat.Test Matches,
	Func<byte[], string, string, IEnvironmentSource> Read)
{
	public delegate bool Test(ReadOnlySpan<byte> source, string head);
	public ObstacleCategory Category => Categories[0];
}

public static class EnvironmentFormats
{
	/// <summary>Tried in this order.</summary>
	public static readonly EnvironmentFormat[] All =
	[
		new([ObstacleCategory.Building, ObstacleCategory.Tree, ObstacleCategory.Terrain], "a reconstruction of a scan",
			(source, _) => ReconstructionSource.Matches(source), (source, hash, name) => new ReconstructionSource(source, hash, name)),
		new([ObstacleCategory.Road, ObstacleCategory.Surface], "a Shapefile ZIP of the Flächen-Mehrzweckkarte",
			(source, _) => FmzkSource.IsZip(source), FmzkSource.Read),
		new([ObstacleCategory.Building], "a CityGML building file",
			(_, head) => head.StartsWith('<') && Has(head, "CityModel"), (source, hash, name) => new CityGmlSource(source, hash, name)),
		new([ObstacleCategory.Tree], "a GeoJSON tree catalogue",
			(_, head) => head.StartsWith('{') && Has(head, "FeatureCollection") && Has(head, "\"Point\""), TreeCatalogSource.Read),
		new([ObstacleCategory.Terrain], "a DXF terrain model",
			(_, head) => !head.StartsWith('<') && !head.StartsWith('{') && Has(head, "SECTION") && (Has(head, "HEADER") || Has(head, "ENTITIES")), TerrainTinSource.Read),
		Mesh("a glTF mesh", GltfReader.Matches, GltfReader.Read),
		Mesh("a PLY mesh", (source, _) => PlyReader.Matches(source), source => PlyReader.Read(source)),
		Mesh("an STL mesh", StlReader.Matches, source => StlReader.Read(source)),
		Mesh("an OBJ mesh", (_, head) => ObjReader.Matches(head), source => ObjReader.Read(source)),
	];

	static EnvironmentFormat Mesh(string description, EnvironmentFormat.Test matches, Func<byte[], MeshModel> read) =>
		new([ObstacleCategory.Reconstruction], description, matches, (source, hash, name) => new MeshSource(read(source), hash, name));

	static bool Has(string text, string part) => text.Contains(part, StringComparison.Ordinal);

	static readonly (ObstacleCategory Category, string Kind)[] Kinds =
	[
		(ObstacleCategory.Building, "buildings"), (ObstacleCategory.Tree, "trees"), (ObstacleCategory.Terrain, "terrain"),
		(ObstacleCategory.Road, "roads"), (ObstacleCategory.Surface, "surfaces"), (ObstacleCategory.Reconstruction, "reconstructions"),
	];

	public static EnvironmentFormat? FormatOf(ReadOnlySpan<byte> source)
	{
		var head = Encoding.UTF8.GetString(source[..Math.Min(source.Length, 65536)]);
		var start = 0;
		while (start < head.Length && (char.IsWhiteSpace(head[start]) || head[start] == '\uFEFF')) ++start;
		head = head[start..];
		foreach (var format in All)
			if (format.Matches(source, head)) return format;
		return null;
	}

	public static ObstacleCategory? Detect(ReadOnlySpan<byte> source) => FormatOf(source)?.Category;

	public static ObstacleCategory? CategoryOfKind(string? kind)
	{
		foreach (var (category, name) in Kinds)
			if (string.Equals(name, kind, StringComparison.OrdinalIgnoreCase)) return category;
		return null;
	}

	public static string KindOf(ObstacleCategory category)
	{
		foreach (var (known, name) in Kinds)
			if (known == category) return name;
		return category.ToString().ToLowerInvariant();
	}

	public static IEnvironmentSource Parse(byte[] source, string hash, string name, string? kind)
	{
		var format = FormatOf(source) ?? throw new InvalidDataException(
			"This file is neither CityGML buildings, a GeoJSON tree catalogue, a DXF terrain model, a Shapefile ZIP, a triangle mesh (GLB, glTF, OBJ, PLY, STL) nor a finished reconstruction.");
		if (CategoryOfKind(kind) is { } expected && Array.IndexOf(format.Categories, expected) < 0)
			throw new InvalidDataException($"This is {format.Description}, not {KindOf(expected)}. Drop it on {KindOf(format.Category)}.");
		return format.Read(source, hash, name);
	}

	/// <summary>
	/// Builds the layer a request describes: the source's own geometry, then the steps every kind of source shares.
	/// </summary>
	public static EnvironmentDataset BuildLayer(IEnvironmentSource source, EnvironmentBuildOptions options)
	{
		var dataset = source.Build(options).InSystem(options.Crs);
		if (options.Cutout != null) dataset = options.Cutout.Apply(dataset);
		var variant = EnvironmentDataset.VariantOf(source.UsesPlacement ? options.Placement : null, options.Cutout);
		//a source may hand out one dataset for every layer
		if (dataset.Variant != variant) dataset = dataset.With(dataset.Positions, dataset.Indices, dataset.Objects, dataset.Appearance);
		dataset.Variant = variant;
		return dataset;
	}

	public static double[]? ParseExtent(string? text)
	{
		if (string.IsNullOrWhiteSpace(text)) return null;
		var parts = text.Split(',');
		if (parts.Length != 4) throw new InvalidDataException("An extent is four numbers: min easting, min northing, max easting, max northing.");
		var result = new double[4];
		for (int i = 0; i < 4; ++i)
			if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]) || !double.IsFinite(result[i]))
				throw new InvalidDataException($"'{parts[i]}' is not a number in the extent.");
		if (result[2] <= result[0] || result[3] <= result[1]) throw new InvalidDataException("The extent is empty.");
		return result;
	}

	public static string KeyOf(double[]? extent) => extent == null ? ""
		: string.Join(",", Array.ConvertAll(extent, v => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture)));

	public static bool Inside(double[]? extent, double e, double n) =>
		extent == null || (e >= extent[0] && e <= extent[2] && n >= extent[1] && n <= extent[3]);
}

public sealed class CityGmlSource : IEnvironmentSource
{
	readonly EnvironmentDataset Dataset;

	public CityGmlSource(byte[] source, string hash, string name)
	{
		using var stream = new MemoryStream(source, writable: false);
		Dataset = EnvironmentDataset.FromCityGml(stream, hash, name);
	}

	public string Hash => Dataset.Hash;
	public string Name => Dataset.Name;
	public ObstacleCategory Category => ObstacleCategory.Building;
	public bool UsesExtent => false;
	public bool UsesGround => false;
	public long Bytes => Dataset.Positions.LongLength * sizeof(double) + Dataset.Indices.LongLength * sizeof(int);
	public EnvironmentDataset Build(EnvironmentBuildOptions options) => Dataset;
}
