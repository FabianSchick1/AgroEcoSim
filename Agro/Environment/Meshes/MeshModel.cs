using System;
using System.Collections.Generic;
using System.IO;

namespace Agro;

/// <summary>A named piece of a mesh file. Pieces of one file may share their vertex array.</summary>
/// <param name="Positions">Flat x, y, z in the coordinates of the file.</param>
public sealed record MeshPart(string Name, double[] Positions, int[] Indices);

/// <summary>Triangles as a mesh file holds them, before anything is known about where they belong.</summary>
public sealed class MeshModel
{
	public required IReadOnlyList<MeshPart> Parts { get; init; }
	/// <summary>Metres per unit, when the format defines it.</summary>
	public double? Unit { get; init; }
	/// <summary>The axis pointing up, when the format defines it.</summary>
	public UpAxis? Up { get; init; }

	public long TriangleCount
	{
		get
		{
			long count = 0;
			foreach (var part in Parts) count += part.Indices.Length / 3;
			return count;
		}
	}

	/// <exception cref="InvalidDataException">The file holds no usable triangle.</exception>
	public MeshModel Checked()
	{
		if (TriangleCount == 0)
			throw new InvalidDataException("The file contains no triangles. Point clouds cannot be imported yet.");
		foreach (var part in Parts)
		{
			var vertices = part.Positions.Length / 3;
			foreach (var index in part.Indices)
				if ((uint)index >= (uint)vertices)
					throw new InvalidDataException("A triangle refers to a vertex the file does not contain.");
		}
		return this;
	}
}

/// <summary>Collects the named parts of a text mesh whose vertices form one list.</summary>
sealed class MeshPartBuilder
{
	readonly List<(string Name, List<int> Indices)> Parts = [];
	readonly Dictionary<string, int> ByName = new(StringComparer.Ordinal);
	readonly PolygonTriangulator Triangulator = new();
	readonly List<int> Triangles = [];
	List<int> Current = [];

	public readonly List<double> Positions = [];
	public int VertexCount => Positions.Count / 3;

	public MeshPartBuilder() => Begin("mesh");

	public void Begin(string name)
	{
		if (!ByName.TryGetValue(name, out var index))
		{
			ByName[name] = index = Parts.Count;
			Parts.Add((name, []));
		}
		Current = Parts[index].Indices;
	}

	public void Add(ReadOnlySpan<int> polygon)
	{
		foreach (var corner in polygon)
			if ((uint)corner >= (uint)VertexCount)
				throw new InvalidDataException("A face refers to a vertex the file does not contain.");
		if (polygon.Length < 3) return;
		if (polygon.Length == 3)
		{
			Current.Add(polygon[0]); Current.Add(polygon[1]); Current.Add(polygon[2]);
			return;
		}
		var points = new double[3 * polygon.Length];
		for (int i = 0; i < polygon.Length; ++i)
			for (int k = 0; k < 3; ++k)
				points[3 * i + k] = Positions[3 * polygon[i] + k];
		Triangles.Clear();
		if (!Triangulator.Triangulate(points, polygon.Length, [], Triangles)) return;
		foreach (var corner in Triangles) Current.Add(polygon[corner]);
	}

	public MeshModel Build()
	{
		var positions = Positions.ToArray();
		var parts = new List<MeshPart>(Parts.Count);
		foreach (var (name, indices) in Parts)
			if (indices.Count > 0) parts.Add(new(name, positions, [.. indices]));
		return new MeshModel { Parts = parts }.Checked();
	}
}
