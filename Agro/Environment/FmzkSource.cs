using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using AgentsSystem;

namespace Agro;

public sealed class FmzkSource : IEnvironmentSource
{
	const double MaxEdge = 12.0;
	const int MaxDepth = 16;
	public const double Lift = 0.1;

	public static readonly string[] RoadClasses =
	[
		"Fahrbahn", "Gehsteig", "Gehweg, Radweg", "Zebrastreifen", "Ruhender Verkehr", "Verkehrsinsel", "Fußgängerzone",
		"Private Verkehrsfläche", "Sonstige Verkehrsfläche", "Fahrbahnschwelle", "Schienenbereich",
		"Gleiskörper Wiener Linien", "Gleiskörper Bahn",
	];

	public static readonly string[] SurfaceClasses =
	[
		"Befestigte Fläche", "Innenhof", "Grünfläche", "Sonstige Grünfläche", "Wiese", "Wald", "Sportfeld",
		"Natürliches Gewässer", "Sonstige Gewässerfläche", "Gerinne", "Schwimmbecken", "Baustelle",
	];

	sealed class Shape(int classIndex, double[] box, int[] rings, double[] xy)
	{
		public readonly int Class = classIndex;
		public readonly double[] Box = box;
		public readonly int[] Rings = rings;
		public readonly double[] Xy = xy;
	}

	public string Hash { get; }
	public string Name { get; }
	public ObstacleCategory Category => ObstacleCategory.Road;
	public bool UsesExtent => true;
	public bool UsesGround => true;
	public bool UsesKind => true;
	public bool Holds(ObstacleCategory category) => category is ObstacleCategory.Road or ObstacleCategory.Surface;
	public long Bytes { get; }
	readonly List<string> Classes;
	readonly List<Shape> Shapes;
	readonly double[] Box;
	/// <summary>The system its .prj names, or null; the layer is then taken to be in the scene's.</summary>
	readonly string? Crs;

	FmzkSource(string hash, string name, List<string> classes, List<Shape> shapes, double[] box, string? crs)
	{
		Crs = crs;
		Hash = hash;
		Name = name;
		Classes = classes;
		Shapes = shapes;
		Box = box;
		long bytes = 0;
		foreach (var shape in shapes) bytes += shape.Xy.LongLength * sizeof(double) + 64;
		Bytes = bytes;
	}

	public static bool IsZip(ReadOnlySpan<byte> source) => source.Length > 4 && source[0] == 'P' && source[1] == 'K' && source[2] == 3 && source[3] == 4;

