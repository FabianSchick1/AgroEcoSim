using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AgentsSystem;

namespace Agro;

/// <summary>The ground as a triangle mesh, large where it is flat, in cells of 100 m as the terrain sheets have them.</summary>
static class TerrainLayer
{
	const double CellSize = 100;
	const float Error = 0.05f;
	const int MaxTriangles = 200_000;
	/// <summary>Ground further than this from anything measured is left out, metres.</summary>
	const float Farthest = 25;

	public static EnvironmentDataset Of(GroundSurface ground, ThinnedCloud cloud, double[] origin, string? crs)
	{
		var grid = ground.Grid;
		double width = grid.Width * (double)grid.Cell, height = grid.Height * (double)grid.Cell;
		var size = 2;
		while (size * grid.Cell < Math.Max(width, height)) size *= 2;
		//points between the ground's own ones, as many along both sides
		double stepX = width / size, stepY = height / size;
		var count = size + 1;
		var heights = new float[count * count];
		Work.For(0, count, row =>
		{
			for (int column = 0; column < count; ++column) heights[row * count + column] = ground.At((float)(column * stepX), (float)(row * stepY));
		});
		var mesh = new TerrainMesh(count, heights);
		var longest = Math.Max(1, (int)(4 / Math.Max(stepX, stepY)));
		var triangles = mesh.Triangles(Error, longest);
		for (var error = 2 * Error; triangles.Count > 3 * MaxTriangles && error < 2; error *= 2) triangles = mesh.Triangles(error, longest *= 2);

		int CellOf(int point) => Math.Min((int)(point / count * stepY / grid.Cell), grid.Height - 1) * grid.Width + Math.Min((int)(point % count * stepX / grid.Cell), grid.Width - 1);
		var colours = Colours(ground, cloud);
		var cells = new SortedDictionary<(long N, long E), List<int>>();
		for (int t = 0; t < triangles.Count; t += 3)
		{
			int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
			if (Math.Min(ground.Distance[CellOf(a)], Math.Min(ground.Distance[CellOf(b)], ground.Distance[CellOf(c)])) > Farthest) continue;
			var e = origin[0] + (a % count + b % count + c % count) / 3.0 * stepX;
			var n = origin[1] + (a / count + b / count + c / count) / 3.0 * stepY;
			var key = ((long)Math.Floor(n / CellSize), (long)Math.Floor(e / CellSize));
			if (!cells.TryGetValue(key, out var list)) cells[key] = list = [];
			list.Add(t);
		}

		var positions = new List<double>();
		var indices = new List<int>();
		var appearance = new List<byte>();
		var objects = new List<EnvironmentObject>(cells.Count);
		var local = new Dictionary<int, int>();
		foreach (var ((cn, ce), list) in cells)
		{
			local.Clear();
			var item = new EnvironmentObject { VertexFirst = positions.Count / 3, IndexFirst = indices.Count, Parts = 1 };
			double low = double.MaxValue, high = double.MinValue;
			foreach (var t in list)
			{
				int a = triangles[t], b = triangles[t + 1], c = triangles[t + 2];
				//counter-clockwise seen from above
				if ((b % count - a % count) * (long)(c / count - a / count) - (b / count - a / count) * (long)(c % count - a % count) < 0) (b, c) = (c, b);
				indices.Add(Vertex(a)); indices.Add(Vertex(b)); indices.Add(Vertex(c));
			}
			int Vertex(int point)
			{
				if (local.TryGetValue(point, out var index)) return index;
				local[point] = index = positions.Count / 3;
				var z = heights[point] + origin[2];
				positions.Add(BuildingLayer.Rounded(origin[0] + point % count * stepX));
				positions.Add(BuildingLayer.Rounded(origin[1] + point / count * stepY));
				positions.Add(BuildingLayer.Rounded(z));
				(low, high) = (Math.Min(low, z), Math.Max(high, z));
				var cell = CellOf(point);
				var colour = colours == null ? 0 : colours[cell];
				if (ground.Distance[cell] > GroundSurface.GuessBeyond) appearance.AddRange([0, 0, 0, EnvironmentDataset.Guessed]);
				else appearance.AddRange([(byte)(colour >> 16), (byte)(colour >> 8), (byte)colour, colour == 0 ? (byte)0 : EnvironmentDataset.Coloured]);
				return index;
			}
			item.VertexCount = positions.Count / 3 - item.VertexFirst;
			item.IndexCounts[2] = indices.Count - item.IndexFirst;
			item.GroundHeight = BuildingLayer.Rounded(low);
			item.Height = (float)(high - low);
			item.Id = item.Name = string.Create(CultureInfo.InvariantCulture, $"E{ce * (long)CellSize}_N{cn * (long)CellSize}");
			objects.Add(item);
		}
		return new("", "", ObstacleCategory.Terrain, crs, [.. positions], [.. indices], [.. objects], 0, 0) { Appearance = [.. appearance] };
	}

	/// <summary>Colour of the ground around every cell as 0xRRGGBB, 0 where there is none.</summary>
	static int[]? Colours(GroundSurface ground, ThinnedCloud cloud)
	{
		if (cloud.Colour is not { } source) return null;
		var grid = ground.Grid;
		var sums = new (int R, int G, int B, int N)[grid.Count];
		for (int i = 0; i < cloud.Count; ++i)
		{
			if (cloud.Coloured != null && !cloud.Coloured[i]) continue;
			var c = grid.At(cloud.X[i], cloud.Y[i]);
			//the foot of a car or a wall is not the ground's colour
			if (!ground.IsMeasured(c) || Math.Abs(cloud.Z[i] - ground.At(cloud.X[i], cloud.Y[i])) > 0.07f) continue;
			ref var sum = ref sums[c];
			sum = (sum.R + source[3 * i], sum.G + source[3 * i + 1], sum.B + source[3 * i + 2], sum.N + 1);
		}
		var result = new int[grid.Count];
		Work.For(0, grid.Height, row =>
		{
			Span<byte> red = stackalloc byte[25], green = stackalloc byte[25], blue = stackalloc byte[25];
			for (int column = 0; column < grid.Width; ++column)
			{
				var n = 0;
				for (int y = Math.Max(0, row - 2); y <= Math.Min(grid.Height - 1, row + 2); ++y)
					for (int x = Math.Max(0, column - 2); x <= Math.Min(grid.Width - 1, column + 2); ++x)
					{
						var sum = sums[y * grid.Width + x];
						if (sum.N < 3) continue;
						(red[n], green[n], blue[n]) = ((byte)(sum.R / sum.N), (byte)(sum.G / sum.N), (byte)(sum.B / sum.N));
						++n;
					}
				if (n == 0) continue;
				red[..n].Sort();
				green[..n].Sort();
				blue[..n].Sort();
				result[row * grid.Width + column] = Math.Max(1, red[n / 2] << 16 | green[n / 2] << 8 | blue[n / 2]);
			}
		});
		return result;
	}
}
