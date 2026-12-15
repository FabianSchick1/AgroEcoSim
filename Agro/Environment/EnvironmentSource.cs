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
}

public interface IEnvironmentSource
{
	string Hash { get; }
	string Name { get; }
	ObstacleCategory Category { get; }
	bool UsesExtent { get; }
	bool UsesGround { get; }
	bool UsesKind => false;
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
	public int CheckedBuildings { get; set; }
	public double? Median { get; set; }
	public double? P90 { get; set; }
	public double? SignedMedian { get; set; }
}

public static class EnvironmentFormats
{
	public static ObstacleCategory? Detect(ReadOnlySpan<byte> source)
	{
		if (FmzkSource.IsZip(source)) return ObstacleCategory.Road;
		var head = Encoding.UTF8.GetString(source[..Math.Min(source.Length, 65536)]);
		var start = 0;
		while (start < head.Length && (char.IsWhiteSpace(head[start]) || head[start] == '﻿')) ++start;
		if (start >= head.Length) return null;
		if (head[start] == '<')
			return head.Contains("CityModel", StringComparison.Ordinal) ? ObstacleCategory.Building : null;
		if (head[start] == '{')
			return head.Contains("FeatureCollection", StringComparison.Ordinal) && head.Contains("\"Point\"", StringComparison.Ordinal)
				? ObstacleCategory.Tree : null;
		var dxf = head.Contains("SECTION", StringComparison.Ordinal)
			&& (head.Contains("HEADER", StringComparison.Ordinal) || head.Contains("ENTITIES", StringComparison.Ordinal));
		return dxf ? ObstacleCategory.Terrain : null;
	}

	public static ObstacleCategory? CategoryOfKind(string? kind) => kind?.ToLowerInvariant() switch
	{
		"buildings" => ObstacleCategory.Building,
		"trees" => ObstacleCategory.Tree,
		"terrain" => ObstacleCategory.Terrain,
		"roads" => ObstacleCategory.Road,
		"surfaces" => ObstacleCategory.Surface,
		_ => null,
	};

	public static string KindOf(ObstacleCategory category) => category switch
	{
		ObstacleCategory.Building => "buildings",
		ObstacleCategory.Tree => "trees",
		ObstacleCategory.Terrain => "terrain",
		ObstacleCategory.Road => "roads",
		ObstacleCategory.Surface => "surfaces",
		_ => category.ToString().ToLowerInvariant(),
	};

	static string Describe(ObstacleCategory category) => category switch
	{
		ObstacleCategory.Building => "a CityGML building file",
		ObstacleCategory.Tree => "a GeoJSON tree catalogue",
		ObstacleCategory.Terrain => "a DXF terrain model",
		ObstacleCategory.Road => "a Shapefile ZIP of the Flächen-Mehrzweckkarte",
		_ => "an environment file",
	};

	public static IEnvironmentSource Parse(byte[] source, string hash, string name, string? kind)
	{
		var detected = Detect(source)
			?? throw new InvalidDataException("This file is neither CityGML buildings, a GeoJSON tree catalogue, a DXF terrain model nor a Shapefile ZIP.");
		var expected = CategoryOfKind(kind);
		if (expected == ObstacleCategory.Surface) expected = ObstacleCategory.Road;
		if (expected.HasValue && expected.Value != detected)
			throw new InvalidDataException($"This is {Describe(detected)}, not {KindOf(expected.Value)}. Drop it on {KindOf(detected)}.");
		return detected switch
		{
			ObstacleCategory.Building => new CityGmlSource(source, hash, name),
			ObstacleCategory.Tree => TreeCatalogSource.Read(source, hash, name),
			ObstacleCategory.Road => FmzkSource.Read(source, hash, name),
			_ => TerrainTinSource.Read(source, hash, name),
		};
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