	public static FmzkSource Read(byte[] source, string hash, string name)
	{
		using var archive = new ZipArchive(new MemoryStream(source, writable: false), ZipArchiveMode.Read);
		ZipArchiveEntry? shp = null, dbf = null, cpg = null, prj = null;
		foreach (var entry in archive.Entries)
		{
			var extension = Path.GetExtension(entry.Name).ToLowerInvariant();
			if (extension == ".shp" && shp == null) shp = entry;
			else if (extension == ".dbf" && dbf == null) dbf = entry;
			else if (extension == ".cpg" && cpg == null) cpg = entry;
			else if (extension == ".prj" && prj == null) prj = entry;
		}
		if (shp == null || dbf == null)
			throw new InvalidDataException("The ZIP holds no Shapefile (.shp with its .dbf). Expected the Flächen-Mehrzweckkarte of Stadt Wien.");

		var encoding = Encoding.UTF8;
		if (cpg != null)
		{
			using var reader = new StreamReader(cpg.Open());
			var name1 = reader.ReadToEnd().Trim();
			if (name1.Contains("1252", StringComparison.Ordinal) || name1.Contains("8859", StringComparison.Ordinal)) encoding = Encoding.Latin1;
		}

		var layers = ReadLayerColumn(ReadAll(dbf), encoding);
		var classes = new List<string>();
		var classIndex = new Dictionary<string, int>(StringComparer.Ordinal);
		var shapes = new List<Shape>();
		var box = new[] { double.MaxValue, double.MaxValue, double.MinValue, double.MinValue };
		var data = ReadAll(shp);
		var span = data.AsSpan();
		if (span.Length < 100 || BinaryPrimitives.ReadInt32BigEndian(span) != 9994)
			throw new InvalidDataException("The .shp in the ZIP is not a Shapefile.");

		var pos = 100;
		var record = 0;
		while (pos + 8 <= span.Length)
		{
			var length = 2 * BinaryPrimitives.ReadInt32BigEndian(span[(pos + 4)..]);
			var content = span.Slice(pos + 8, Math.Min(length, span.Length - pos - 8));
			pos += 8 + length;
			var index = record++;
			if (content.Length < 44) continue;
			var type = BinaryPrimitives.ReadInt32LittleEndian(content);
			if (type != 5 && type != 15 && type != 25) continue;
			if (index >= layers.Count) continue;
			var layer = layers[index];
			if (Array.IndexOf(RoadClasses, layer) < 0 && Array.IndexOf(SurfaceClasses, layer) < 0) continue;

			var shapeBox = new double[4];
			for (int k = 0; k < 4; ++k) shapeBox[k] = BinaryPrimitives.ReadDoubleLittleEndian(content[(4 + 8 * k)..]);
			var parts = BinaryPrimitives.ReadInt32LittleEndian(content[36..]);
			var points = BinaryPrimitives.ReadInt32LittleEndian(content[40..]);
			if (parts <= 0 || points < 3 || 44 + 4 * parts + 16 * points > content.Length) continue;
			var rings = new int[parts + 1];
			for (int p = 0; p < parts; ++p) rings[p] = BinaryPrimitives.ReadInt32LittleEndian(content[(44 + 4 * p)..]);
			rings[parts] = points;
			var xy = new double[2 * points];
			var first = 44 + 4 * parts;
			for (int i = 0; i < 2 * points; ++i) xy[i] = BinaryPrimitives.ReadDoubleLittleEndian(content[(first + 8 * i)..]);

			if (!classIndex.TryGetValue(layer, out var c))
			{
				c = classes.Count;
				classes.Add(layer);
				classIndex[layer] = c;
			}
			shapes.Add(new Shape(c, shapeBox, rings, xy));
			box[0] = Math.Min(box[0], shapeBox[0]); box[1] = Math.Min(box[1], shapeBox[1]);
			box[2] = Math.Max(box[2], shapeBox[2]); box[3] = Math.Max(box[3], shapeBox[3]);
		}
		if (shapes.Count == 0)
			throw new InvalidDataException("The Shapefile has no road or open-space polygons (LAYER Fahrbahn, Gehsteig, Grünfläche, ...).");
		return new FmzkSource(hash, name, classes, shapes, box, prj == null ? null : FrameDocument.CrsOfPrj(Encoding.UTF8.GetString(ReadAll(prj))));
	}

	static byte[] ReadAll(ZipArchiveEntry entry)
	{
		using var stream = entry.Open();
		using var memory = new MemoryStream();
		stream.CopyTo(memory);
		return memory.ToArray();
	}

	static List<string> ReadLayerColumn(byte[] dbf, Encoding encoding)
	{
		var span = dbf.AsSpan();
		var count = BinaryPrimitives.ReadInt32LittleEndian(span[4..]);
		var headerLength = BinaryPrimitives.ReadInt16LittleEndian(span[8..]);
		var recordLength = BinaryPrimitives.ReadInt16LittleEndian(span[10..]);
		int offset = 1, layerOffset = -1, layerLength = 0;
		for (int f = 32; f + 32 <= headerLength && span[f] != 0x0D; f += 32)
		{
			var fieldName = Encoding.ASCII.GetString(span.Slice(f, 11)).TrimEnd('\0');
			var fieldLength = span[f + 16];
			if (fieldName == "LAYER") { layerOffset = offset; layerLength = fieldLength; }
			offset += fieldLength;
		}
		if (layerOffset < 0) throw new InvalidDataException("The Shapefile has no LAYER attribute, so it is not the Flächen-Mehrzweckkarte.");
		var result = new List<string>(count);
		for (int r = 0; r < count; ++r)
		{
			var start = headerLength + r * recordLength + layerOffset;
			if (start + layerLength > span.Length) break;
			result.Add(encoding.GetString(span.Slice(start, layerLength)).Trim());
		}
		return result;
	}

