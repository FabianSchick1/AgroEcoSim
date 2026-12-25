using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using AgentsSystem;

namespace Agro;

/// <summary>One object of an environment dataset - a building - and the part of the dataset's
/// mesh that is its own.</summary>
public sealed class EnvironmentObject
{
	/// <summary>Identity within the dataset, unique. The building's name where it has one (Vienna
	/// numbers its buildings), its gml:id otherwise.</summary>
	public string Id = "";
	/// <summary>Name for a listing; equal to <see cref="Id"/> unless the file gives both.</summary>
	public string Name = "";

	public int VertexFirst;
	public int VertexCount;
	/// <summary>First entry in the dataset's index array. The object's triangles are contiguous
	/// and ordered wall, roof, ground, other - see <see cref="BuildingSurfaceKind"/>.</summary>
	public int IndexFirst;
	/// <summary>Index entries (three per triangle) of each surface kind, in storage order.</summary>
	public readonly int[] IndexCounts = new int[4];
	public int IndexCount => IndexCounts[0] + IndexCounts[1] + IndexCounts[2] + IndexCounts[3];

	/// <summary>Height above its own ground, metres: the file's measured height where given,
	/// the extent of the geometry otherwise.</summary>
	public float Height;
	/// <summary>Height of its lowest point, in the dataset's height system.</summary>
	public double GroundHeight;
	public string RoofType = "";
	public int Parts;
}

/// <summary>
/// A parsed environment dataset, still in the coordinate system of its source.
/// </summary>
/// <remarks>
/// <para>
/// This is the form the server keeps: independent of where a scene puts its origin, so one upload
/// serves every run and every choice of origin. <see cref="BuildObstacles"/> turns it into
/// obstacles for one particular scene, and <see cref="EnvironmentLayerSerializer"/> into the mesh
/// the viewport draws.
/// </para>
/// <para>
/// Vertices are welded per object - a wall and the roof above it share their edge - and stored
/// once for the dataset, each object owning a contiguous run of them and a contiguous run of
/// triangles. That is the same layout the facade's group table has, so the viewport's existing
/// machinery for colouring, hiding and measuring a named part of a merged mesh applies as is.
/// </para>
/// </remarks>
public sealed class EnvironmentDataset
{
	/// <summary>SHA-256 of the source file, lower-case hex. The dataset's identity.</summary>
	public string Hash { get; }
	public string Name { get; }
	public ObstacleCategory Category { get; }
	/// <summary>The coordinate system as the file names it, or null.</summary>
	public string? Crs { get; }
	/// <summary>Its EPSG code, or 0 when the name does not carry one.</summary>
	public int Epsg { get; }

	/// <summary>Flat easting, northing, height of every vertex, in metres.</summary>
	public double[] Positions { get; }
	/// <summary>Triangles as indices into <see cref="Positions"/> (vertex indices).</summary>
	public int[] Indices { get; }
	public EnvironmentObject[] Objects { get; }

	/// <summary>Four bytes per vertex, or null for a dataset that only has a shape: red, green, blue, and
	/// <see cref="Guessed"/> and <see cref="Coloured"/>. All three colours are 0 where none is known.</summary>
	public byte[]? Appearance { get; init; }
	/// <summary>The vertex closes a gap; nothing was measured there.</summary>
	public const byte Guessed = 1;
	/// <summary>The colour is a measured one.</summary>
	public const byte Coloured = 2;

	/// <summary>Min easting, northing, height, then max, of the geometry actually read.</summary>
	public double[] Envelope { get; }

	/// <summary>
	/// A point inside the dataset that its float mesh is expressed against, and the origin a
	/// scene takes when this is the first dataset loaded: the middle of the envelope on whole
	/// metres, at the median ground height.
	/// </summary>
	public double AnchorE { get; }
	public double AnchorN { get; }
	public double AnchorH { get; }

	/// <summary>WGS84 position of the anchor in degrees, or NaN when the coordinate system is
	/// not one <see cref="GeoProjection"/> knows.</summary>
	public double AnchorLatitude { get; }
	public double AnchorLongitude { get; }

