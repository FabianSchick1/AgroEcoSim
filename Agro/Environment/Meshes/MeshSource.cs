using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AgentsSystem;

namespace Agro;

/// <summary>
/// A triangle mesh from any reconstruction: a photogrammetry tile, a scanned street, a modelled house.
/// </summary>
/// <remarks>
/// It has no place of its own until a <see cref="LayerPlacement"/> gives it one. Up to
/// <see cref="MaxDrawnTriangles"/> it can be drawn and simulated like any other layer. Above that only its surface sample
/// is kept: it can be aligned and its placement handed to a renderer that reads the original file.
/// </remarks>
public sealed class MeshSource : ISurfaceSource
{
	public const int MaxDrawnTriangles = 1_000_000;
	/// <summary>Pieces above this are split by area, so that finding what the mouse points at stays cheap.</summary>
	const int MaxObjectTriangles = 100_000;
	const double CellSize = 50.0;

	readonly MeshModel? Model;

	public MeshSource(MeshModel model, string hash, string name)
	{
		Hash = hash;
		Name = name;
		TriangleCount = model.TriangleCount;
		Surface = SurfaceSample.Of(model.Parts);
		if (!(Surface.Area > 0)) throw new InvalidDataException("The triangles of this mesh have no area.");
		Unit = model.Unit;
		Up = model.Up;
		if (TriangleCount <= MaxDrawnTriangles) Model = model;
	}

	public string Hash { get; }
	public string Name { get; }
	public ObstacleCategory Category => ObstacleCategory.Reconstruction;
	public bool UsesExtent => false;
	public bool UsesGround => false;
	public bool UsesPlacement => true;
	public SurfaceSample Surface { get; }
	public double? Unit { get; }
	public UpAxis? Up { get; }
	public long TriangleCount { get; }
	public bool CanBeDrawn => Model != null;

	public long Bytes
	{
		get
		{
			var bytes = 4L * (Surface.Points.Length + Surface.Normals.Length);
			var seen = new HashSet<double[]>(ReferenceEqualityComparer.Instance);
			foreach (var part in Model?.Parts ?? [])
				bytes += part.Indices.LongLength * sizeof(int) + (seen.Add(part.Positions) ? part.Positions.LongLength * sizeof(double) : 0);
			return bytes;
		}
	}

	public EnvironmentDataset Build(EnvironmentBuildOptions options)
	{
		var placement = options.Placement ?? throw new InvalidDataException($"'{Name}' has not been aligned yet.");
		placement.Validate();
		var report = new EnvironmentReport { Triangles = (int)Math.Min(TriangleCount, int.MaxValue), Drawn = CanBeDrawn };
		if (Model == null)
			return new EnvironmentDataset(Hash, Name, Category, placement.Crs, [], [], [], 0, 0, Envelope(placement)) { Report = report };

		//pieces that share a name are one object, as are the materials of one glTF node
		var pieces = new Dictionary<string, List<MeshPart>>(StringComparer.Ordinal);
		foreach (var part in Model.Parts)
		{
			if (!pieces.TryGetValue(part.Name, out var list)) pieces[part.Name] = list = [];
			list.Add(part);
		}

		var positions = new List<double>();
		var indices = new List<int>();
		var objects = new List<EnvironmentObject>();
		foreach (var (name, parts) in pieces)
		{
			long triangles = 0;
			foreach (var part in parts) triangles += part.Indices.Length / 3;
			var cells = new SortedDictionary<(long N, long E), Piece>();
			foreach (var part in parts)
			{
				var placed = new double[part.Positions.Length];
				for (int i = 0; i < placed.Length; i += 3)
					placement.Apply(part.Positions[i], part.Positions[i + 1], part.Positions[i + 2], out placed[i], out placed[i + 1], out placed[i + 2]);
				foreach (var piece in cells.Values) piece.Vertices.Clear();	//vertex numbers are the part's own
				for (int i = 0; i + 2 < part.Indices.Length; i += 3)
				{
					int a = part.Indices[i], b = part.Indices[i + 1], c = part.Indices[i + 2];
					if (a == b || b == c || a == c) continue;
					(long, long) key = triangles <= MaxObjectTriangles ? (0, 0) : (
						(long)Math.Floor((placed[3 * a + 1] + placed[3 * b + 1] + placed[3 * c + 1]) / (3 * CellSize)),
						(long)Math.Floor((placed[3 * a] + placed[3 * b] + placed[3 * c]) / (3 * CellSize)));
					if (!cells.TryGetValue(key, out var piece)) cells[key] = piece = new();
					piece.Add(placed, a); piece.Add(placed, b); piece.Add(placed, c);
				}
			}
			foreach (var ((n, e), piece) in cells)
			{
				var item = new EnvironmentObject
				{
					VertexFirst = positions.Count / 3, VertexCount = piece.Positions.Count / 3, IndexFirst = indices.Count, Parts = 1,
					GroundHeight = piece.Low, Height = (float)(piece.High - piece.Low),
					Id = triangles <= MaxObjectTriangles ? name
						: string.Create(CultureInfo.InvariantCulture, $"{name}_E{e * (long)CellSize}_N{n * (long)CellSize}"),
				};
				item.Name = item.Id;
				item.IndexCounts[3] = piece.Indices.Count;
				positions.AddRange(piece.Positions);
				foreach (var index in piece.Indices) indices.Add(item.VertexFirst + index);
				objects.Add(item);
			}
		}
		if (objects.Count == 0) throw new InvalidDataException("The mesh has no usable triangle.");
		report.Objects = objects.Count;
		return new EnvironmentDataset(Hash, Name, Category, placement.Crs, [.. positions], [.. indices], [.. objects], 0, 0) { Report = report };
	}

	double[] Envelope(LayerPlacement placement)
	{
		var envelope = new[] { double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue };
		var p = new double[3];
		for (int i = 0; i < Surface.Points.Length; i += 3)
		{
			placement.Apply(Surface.Pivot[0] + Surface.Points[i], Surface.Pivot[1] + Surface.Points[i + 1], Surface.Pivot[2] + Surface.Points[i + 2],
				out p[0], out p[1], out p[2]);
			for (int k = 0; k < 3; ++k)
			{
				envelope[k] = Math.Min(envelope[k], p[k]);
				envelope[3 + k] = Math.Max(envelope[3 + k], p[k]);
			}
		}
		return envelope;
	}

	sealed class Piece
	{
		public readonly List<double> Positions = [];
		public readonly List<int> Indices = [];
		public readonly Dictionary<int, int> Vertices = [];
		public double Low = double.MaxValue, High = double.MinValue;

		public void Add(double[] placed, int vertex)
		{
			if (!Vertices.TryGetValue(vertex, out var index))
			{
				Vertices[vertex] = index = Positions.Count / 3;
				for (int k = 0; k < 3; ++k) Positions.Add(placed[3 * vertex + k]);
				Low = Math.Min(Low, placed[3 * vertex + 2]);
				High = Math.Max(High, placed[3 * vertex + 2]);
			}
			Indices.Add(index);
		}
	}
}
