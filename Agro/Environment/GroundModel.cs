using System;
using System.Collections.Generic;
using AgentsSystem;

namespace Agro;

public enum GroundSource : byte { None, Terrain, Building }

public sealed class GroundModel
{
	const double Cell = 20.0;
	const int MaxRings = 60;

	readonly List<double> TerrainPoints = [];
	readonly List<int> TerrainTriangles = [];
	readonly Dictionary<(long, long), List<int>> TerrainCells = [];
	readonly List<double> Plinths = [];
	readonly Dictionary<(long, long), List<int>> PlinthCells = [];

	public bool HasTerrain => TerrainTriangles.Count > 0;
	public bool HasPlinths => Plinths.Count > 0;
	public bool IsEmpty => !HasTerrain && !HasPlinths;

	static (long, long) CellOf(double e, double n) => ((long)Math.Floor(e / Cell), (long)Math.Floor(n / Cell));

	public void Add(EnvironmentDataset dataset)
	{
		if (dataset.Category == ObstacleCategory.Terrain) AddTerrain(dataset);
		else if (dataset.Category == ObstacleCategory.Building) AddPlinths(dataset);
	}

	void AddTerrain(EnvironmentDataset dataset)
	{
		var p = dataset.Positions;
		var offset = TerrainPoints.Count / 3;
		TerrainPoints.AddRange(p);
		var indices = dataset.Indices;
		for (int i = 0; i + 2 < indices.Length; i += 3)
		{
			var t = TerrainTriangles.Count / 3;
			int a = indices[i], b = indices[i + 1], c = indices[i + 2];
			TerrainTriangles.Add(offset + a); TerrainTriangles.Add(offset + b); TerrainTriangles.Add(offset + c);
			var minE = Math.Min(p[3 * a], Math.Min(p[3 * b], p[3 * c]));
			var maxE = Math.Max(p[3 * a], Math.Max(p[3 * b], p[3 * c]));
			var minN = Math.Min(p[3 * a + 1], Math.Min(p[3 * b + 1], p[3 * c + 1]));
			var maxN = Math.Max(p[3 * a + 1], Math.Max(p[3 * b + 1], p[3 * c + 1]));
			var (e0, n0) = CellOf(minE, minN);
			var (e1, n1) = CellOf(maxE, maxN);
			for (var ce = e0; ce <= e1; ++ce)
				for (var cn = n0; cn <= n1; ++cn)
				{
					if (!TerrainCells.TryGetValue((ce, cn), out var list)) TerrainCells[(ce, cn)] = list = [];
					list.Add(t);
				}
		}
	}

	void AddPlinths(EnvironmentDataset dataset)
	{
		var p = dataset.Positions;
		var seen = new HashSet<int>();
		foreach (var item in dataset.Objects)
		{
			var first = item.IndexFirst + item.IndexCounts[0] + item.IndexCounts[1];
			var last = first + item.IndexCounts[2];
			for (int i = first; i < last; ++i)
			{
				var v = dataset.Indices[i];
				if (!seen.Add(v)) continue;
				var id = Plinths.Count / 3;
				Plinths.Add(p[3 * v]); Plinths.Add(p[3 * v + 1]); Plinths.Add(p[3 * v + 2]);
				var key = CellOf(p[3 * v], p[3 * v + 1]);
				if (!PlinthCells.TryGetValue(key, out var list)) PlinthCells[key] = list = [];
				list.Add(id);
			}
		}
	}

	public bool TryTerrain(double e, double n, out double height)
	{
		height = double.NaN;
		if (!TerrainCells.TryGetValue(CellOf(e, n), out var list)) return false;
		var p = TerrainPoints;
		foreach (var t in list)
		{
			int a = 3 * TerrainTriangles[3 * t], b = 3 * TerrainTriangles[3 * t + 1], c = 3 * TerrainTriangles[3 * t + 2];
			double ax = p[a], ay = p[a + 1], bx = p[b], by = p[b + 1], cx = p[c], cy = p[c + 1];
			var d = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
			if (Math.Abs(d) < 1e-12) continue;
			var l1 = ((by - cy) * (e - cx) + (cx - bx) * (n - cy)) / d;
			var l2 = ((cy - ay) * (e - cx) + (ax - cx) * (n - cy)) / d;
			var l3 = 1.0 - l1 - l2;
			const double eps = -1e-9;
			if (l1 < eps || l2 < eps || l3 < eps) continue;
			height = l1 * p[a + 2] + l2 * p[b + 2] + l3 * p[c + 2];
			return true;
		}
		return false;
	}

	public bool TryPlinth(double e, double n, out double height)
	{
		height = double.NaN;
		if (Plinths.Count == 0) return false;
		var (ce, cn) = CellOf(e, n);
		var best = double.MaxValue;
		for (int ring = 0; ring <= MaxRings; ++ring)
		{
			for (var de = -ring; de <= ring; ++de)
				for (var dn = -ring; dn <= ring; ++dn)
				{
					if (Math.Max(Math.Abs(de), Math.Abs(dn)) != ring) continue;
					if (!PlinthCells.TryGetValue((ce + de, cn + dn), out var list)) continue;
					foreach (var id in list)
					{
						var dx = Plinths[3 * id] - e;
						var dy = Plinths[3 * id + 1] - n;
						var dist = dx * dx + dy * dy;
						if (dist < best) { best = dist; height = Plinths[3 * id + 2]; }
					}
				}
			if (best < double.MaxValue && Math.Sqrt(best) <= ring * Cell) return true;
		}
		return best < double.MaxValue;
	}

	public GroundSource Sample(double e, double n, out double height)
	{
		if (TryTerrain(e, n, out height)) return GroundSource.Terrain;
		if (TryPlinth(e, n, out height)) return GroundSource.Building;
		height = 0.0;
		return GroundSource.None;
	}

	public void CompareWithPlinths(IEnumerable<EnvironmentDataset> buildings, EnvironmentReport report)
	{
		var perBuilding = new List<double>();
		var deltas = new List<double>();
		foreach (var dataset in buildings)
		{
			if (dataset.Category != ObstacleCategory.Building) continue;
			var p = dataset.Positions;
			foreach (var item in dataset.Objects)
			{
				deltas.Clear();
				var first = item.IndexFirst + item.IndexCounts[0] + item.IndexCounts[1];
				for (int i = first; i < first + item.IndexCounts[2]; ++i)
				{
					var v = dataset.Indices[i];
					if (TryTerrain(p[3 * v], p[3 * v + 1], out var h)) deltas.Add(p[3 * v + 2] - h);
				}
				if (deltas.Count == 0) continue;
				deltas.Sort();
				perBuilding.Add(deltas[deltas.Count / 2]);
			}
		}
		report.CheckedBuildings = perBuilding.Count;
		if (perBuilding.Count == 0) return;
		perBuilding.Sort();
		report.SignedMedian = Math.Round(perBuilding[perBuilding.Count / 2], 3);
		var absolute = perBuilding.ConvertAll(Math.Abs);
		absolute.Sort();
		report.Median = Math.Round(absolute[absolute.Count / 2], 3);
		report.P90 = Math.Round(absolute[Math.Min(absolute.Count - 1, (int)(0.9 * absolute.Count))], 3);
	}
}