	/// <summary>Polygons the triangulator could not clip cleanly. Zero for a sound file.</summary>
	public int ForcedEars { get; }
	/// <summary>Polygons skipped as degenerate (fewer than three distinct corners, or no area).</summary>
	public int DegeneratePolygons { get; }

	public int TriangleCount => Indices.Length / 3;
	public int VertexCount => Positions.Length / 3;

	public EnvironmentReport? Report { get; init; }

	/// <summary>What a request chose for this layer beyond its file and kind. Two layers of one file can differ in it.</summary>
	public string Variant { get; internal set; } = "";
	public static string VariantOf(LayerPlacement? placement, LayerCutout? cutout) =>
		placement == null && cutout == null ? "" : $"{placement?.Key}|{cutout?.Key}";

	internal EnvironmentDataset(string hash, string name, ObstacleCategory category, string? crs, double[] positions,
		int[] indices, EnvironmentObject[] objects, int forcedEars, int degenerate, double[]? extent = null)
	{
		Hash = hash;
		Name = name;
		Category = category;
		Crs = crs;
		Epsg = GeoProjection.TryParseEpsg(crs, out var epsg) ? epsg : 0;
		Positions = positions;
		Indices = indices;
		Objects = objects;
		ForcedEars = forcedEars;
		DegeneratePolygons = degenerate;

		//Given for a dataset that is placed but too large to carry its geometry, and for one with a
		//piece cut out, whose anchor should not move because of it.
		var envelope = extent ?? EnvelopeOf(positions);
		Envelope = envelope;

		//Whole metres, so an origin taken from the anchor reads as a number a person can retype.
		AnchorE = Math.Round((envelope[0] + envelope[3]) * 0.5);
		AnchorN = Math.Round((envelope[1] + envelope[4]) * 0.5);
		var grounds = new double[objects.Length];
		for (int i = 0; i < objects.Length; ++i) grounds[i] = objects[i].GroundHeight;
		Array.Sort(grounds);
		//The median, not the minimum: one building at the bottom of a slope would otherwise put
		//the whole district on stilts.
		AnchorH = Math.Round(grounds.Length > 0 ? grounds[grounds.Length / 2] : envelope[2], 2);

		if (Epsg != 0 && GeoProjection.TryToWgs84(Epsg, AnchorE, AnchorN, AnchorH, out var lat, out var lon))
		{
			AnchorLatitude = lat;
			AnchorLongitude = lon;
		}
		else
		{
			AnchorLatitude = double.NaN;
			AnchorLongitude = double.NaN;
		}
	}

	static double[] EnvelopeOf(double[] positions)
	{
		var envelope = new[] { double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue };
		for (int i = 0; i < positions.Length; i += 3)
			for (int k = 0; k < 3; ++k)
			{
				envelope[k] = Math.Min(envelope[k], positions[i + k]);
				envelope[3 + k] = Math.Max(envelope[3 + k], positions[i + k]);
			}
		return envelope;
	}

	/// <summary>The same dataset with part of its geometry replaced.</summary>
	internal EnvironmentDataset With(double[] positions, int[] indices, EnvironmentObject[] objects, byte[]? appearance) =>
		new(Hash, Name, Category, Crs, positions, indices, objects, ForcedEars, DegeneratePolygons, Envelope) { Report = Report, Appearance = appearance };

	/// <summary>
	/// The dataset in another coordinate system; itself when it is already in that one or either of them is unknown.
	/// </summary>
	/// <remarks>Vertex by vertex. Two projections differ in scale and heading, so moving the dataset as a whole would be
	/// right at one point and centimetres to decimetres off a few hundred metres from it.</remarks>
	public EnvironmentDataset InSystem(string? crs)
	{
		if (!GeoProjection.Differ(Crs, crs, out var from, out var to)) return this;
		var positions = (double[])Positions.Clone();
		for (int i = 0; i < positions.Length; i += 3)
			if (!GeoProjection.TryConvert(from, to, positions[i], positions[i + 1], positions[i + 2], out positions[i], out positions[i + 1]))
				return this;
		double[]? envelope = null;
		if (positions.Length == 0)
		{
			//only the box is known: its corners, converted
			envelope = [double.MaxValue, double.MaxValue, Envelope[2], double.MinValue, double.MinValue, Envelope[5]];
			for (int corner = 0; corner < 4; ++corner)
			{
				if (!GeoProjection.TryConvert(from, to, Envelope[3 * (corner & 1)], Envelope[1 + 3 * (corner >> 1)], Envelope[2], out var e, out var n)) return this;
				envelope[0] = Math.Min(envelope[0], e); envelope[3] = Math.Max(envelope[3], e);
				envelope[1] = Math.Min(envelope[1], n); envelope[4] = Math.Max(envelope[4], n);
			}
		}
		return new(Hash, Name, Category, crs, positions, Indices, Objects, ForcedEars, DegeneratePolygons, envelope) { Report = Report, Appearance = Appearance };
	}

