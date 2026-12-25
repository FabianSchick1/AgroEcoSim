using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AgentsSystem;

namespace Agro;

public sealed class TreeCatalogSource : IEnvironmentSource
{
	public readonly struct Tree(double x, double y, byte heightClass, byte crownClass, int circumference, string id, string species)
	{
		public readonly double X = x, Y = y;
		public readonly byte HeightClass = heightClass, CrownClass = crownClass;
		public readonly int Circumference = circumference;
		public readonly string Id = id, Species = species;
	}

	static readonly double[] HeightByClass = [8.0, 2.5, 8.0, 13.0, 18.0, 23.0, 28.0, 33.0, 37.0];
	static readonly double[] CrownByClass = [5.0, 1.5, 5.0, 8.0, 11.0, 14.0, 17.0, 20.0, 23.0];
	const int TrunkSides = 6;

	public string Hash { get; }
	public string Name { get; }
	public ObstacleCategory Category => ObstacleCategory.Tree;
	public bool UsesExtent => true;
	public bool UsesGround => true;
	public long Bytes => Trees.Length * 64L;
	public readonly Tree[] Trees;
	public readonly int SourceEpsg;
	public readonly bool LonLat;

	TreeCatalogSource(string hash, string name, Tree[] trees, int sourceEpsg, bool lonLat)
	{
		Hash = hash;
		Name = name;
		Trees = trees;
		SourceEpsg = sourceEpsg;
		LonLat = lonLat;
	}

	public static TreeCatalogSource Read(byte[] source, string hash, string name)
	{
		using var document = JsonDocument.Parse(source, new JsonDocumentOptions { AllowTrailingCommas = true });
		var root = document.RootElement;
		string? crsName = null;
		if (root.TryGetProperty("crs", out var crs) && crs.TryGetProperty("properties", out var crsProperties)
			&& crsProperties.TryGetProperty("name", out var crsNameElement))
			crsName = crsNameElement.GetString();

		var lonLat = true;
		var epsg = 4326;
		if (crsName != null && !crsName.Contains("CRS84", StringComparison.OrdinalIgnoreCase))
		{
			if (!GeoProjection.TryParseEpsg(crsName, out epsg))
				throw new InvalidDataException($"The tree catalogue names a coordinate system this server does not know: {crsName}.");
			lonLat = epsg == 4326;
		}

		if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException("The file is not a GeoJSON FeatureCollection.");

		var trees = new List<Tree>(features.GetArrayLength());
		var species = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var feature in features.EnumerateArray())
		{
			if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object) continue;
			if (!geometry.TryGetProperty("type", out var type) || type.GetString() != "Point") continue;
			var coordinates = geometry.GetProperty("coordinates");
			if (coordinates.GetArrayLength() < 2) continue;
			var x = coordinates[0].GetDouble();
			var y = coordinates[1].GetDouble();
			if (!double.IsFinite(x) || !double.IsFinite(y)) continue;