	/// <summary>The same map sheet with its corners in another coordinate system.</summary>
	FmzkSource InSystem(string? crs)
	{
		if (!GeoProjection.Differ(Crs, crs, out var from, out var to)) return this;
		var shapes = new List<Shape>(Shapes.Count);
		var all = new[] { double.MaxValue, double.MaxValue, double.MinValue, double.MinValue };
		foreach (var shape in Shapes)
		{
			var xy = new double[shape.Xy.Length];
			var box = new[] { double.MaxValue, double.MaxValue, double.MinValue, double.MinValue };
			for (int i = 0; i < xy.Length; i += 2)
			{
				if (!GeoProjection.TryConvert(from, to, shape.Xy[i], shape.Xy[i + 1], 0.0, out xy[i], out xy[i + 1])) return this;
				for (int k = 0; k < 2; ++k)
				{
					box[k] = Math.Min(box[k], xy[i + k]);
					box[2 + k] = Math.Max(box[2 + k], xy[i + k]);
				}
			}
			for (int k = 0; k < 2; ++k)
			{
				all[k] = Math.Min(all[k], box[k]);
				all[2 + k] = Math.Max(all[2 + k], box[2 + k]);
			}
			shapes.Add(new Shape(shape.Class, box, shape.Rings, xy));
		}
		return new FmzkSource(Hash, Name, Classes, shapes, all, crs);
	}

	public EnvironmentDataset Build(EnvironmentBuildOptions options)
	{
		var source = InSystem(options.Crs);
		if (source != this) return source.Build(options);
		var category = options.Category == ObstacleCategory.Surface ? ObstacleCategory.Surface : ObstacleCategory.Road;
		var wanted = category == ObstacleCategory.Surface ? SurfaceClasses : RoadClasses;
		var extent = options.Extent;
		var ground = options.Ground ?? new GroundModel();
		var triangulator = new PolygonTriangulator();
		var report = new EnvironmentReport();

		var byClass = new SortedDictionary<int, List<Shape>>();
		foreach (var shape in Shapes)
		{
			if (Array.IndexOf(wanted, Classes[shape.Class]) < 0) continue;
			if (extent != null && (shape.Box[2] < extent[0] || shape.Box[0] > extent[2] || shape.Box[3] < extent[1] || shape.Box[1] > extent[3])) continue;
			if (!byClass.TryGetValue(Array.IndexOf(wanted, Classes[shape.Class]), out var list)) byClass[Array.IndexOf(wanted, Classes[shape.Class])] = list = [];
			list.Add(shape);
		}
		if (byClass.Count == 0)
			throw new InvalidDataException(
				$"The map sheet (E {Box[0]:F0}-{Box[2]:F0}, N {Box[1]:F0}-{Box[3]:F0}) has no {(category == ObstacleCategory.Surface ? "open space" : "roads")} within the loaded buildings" +
				(extent != null ? $" (E {extent[0]:F0}-{extent[2]:F0}, N {extent[1]:F0}-{extent[3]:F0})" : "") + ". Wrong sheet?");

		var positions = new List<double>();
		var indices = new List<int>();
		var objects = new List<EnvironmentObject>();
		var weld = new Dictionary<(long, long), int>();
		var points = new List<double>();
		var holes = new List<int>();
		var triangles = new List<int>();
		var heights = new List<double>();

		foreach (var (classOrder, shapes) in byClass)
		{
			weld.Clear();
			var item = new EnvironmentObject { VertexFirst = positions.Count / 3, IndexFirst = indices.Count, Parts = shapes.Count };
			foreach (var shape in shapes)
			{
				var fallback = Fallback(shape, ground, out var onTerrain, out var touchesTerrain);
				var used = AppendShape(shape, triangulator, points, holes, triangles, ground, fallback, touchesTerrain, extent, positions, indices, weld);
				if (!used) continue;
				if (onTerrain) ++report.OnTerrain;
				else if (!double.IsNaN(fallback)) ++report.OnBuildings;
				else ++report.OnNothing;
			}
			item.VertexCount = positions.Count / 3 - item.VertexFirst;
			item.IndexCounts[3] = indices.Count - item.IndexFirst;
			if (item.IndexCount == 0)
			{
				positions.RemoveRange(3 * item.VertexFirst, positions.Count - 3 * item.VertexFirst);
				continue;
			}
			heights.Clear();
			var low = double.MaxValue;
			for (int v = item.VertexFirst; v < item.VertexFirst + item.VertexCount; ++v) low = Math.Min(low, positions[3 * v + 2]);
			item.GroundHeight = low - Lift;
			item.Id = wanted[classOrder];
			item.Name = wanted[classOrder];
			item.RoofType = wanted[classOrder];
			objects.Add(item);
		}

		report.Objects = objects.Count;
		report.Triangles = indices.Count / 3;
		return new EnvironmentDataset(Hash, Name, category, options.Crs, [.. positions], [.. indices], [.. objects], 0, 0)
		{
			Report = report,
		};
	}

