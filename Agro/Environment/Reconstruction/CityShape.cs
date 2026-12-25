using System;
using System.Collections.Generic;
using AgentsSystem;

namespace Agro;

/// <summary>
/// The buildings of a city model as the reconstruction uses them: which house stands where, how high its roof is, and the
/// edges on the map. Consulted only where the scan shows nothing.
/// </summary>
sealed class CityShape
{
	/// <summary>A roof's height is <c>A x + B y + C</c>, between the lowest and the highest corner it has.</summary>
	public record struct Slope(double A, double B, double C, double Low, double High);

	/// <summary>House and roof slope of every cell, -1 where there is none.</summary>
	public readonly int[] House, Roof;
	public readonly List<string> Names = [];
	public readonly List<Slope> Slopes = [];
	public readonly List<(double X0, double Y0, double X1, double Y1)> Edges = [];

	public CityShape(IEnumerable<EnvironmentDataset> buildings, ScanGrid grid, double[] origin)
	{
		House = new int[grid.Count];
		Roof = new int[grid.Count];
		Array.Fill(House, -1);
		Array.Fill(Roof, -1);
		var top = new float[grid.Count];
		Array.Fill(top, float.MinValue);
		double width = grid.Width * grid.Cell, height = grid.Height * grid.Cell;
		var slopes = new Dictionary<(long, long, long), int>();
		var sides = new Dictionary<(int, int), (int Slope, int Count)>();
		foreach (var dataset in buildings)
		{
			if (dataset.Category != ObstacleCategory.Building) continue;
			var p = dataset.Positions;
			foreach (var item in dataset.Objects)
			{
				var house = -1;
				slopes.Clear();
				sides.Clear();
				var first = item.IndexFirst + item.IndexCounts[0];
				for (int i = first; i < first + item.IndexCounts[1]; i += 3)
				{
					int a = 3 * dataset.Indices[i], b = 3 * dataset.Indices[i + 1], c = 3 * dataset.Indices[i + 2];
					double ax = p[a] - origin[0], ay = p[a + 1] - origin[1], az = p[a + 2] - origin[2];
					double bx = p[b] - origin[0], by = p[b + 1] - origin[1], bz = p[b + 2] - origin[2];
					double cx = p[c] - origin[0], cy = p[c + 1] - origin[1], cz = p[c + 2] - origin[2];
					if (Math.Max(ax, Math.Max(bx, cx)) < 0 || Math.Max(ay, Math.Max(by, cy)) < 0 || Math.Min(ax, Math.Min(bx, cx)) > width || Math.Min(ay, Math.Min(by, cy)) > height) continue;
					var det = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
					if (Math.Abs(det) < 1e-6) continue;
					if (house < 0) { house = Names.Count; Names.Add(item.Id); }
					double sx = ((by - cy) * (az - cz) + (cy - ay) * (bz - cz)) / det, sy = ((cx - bx) * (az - cz) + (ax - cx) * (bz - cz)) / det;
					//steeper than 80 degrees is a wall
					if (sx * sx + sy * sy > 32) continue;
					//the triangles of one roof surface share a slope
					var key = ((long)Math.Round(sx * 50), (long)Math.Round(sy * 50), (long)Math.Round((az - sx * ax - sy * ay) * 5));
					if (!slopes.TryGetValue(key, out var slope))
					{
						slopes[key] = slope = Slopes.Count;
						Slopes.Add(new(sx, sy, az - sx * ax - sy * ay, double.MaxValue, double.MinValue));
					}
					Slopes[slope] = Slopes[slope] with { Low = Math.Min(Slopes[slope].Low, Math.Min(az, Math.Min(bz, cz))), High = Math.Max(Slopes[slope].High, Math.Max(az, Math.Max(bz, cz))) };
					Side(dataset.Indices[i], dataset.Indices[i + 1]);
					Side(dataset.Indices[i + 1], dataset.Indices[i + 2]);
					Side(dataset.Indices[i + 2], dataset.Indices[i]);
					void Side(int from, int to)
					{
						var side = from < to ? (from, to) : (to, from);
						sides[side] = sides.TryGetValue(side, out var known) ? (known.Slope == slope ? slope : -1, known.Count + 1) : (slope, 1);
					}

					int x0 = grid.Column((float)Math.Min(ax, Math.Min(bx, cx))), x1 = grid.Column((float)Math.Max(ax, Math.Max(bx, cx)));
					int y0 = grid.Row((float)Math.Min(ay, Math.Min(by, cy))), y1 = grid.Row((float)Math.Max(ay, Math.Max(by, cy)));
					for (int y = y0; y <= y1; ++y)
						for (int x = x0; x <= x1; ++x)
						{
							double px = (x + 0.5) * grid.Cell, py = (y + 0.5) * grid.Cell;
							var u = ((by - cy) * (px - cx) + (cx - bx) * (py - cy)) / det;
							var v = ((cy - ay) * (px - cx) + (ax - cx) * (py - cy)) / det;
							var z = (float)(u * az + v * bz + (1 - u - v) * cz);
							if (u < 0 || v < 0 || u + v > 1 || z <= top[y * grid.Width + x]) continue;
							top[y * grid.Width + x] = z;
							(House[y * grid.Width + x], Roof[y * grid.Width + x]) = (house, slope);
						}
				}
				foreach (var ((from, to), (slope, count)) in sides)
					//inner edges of a flat piece are the triangulation's own
					if (count == 1 || slope < 0)
						Edges.Add((p[3 * from] - origin[0], p[3 * from + 1] - origin[1], p[3 * to] - origin[0], p[3 * to + 1] - origin[1]));
			}
		}
	}
}