			feature.TryGetProperty("properties", out var properties);
			var id = Text(properties, "BAUM_ID") ?? Text(properties, "OBJECTID") ?? (feature.TryGetProperty("id", out var fid) ? fid.ToString() : $"tree{trees.Count}");
			var art = Text(properties, "GATTUNG_ART") ?? "";
			if (!species.TryGetValue(art, out var interned)) species[art] = interned = art;
			trees.Add(new Tree(x, y, ClassOf(properties, "BAUMHOEHE", HeightByClass.Length), ClassOf(properties, "KRONENDURCHMESSER", CrownByClass.Length),
				Number(properties, "STAMMUMFANG"), id, interned));
		}
		if (trees.Count == 0) throw new InvalidDataException("The GeoJSON holds no point features, so no trees.");
		return new TreeCatalogSource(hash, name, [.. trees], epsg, lonLat);
	}

	static string? Text(JsonElement properties, string name)
	{
		if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(name, out var value)) return null;
		return value.ValueKind switch
		{
			JsonValueKind.String => value.GetString(),
			JsonValueKind.Number => value.GetRawText(),
			_ => null,
		};
	}

	static int Number(JsonElement properties, string name)
	{
		if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(name, out var value)) return 0;
		return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
	}

	//The class CODE, not its text: a handful of records pair a code with another class's text
	//(code 4 with ">21 m"), and the code is the field the catalogue is filtered and kept by.
	static byte ClassOf(JsonElement properties, string name, int classes)
	{
		var value = Number(properties, name);
		return (byte)(value > 0 && value < classes ? value : 0);
	}

	public EnvironmentDataset Build(EnvironmentBuildOptions options)
	{
		var extent = options.Extent;
		var targetEpsg = GeoProjection.TryParseEpsg(options.Crs, out var parsed) ? parsed : 0;
		var reproject = LonLat || (targetEpsg != 0 && SourceEpsg != targetEpsg);
		if (reproject && (targetEpsg == 0 || !GeoProjection.IsKnown(targetEpsg)))
			throw new InvalidDataException("The trees need a projected coordinate system to be placed in; load the buildings first.");
		if (!LonLat && reproject && !GeoProjection.IsKnown(SourceEpsg))
			throw new InvalidDataException($"The tree catalogue is in EPSG:{SourceEpsg}, which this server cannot convert.");

		double[]? window = null;
		if (extent != null && reproject)
			window = Window(extent, targetEpsg);

		var ground = options.Ground ?? new GroundModel();
		var positions = new List<double>();
		var indices = new List<int>();
		var objects = new List<EnvironmentObject>();
		var usedIds = new HashSet<string>(StringComparer.Ordinal);
		var report = new EnvironmentReport();
		var sphere = UnitSphere.Value;

		foreach (var tree in Trees)
		{
			double e = tree.X, n = tree.Y;
			if (reproject)
			{
				double lat, lon;
				if (LonLat) { lon = tree.X; lat = tree.Y; }
				else if (!GeoProjection.TryToWgs84(SourceEpsg, tree.X, tree.Y, 0.0, out lat, out lon)) continue;
				if (window != null && (lon < window[0] || lon > window[2] || lat < window[1] || lat > window[3])) continue;
				if (!GeoProjection.TryFromWgs84(targetEpsg, lat, lon, 0.0, out e, out n)) continue;
			}
			if (!EnvironmentFormats.Inside(extent, e, n)) continue;

			var source = ground.Sample(e, n, out var baseHeight);
			switch (source)
			{
				case GroundSource.Terrain: ++report.OnTerrain; break;
				case GroundSource.Building: ++report.OnBuildings; break;
				default: ++report.OnNothing; break;
			}
			var unknown = tree.HeightClass == 0 || tree.CrownClass == 0;
			if (unknown) ++report.UnknownSize;

			var height = HeightByClass[tree.HeightClass];
			var radius = 0.5 * CrownByClass[tree.CrownClass];
			var vertical = Math.Min(radius, 0.35 * height);
			var centre = baseHeight + height - vertical;
			var trunk = Math.Max(0.1, tree.Circumference / 100.0 / (2.0 * Math.PI));

			var item = new EnvironmentObject
			{
				VertexFirst = positions.Count / 3,
				IndexFirst = indices.Count,
				Height = (float)height,
				GroundHeight = baseHeight,
				RoofType = unknown ? $"{tree.Species} (size unknown)" : tree.Species,
				Parts = 1,
			};
			var first = item.VertexFirst;
			for (int k = 0; k < TrunkSides; ++k)
			{
				var angle = 2.0 * Math.PI * k / TrunkSides;
				double de = trunk * Math.Cos(angle), dn = trunk * Math.Sin(angle);
				positions.Add(e + de); positions.Add(n + dn); positions.Add(baseHeight);
				positions.Add(e + de); positions.Add(n + dn); positions.Add(centre);
			}
			for (int k = 0; k < TrunkSides; ++k)
			{
				int b0 = first + 2 * k, t0 = b0 + 1, b1 = first + 2 * ((k + 1) % TrunkSides), t1 = b1 + 1;
				indices.Add(b0); indices.Add(b1); indices.Add(t1);
				indices.Add(b0); indices.Add(t1); indices.Add(t0);
			}
			var crownFirst = positions.Count / 3;
			for (int v = 0; v < sphere.Points.Length; v += 3)
			{
				positions.Add(e + radius * sphere.Points[v]);
				positions.Add(n + radius * sphere.Points[v + 1]);
				positions.Add(centre + vertical * sphere.Points[v + 2]);
			}
			foreach (var index in sphere.Triangles) indices.Add(crownFirst + index);

			item.VertexCount = positions.Count / 3 - first;
			item.IndexCounts[3] = indices.Count - item.IndexFirst;
			var id = tree.Id;
			if (!usedIds.Add(id))
			{
				var suffix = 2;
				while (!usedIds.Add($"{id}#{suffix}")) ++suffix;
				id = $"{id}#{suffix}";
			}
			item.Id = id;
			item.Name = tree.Species.Length > 0 ? tree.Species : id;
			objects.Add(item);
		}

		if (objects.Count == 0)
			throw new InvalidDataException("No tree of this catalogue stands within the loaded buildings. Wrong district, or a different coordinate system?");
		report.Objects = objects.Count;
		report.Triangles = indices.Count / 3;
		return new EnvironmentDataset(Hash, Name, ObstacleCategory.Tree, options.Crs, [.. positions], [.. indices], [.. objects], 0, 0)
		{
			Report = report,
		};
	}

	static double[] Window(double[] extent, int epsg)
	{
		double minLat = double.MaxValue, minLon = double.MaxValue, maxLat = double.MinValue, maxLon = double.MinValue;
		foreach (var (e, n) in new[] { (extent[0], extent[1]), (extent[2], extent[1]), (extent[0], extent[3]), (extent[2], extent[3]) })
		{
			if (!GeoProjection.TryToWgs84(epsg, e, n, 0.0, out var lat, out var lon)) continue;
			minLat = Math.Min(minLat, lat); maxLat = Math.Max(maxLat, lat);
			minLon = Math.Min(minLon, lon); maxLon = Math.Max(maxLon, lon);
		}
		const double margin = 0.002;
		return [minLon - margin, minLat - margin, maxLon + margin, maxLat + margin];
	}

	internal sealed class Sphere(double[] points, int[] triangles)
	{
		public readonly double[] Points = points;
		public readonly int[] Triangles = triangles;
	}

	static readonly Lazy<Sphere> UnitSphere = new(() => SphereOf(1));

	/// <summary>A unit sphere of 20 x 4^<paramref name="level"/> triangles.</summary>
	internal static Sphere SphereOf(int level)
	{
		var t = (1.0 + Math.Sqrt(5.0)) / 2.0;
		var points = new List<(double X, double Y, double Z)>
		{
			(-1, t, 0), (1, t, 0), (-1, -t, 0), (1, -t, 0),
			(0, -1, t), (0, 1, t), (0, -1, -t), (0, 1, -t),
			(t, 0, -1), (t, 0, 1), (-t, 0, -1), (-t, 0, 1),
		};
		int[] faces =
		[
			0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11,
			1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
			3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9,
			4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1,
		];
		for (int step = 0; step < level; ++step)
		{
			//on the sphere again, so that a further step divides evenly
			for (int i = 0; step > 0 && i < points.Count; ++i)
			{
				var (x, y, z) = points[i];
				var length = Math.Sqrt(x * x + y * y + z * z);
				points[i] = (x / length, y / length, z / length);
			}
			var middle = new Dictionary<(int, int), int>();
			int Middle(int a, int b)
			{
				var key = a < b ? (a, b) : (b, a);
				if (middle.TryGetValue(key, out var index)) return index;
				var (ax, ay, az) = points[a];
				var (bx, by, bz) = points[b];
				points.Add(((ax + bx) / 2, (ay + by) / 2, (az + bz) / 2));
				middle[key] = points.Count - 1;
				return points.Count - 1;
			}
			var triangles = new List<int>(4 * faces.Length);
			for (int f = 0; f < faces.Length; f += 3)
			{
				int a = faces[f], b = faces[f + 1], c = faces[f + 2];
				int ab = Middle(a, b), bc = Middle(b, c), ca = Middle(c, a);
				triangles.AddRange([a, ab, ca, b, bc, ab, c, ca, bc, ab, bc, ca]);
			}
			faces = [.. triangles];
		}
		var flat = new double[points.Count * 3];
		for (int i = 0; i < points.Count; ++i)
		{
			var (x, y, z) = points[i];
			var length = Math.Sqrt(x * x + y * y + z * z);
			flat[3 * i] = x / length;
			flat[3 * i + 1] = -z / length;
			flat[3 * i + 2] = y / length;
		}
		return new Sphere(flat, faces);
	}
}