	//Where the terrain is missing, one height for the whole polygon: sampling the nearest plinth per
	//vertex would step a road up and down between the buildings that line it.
	static double Fallback(Shape shape, GroundModel ground, out bool onTerrain, out bool touchesTerrain)
	{
		onTerrain = true;
		touchesTerrain = false;
		var samples = new List<double>();
		for (int i = 0; i < shape.Xy.Length; i += 2)
		{
			if (ground.TryTerrain(shape.Xy[i], shape.Xy[i + 1], out _)) { touchesTerrain = true; continue; }
			onTerrain = false;
			if (ground.TryPlinth(shape.Xy[i], shape.Xy[i + 1], out var h)) samples.Add(h);
		}
		if (onTerrain || samples.Count == 0) return double.NaN;
		samples.Sort();
		return samples[samples.Count / 2];
	}

	static double SignedArea(double[] xy, int start, int end)
	{
		double area = 0;
		for (int i = start, j = end - 1; i < end; j = i++)
			area += (xy[2 * j] - xy[2 * start]) * (xy[2 * i + 1] - xy[2 * start + 1]) - (xy[2 * i] - xy[2 * start]) * (xy[2 * j + 1] - xy[2 * start + 1]);
		return 0.5 * area;
	}

	static bool Contains(double[] xy, int start, int end, double x, double y)
	{
		var inside = false;
		for (int i = start, j = end - 1; i < end; j = i++)
		{
			double xi = xy[2 * i], yi = xy[2 * i + 1], xj = xy[2 * j], yj = xy[2 * j + 1];
			if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
		}
		return inside;
	}

	static bool AppendShape(Shape shape, PolygonTriangulator triangulator, List<double> points, List<int> holes, List<int> triangles,
		GroundModel ground, double fallback, bool drape, double[]? extent, List<double> positions, List<int> indices, Dictionary<(long, long), int> weld)
	{
		var xy = shape.Xy;
		var emitted = indices.Count;
		var clipped = new List<(double X, double Y)>(8);
		var scratch = new List<(double X, double Y)>(8);
		var ringCount = shape.Rings.Length - 1;
		var ends = new (int Start, int End, double Area)[ringCount];
		for (int r = 0; r < ringCount; ++r)
		{
			int start = shape.Rings[r], end = shape.Rings[r + 1];
			if (end - start > 1 && xy[2 * start] == xy[2 * (end - 1)] && xy[2 * start + 1] == xy[2 * (end - 1) + 1]) --end;
			ends[r] = (start, end, end - start >= 3 ? SignedArea(xy, start, end) : 0.0);
		}
		var outerSign = -1.0;
		var anyNegative = false;
		foreach (var ring in ends) anyNegative |= ring.Area < 0;
		if (!anyNegative) outerSign = 1.0;

		for (int r = 0; r < ringCount; ++r)
		{
			var outer = ends[r];
			if (outer.Area * outerSign <= 0) continue;
			points.Clear();
			holes.Clear();
			for (int i = outer.End - 1; i >= outer.Start; --i) { points.Add(xy[2 * i]); points.Add(xy[2 * i + 1]); points.Add(0.0); }
			if (outerSign > 0) Reverse(points);
			for (int h = 0; h < ringCount; ++h)
			{
				var hole = ends[h];
				if (h == r || hole.Area * outerSign >= 0 || hole.End - hole.Start < 3) continue;
				if (!Contains(xy, outer.Start, outer.End, xy[2 * hole.Start], xy[2 * hole.Start + 1])) continue;
				var before = points.Count;
				for (int i = hole.End - 1; i >= hole.Start; --i) { points.Add(xy[2 * i]); points.Add(xy[2 * i + 1]); points.Add(0.0); }
				if (outerSign > 0) Reverse(points, before);
				holes.Add(hole.End - hole.Start);
			}
			triangles.Clear();
			if (!triangulator.Triangulate(points.ToArray(), outer.End - outer.Start, holes.ToArray(), triangles)) continue;
			for (int t = 0; t + 2 < triangles.Count; t += 3)
			{
				int a = 3 * triangles[t], b = 3 * triangles[t + 1], c = 3 * triangles[t + 2];
				clipped.Clear();
				clipped.Add((points[a], points[a + 1]));
				clipped.Add((points[b], points[b + 1]));
				clipped.Add((points[c], points[c + 1]));
				if (extent != null) ClipToBox(clipped, scratch, extent);
				for (int k = 1; k + 1 < clipped.Count; ++k)
					Subdivide(clipped[0], clipped[k], clipped[k + 1], ground, fallback, drape, positions, indices, weld);
			}
		}
		return indices.Count > emitted;
	}