	/// <summary>
	/// Reads the buildings of a CityGML file.
	/// </summary>
	/// <exception cref="InvalidDataException">The file is not XML, or holds no building geometry.</exception>
	public static EnvironmentDataset FromCityGml(Stream source, string hash, string name)
		=> FromCityGml(CityGmlReader.Read(source), hash, name);

	public static EnvironmentDataset FromCityGml(CityGmlModel model, string hash, string name)
	{
		if (model.Buildings.Count == 0)
			throw new InvalidDataException("The file contains no buildings with geometry. Expected a CityGML file with bldg:Building elements.");

		var triangulator = new PolygonTriangulator();
		var positions = new List<double>();
		var indices = new List<int>();
		var objects = new List<EnvironmentObject>(model.Buildings.Count);
		var usedIds = new HashSet<string>(StringComparer.Ordinal);
		var weld = new Dictionary<(long, long, long), int>();
		var local = new List<int>();
		var triangles = new List<int>();
		var forced = 0;
		var degenerate = model.DegeneratePolygons;

		foreach (var building in model.Buildings)
		{
			var vertexFirst = positions.Count / 3;
			var indexFirst = indices.Count;
			weld.Clear();
			var item = new EnvironmentObject { VertexFirst = vertexFirst, IndexFirst = indexFirst, Parts = building.Parts, RoofType = building.RoofType };

			//Surface kinds in storage order, so each object's triangles are contiguous per kind.
			for (int kind = 0; kind < 4; ++kind)
			{
				var before = indices.Count;
				foreach (var surface in building.Surfaces)
				{
					if ((int)surface.Kind != kind) continue;
					foreach (var polygon in surface.Polygons)
					{
						triangles.Clear();
						if (!triangulator.Triangulate(polygon.Points, polygon.OuterCount, polygon.HoleCounts, triangles))
						{
							++degenerate;
							continue;
						}
						if (triangulator.ForcedEars > 0) ++forced;

						//Weld to the millimetre within the building: adjoining surfaces repeat
						//their shared corners, and a closed block wants them to be one vertex.
						local.Clear();
						var count = polygon.Points.Length / 3;
						for (int v = 0; v < count; ++v)
						{
							double e = polygon.Points[3 * v], n = polygon.Points[3 * v + 1], h = polygon.Points[3 * v + 2];
							var key = ((long)Math.Round(e * 1000.0), (long)Math.Round(n * 1000.0), (long)Math.Round(h * 1000.0));
							if (!weld.TryGetValue(key, out var index))
							{
								index = positions.Count / 3;
								weld.Add(key, index);
								positions.Add(e); positions.Add(n); positions.Add(h);
							}
							local.Add(index);
						}
						for (int t = 0; t + 2 < triangles.Count; t += 3)
						{
							int a = local[triangles[t]], b = local[triangles[t + 1]], c = local[triangles[t + 2]];
							if (a == b || b == c || a == c) continue; //collapsed by the weld
							indices.Add(a); indices.Add(b); indices.Add(c);
						}
					}
				}
				item.IndexCounts[kind] = indices.Count - before;
			}

			item.VertexCount = positions.Count / 3 - vertexFirst;
			if (item.IndexCount == 0)
			{
				//Nothing survived: take back whatever vertices it added and drop the object.
				positions.RemoveRange(3 * vertexFirst, positions.Count - 3 * vertexFirst);
				continue;
			}

			double low = double.MaxValue, high = double.MinValue;
			for (int v = vertexFirst; v < vertexFirst + item.VertexCount; ++v)
			{
				low = Math.Min(low, positions[3 * v + 2]);
				high = Math.Max(high, positions[3 * v + 2]);
			}
			item.GroundHeight = low;
			item.Height = (float)(double.IsNaN(building.MeasuredHeight) ? high - low : building.MeasuredHeight);

			//The name where there is one - it is what a person recognises and what a filter is
			//typed against - and unique either way, because it is also the key everything else
			//refers to the object by.
			var id = building.Name.Length > 0 ? building.Name : building.Id.Length > 0 ? building.Id : $"object{objects.Count}";
			if (!usedIds.Add(id))
			{
				var suffix = 2;
				while (!usedIds.Add($"{id}#{suffix}")) ++suffix;
				id = $"{id}#{suffix}";
			}
			item.Id = id;
			item.Name = building.Name.Length > 0 ? building.Name : id;
			objects.Add(item);
		}

		if (objects.Count == 0)
			throw new InvalidDataException("The buildings in this file have no usable surfaces.");

		return new EnvironmentDataset(hash, name, ObstacleCategory.Building, model.SrsName,
			[.. positions], [.. indices], [.. objects], forced, degenerate);
	}

