using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AgentsSystem;

namespace Agro;

/// <summary>
/// The surfaces a dataset is aligned to: walls and roofs of the placed buildings, and the terrain.
/// </summary>
/// <remarks>The buildings are the yardstick of a scene. Terrain only helps with the height; on its own it is too smooth to
/// say where something belongs. Another kind of reference would be one more case in <see cref="Add"/>.</remarks>
public sealed class AlignmentReference
{
	readonly List<MeshPart> Buildings = [], Terrain = [];
	public string? Crs { get; }
	public bool IsEmpty => Buildings.Count == 0;
	/// <summary>Min easting, northing, height, then max, of the buildings.</summary>
	public double[] Envelope { get; } = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];

	/// <param name="crs">The scene's coordinate system; datasets in another one are converted.</param>
	public AlignmentReference(string? crs) => Crs = crs;

	public void Add(EnvironmentDataset dataset)
	{
		dataset = dataset.InSystem(Crs);
		if (dataset.Category == ObstacleCategory.Terrain)
			Terrain.Add(new(dataset.Name, dataset.Positions, dataset.Indices));
		if (dataset.Category != ObstacleCategory.Building) return;
		var indices = new List<int>(dataset.Indices.Length);
		foreach (var item in dataset.Objects)
			for (int i = 0; i < item.IndexCounts[0] + item.IndexCounts[1]; ++i)
				indices.Add(dataset.Indices[item.IndexFirst + i]);
		Buildings.Add(new(dataset.Name, dataset.Positions, [.. indices]));
		for (int k = 0; k < 3; ++k)
		{
			Envelope[k] = Math.Min(Envelope[k], dataset.Envelope[k]);
			Envelope[3 + k] = Math.Max(Envelope[3 + k], dataset.Envelope[3 + k]);
		}
	}

	/// <summary>Points on the buildings, or on the terrain, inside a box of eastings and northings; null when there is none.</summary>
	public SurfaceSample? Sample(bool terrain, double[]? box, int count)
	{
		var parts = terrain ? Terrain : Buildings;
		if (box != null)
		{
			var inside = new List<MeshPart>(parts.Count);
			foreach (var part in parts)
			{
				var p = part.Positions;
				var kept = new List<int>();
				for (int i = 0; i + 2 < part.Indices.Length; i += 3)
				{
					int a = 3 * part.Indices[i], b = 3 * part.Indices[i + 1], c = 3 * part.Indices[i + 2];
					if (Math.Max(p[a], Math.Max(p[b], p[c])) < box[0] || Math.Min(p[a], Math.Min(p[b], p[c])) > box[2]
						|| Math.Max(p[a + 1], Math.Max(p[b + 1], p[c + 1])) < box[1] || Math.Min(p[a + 1], Math.Min(p[b + 1], p[c + 1])) > box[3]) continue;
					kept.Add(part.Indices[i]); kept.Add(part.Indices[i + 1]); kept.Add(part.Indices[i + 2]);
				}
				if (kept.Count > 0) inside.Add(new(part.Name, p, [.. kept]));
			}
			parts = inside;
		}
		if (parts.Count == 0) return null;
		var sample = SurfaceSample.Of(parts, count);
		if (!terrain) sample = Visible(sample);
		return sample.Count > 0 ? sample : null;
	}

	/// <summary>
	/// Leaves out the walls two adjoining buildings share. The city model has them twice, back to back; no camera ever saw them.
	/// </summary>
	static SurfaceSample Visible(SurfaceSample sample)
	{
		const double Contact = 0.3;
		var tree = new KdTree(sample.Points, sample.Normals);
		var reach = (float)(2.5 * Math.Sqrt(sample.Area / sample.Count));
		var hidden = new bool[sample.Count];
		Parallel.For(0, hidden.Length, i =>
		{
			float x = sample.Points[3 * i], y = sample.Points[3 * i + 1], z = sample.Points[3 * i + 2];
			float nx = sample.Normals[3 * i], ny = sample.Normals[3 * i + 1], nz = sample.Normals[3 * i + 2];
			if (Math.Abs(nz) > 0.25f || !tree.Nearest(x, y, z, -nx, -ny, -nz, 0.97f, reach, out var px, out var py, out var pz)) return;
			hidden[i] = Math.Abs((px - x) * nx + (py - y) * ny + (pz - z) * nz) < Contact;
		});
		var points = new List<float>(sample.Points.Length);
		var normals = new List<float>(sample.Normals.Length);
		for (int i = 0; i < hidden.Length; ++i)
		{
			if (hidden[i]) continue;
			points.AddRange(sample.Points.AsSpan(3 * i, 3));
			normals.AddRange(sample.Normals.AsSpan(3 * i, 3));
		}
		return new() { Pivot = sample.Pivot, Min = sample.Min, Max = sample.Max, Points = [.. points], Normals = [.. normals], Area = sample.Area * points.Count / sample.Points.Length };
	}
}