	static void ClipToBox(List<(double X, double Y)> polygon, List<(double X, double Y)> scratch, double[] box)
	{
		for (int edge = 0; edge < 4 && polygon.Count > 0; ++edge)
		{
			var axis = edge % 2;
			var limit = box[edge];
			var keepAbove = edge < 2;
			scratch.Clear();
			for (int i = 0; i < polygon.Count; ++i)
			{
				var p = polygon[i];
				var q = polygon[(i + 1) % polygon.Count];
				var pv = axis == 0 ? p.X : p.Y;
				var qv = axis == 0 ? q.X : q.Y;
				var pIn = keepAbove ? pv >= limit : pv <= limit;
				var qIn = keepAbove ? qv >= limit : qv <= limit;
				if (pIn) scratch.Add(p);
				if (pIn != qIn)
				{
					var f = (limit - pv) / (qv - pv);
					scratch.Add((p.X + f * (q.X - p.X), p.Y + f * (q.Y - p.Y)));
				}
			}
			polygon.Clear();
			polygon.AddRange(scratch);
		}
	}

	static void Reverse(List<double> points, int from = 0)
	{
		var count = (points.Count - from) / 3;
		for (int i = 0; i < count / 2; ++i)
			for (int k = 0; k < 3; ++k)
				(points[from + 3 * i + k], points[from + 3 * (count - 1 - i) + k]) = (points[from + 3 * (count - 1 - i) + k], points[from + 3 * i + k]);
	}

	static void Subdivide((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, GroundModel ground, double fallback, bool drape,
		List<double> positions, List<int> indices, Dictionary<(long, long), int> weld)
	{
		int Vertex(double x, double y)
		{
			var key = ((long)Math.Round(x * 1000.0), (long)Math.Round(y * 1000.0));
			if (weld.TryGetValue(key, out var index)) return index;
			var h = ground.TryTerrain(x, y, out var terrain) ? terrain : !double.IsNaN(fallback) ? fallback : ground.Sample(x, y, out var any) == GroundSource.None ? 0.0 : any;
			index = positions.Count / 3;
			positions.Add(x); positions.Add(y); positions.Add(h + Lift);
			weld.Add(key, index);
			return index;
		}

		void Split(double ax, double ay, double bx, double by, double cx, double cy, int depth)
		{
			var ab = (bx - ax) * (bx - ax) + (by - ay) * (by - ay);
			var bc = (cx - bx) * (cx - bx) + (cy - by) * (cy - by);
			var ca = (ax - cx) * (ax - cx) + (ay - cy) * (ay - cy);
			var longest = Math.Max(ab, Math.Max(bc, ca));
			if (!drape || longest <= MaxEdge * MaxEdge || depth >= MaxDepth)
			{
				int p = Vertex(ax, ay), q = Vertex(bx, by), r = Vertex(cx, cy);
				if (p != q && q != r && p != r) { indices.Add(p); indices.Add(q); indices.Add(r); }
				return;
			}
			if (longest == bc) { Split(bx, by, cx, cy, ax, ay, depth); return; }
			if (longest == ca) { Split(cx, cy, ax, ay, bx, by, depth); return; }
			double mx = 0.5 * (ax + bx), my = 0.5 * (ay + by);
			Split(ax, ay, mx, my, cx, cy, depth + 1);
			Split(mx, my, bx, by, cx, cy, depth + 1);
		}

		Split(a.X, a.Y, b.X, b.Y, c.X, c.Y, 0);
	}
}