	/// <summary>Name of the obstacle an object becomes. The category comes first so that a leaf
	/// area index filter can select the whole layer ("Building") or one object of it.</summary>
	public string ObstacleName(EnvironmentObject item) => $"{Category}_{item.Id}";

	/// <summary>
	/// Builds one obstacle per object, placed in a scene.
	/// </summary>
	/// <param name="origin">Where the scene's origin lies in this dataset's coordinate system.
	/// Null places the dataset's own anchor at the origin.</param>
	/// <param name="excluded">Ids of the objects to leave out.</param>
	public List<IObstacle> BuildObstacles(GeoReferenceRequest? origin, IReadOnlyCollection<string>? excluded = null)
	{
		double oe = origin?.OriginE ?? AnchorE, on = origin?.OriginN ?? AnchorN, oh = origin?.OriginH ?? AnchorH;
		var turn = (origin?.Rotation ?? 0.0) * Math.PI / 180.0;
		double cos = Math.Cos(turn), sin = Math.Sin(turn);
		var skip = excluded?.Count > 0 ? new HashSet<string>(excluded, StringComparer.Ordinal) : null;
		var result = new List<IObstacle>(Objects.Length);
		foreach (var item in Objects)
		{
			if (skip?.Contains(item.Id) ?? false) continue;

			//The origin comes off in double precision; only the remainder becomes a float.
			var vertices = new Vector3[item.VertexCount];
			for (int v = 0; v < vertices.Length; ++v)
			{
				var p = 3 * (item.VertexFirst + v);
				vertices[v] = ToScene(Positions[p] - oe, Positions[p + 1] - on, Positions[p + 2] - oh, cos, sin);
			}
			var count = item.IndexCount;
			var triangles = new int[count];
			for (int i = 0; i < count; ++i)
				triangles[i] = Indices[item.IndexFirst + i] - item.VertexFirst;

			var obstacle = new MeshObstacle(ObstacleName(item), vertices, triangles, new ObstacleTag(Category, Hash, item.Id));
			if (obstacle.TriangleCount > 0) result.Add(obstacle);
		}
		return result;
	}

	/// <summary>
	/// Easting, height, northing offsets to the scene's axes: +X east, +Y up, -Z north.
	/// </summary>
	/// <remarks>A proper rotation (determinant +1), so an outward-wound surface stays outward
	/// wound. It is the same mapping the OBJ import applies as RH_rightPX_upPZ.</remarks>
	public static Vector3 ToScene(double east, double north, double up) => new((float)east, (float)up, (float)-north);

	public static Vector3 ToScene(double east, double north, double up, double cos, double sin) =>
		new((float)(east * cos - north * sin), (float)up, (float)(-east * sin - north * cos));
}
