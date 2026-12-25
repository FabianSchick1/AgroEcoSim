using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Agro;

/// <summary>
/// The ground below everything a scan shows: one height per half metre.
/// </summary>
/// <remarks>
/// <para>
/// The lowest points of each cell form surfaces that run on without steps. The ground is the large low one, streets as a
/// rule, and every other that lies on its level. A roof is a surface of the same kind, but it ends in drops and lies above
/// the level that the streets around it give.
/// </para>
/// <para>
/// A cloth that is dropped on the upturned scan, the usual filter, needs a stiffness that fits the terrain and sags into
/// large roofs. In a city the steps between surfaces are the clearer sign.
/// </para>
/// </remarks>
public sealed class GroundSurface
{
	public const float Cell = 0.5f;
	/// <summary>Neighbouring cells of one surface differ by less, metres. Above a kerb and below a parapet.</summary>
	const float Step = 0.3f;
	/// <summary>Points up to this height above the ground belong to it.</summary>
	public const float Thickness = 0.2f;
	/// <summary>Ground further than this from the next measured point is a guess.</summary>
	public const float GuessBeyond = 1.5f;

	public ScanGrid Grid { get; private init; }
	/// <summary>Height of the ground in every cell, relative to the cloud's origin.</summary>
	public float[] Level { get; private init; } = [];
	/// <summary>Distance to the next cell in which the ground was measured, metres.</summary>
	public float[] Distance { get; private init; } = [];

	public bool IsMeasured(int cell) => Distance[cell] == 0;

	public float At(float x, float y)
	{
		float cx = Math.Clamp(x / Cell - 0.5f, 0, Grid.Width - 1), cy = Math.Clamp(y / Cell - 0.5f, 0, Grid.Height - 1);
		int x0 = (int)cx, y0 = (int)cy, x1 = Math.Min(x0 + 1, Grid.Width - 1), y1 = Math.Min(y0 + 1, Grid.Height - 1);
		float fx = cx - x0, fy = cy - y0;
		return (1 - fy) * ((1 - fx) * Level[y0 * Grid.Width + x0] + fx * Level[y0 * Grid.Width + x1])
			+ fy * ((1 - fx) * Level[y1 * Grid.Width + x0] + fx * Level[y1 * Grid.Width + x1]);
	}

	/// <exception cref="InvalidDataException">The scan shows no ground.</exception>
	public static GroundSurface Of(ThinnedCloud cloud, ScanArea area)
	{
		var grid = ScanGrid.Over(area, cloud, Cell);
		var classified = 0;
		foreach (var type in cloud.Class) if (type == PointClass.Ground) ++classified;
		//a file that marks its ground is believed
		var trusted = classified > cloud.Count / 50;
		var (first, order) = grid.Sort(cloud.X, cloud.Y, trusted ? i => cloud.Class[i] == PointClass.Ground : null);

		var low = new float[grid.Count];
		Work.For(0, grid.Height, row =>
		{
			var heights = new List<float>();
			for (int c = row * grid.Width; c < (row + 1) * grid.Width; ++c)
			{
				heights.Clear();
				for (int i = first[c]; i < first[c + 1]; ++i) heights.Add(cloud.Z[order[i]]);
				low[c] = Lowest(heights);
			}
		});
		if (!trusted)
		{
			RemoveHoles(grid, low);
			KeepGround(grid, low);
		}

		//the lowest points lie below the surface by their error; their mean does not
		var level = new float[grid.Count];
		var steep = new bool[grid.Count];
		Work.For(0, grid.Height, row =>
		{
			for (int c = row * grid.Width; c < (row + 1) * grid.Width; ++c)
			{
				level[c] = float.NaN;
				if (float.IsNaN(low[c])) continue;
				double sum = 0;
				int count = 0, above = 0;
				for (int i = first[c]; i < first[c + 1]; ++i)
				{
					var z = cloud.Z[order[i]];
					if (z < low[c] - 0.01f || z > low[c] + 1) continue;
					if (z > low[c] + Thickness / 2) { ++above; continue; }
					sum += z;
					++count;
				}
				level[c] = (float)(sum / count);
				steep[c] = above > count;
			}
		});
		RemoveFeet(grid, level, steep);
		var distance = grid.Distance(c => !float.IsNaN(level[c]));
		if (float.IsInfinity(distance[0])) throw new InvalidDataException("The scan shows no ground.");
		grid.Fill(level);
		return new() { Grid = grid, Level = level, Distance = distance };
	}

	/// <summary>The lowest height that a second point confirms.</summary>
	static float Lowest(List<float> heights)
	{
		if (heights.Count == 0) return float.NaN;
		heights.Sort();
		for (int i = 0; i + 1 < heights.Count; ++i)
			if (heights[i + 1] - heights[i] < Step) return heights[i];
		return heights[0];
	}

	/// <summary>Drops cells far below all around them: reflections, not pits.</summary>
	static void RemoveHoles(ScanGrid grid, float[] low)
	{
		var source = (float[])low.Clone();
		Work.For(0, grid.Height, row =>
		{
			Span<float> around = stackalloc float[24];
			for (int column = 0; column < grid.Width; ++column)
			{
				var z = source[row * grid.Width + column];
				if (float.IsNaN(z)) continue;
				int count = 0, alike = 0;
				for (int y = Math.Max(0, row - 2); y <= Math.Min(grid.Height - 1, row + 2); ++y)
					for (int x = Math.Max(0, column - 2); x <= Math.Min(grid.Width - 1, column + 2); ++x)
					{
						var other = source[y * grid.Width + x];
						if (float.IsNaN(other) || (x == column && y == row)) continue;
						around[count++] = other;
						if (Math.Abs(other - z) < Step) ++alike;
					}
				if (alike > 2 || count < 4) continue;
				around[..count].Sort();
				if (z < around[count / 4] - 0.7f) low[row * grid.Width + column] = float.NaN;
			}
		});
	}

	/// <summary>Drops cells that show the foot of a wall rather than the ground, where the ground is known beside them.</summary>
	static void RemoveFeet(ScanGrid grid, float[] level, bool[] steep)
	{
		var drop = new bool[grid.Count];
		Work.For(0, grid.Height, row =>
		{
			for (int column = 0; column < grid.Width; ++column)
			{
				var c = row * grid.Width + column;
				if (!steep[c] || float.IsNaN(level[c])) continue;
				for (int y = Math.Max(0, row - 1); y <= Math.Min(grid.Height - 1, row + 1); ++y)
					for (int x = Math.Max(0, column - 1); x <= Math.Min(grid.Width - 1, column + 1); ++x)
						drop[c] |= !steep[y * grid.Width + x] && !float.IsNaN(level[y * grid.Width + x]);
			}
		});
		for (int c = 0; c < drop.Length; ++c) if (drop[c]) level[c] = float.NaN;
	}

	sealed class Surface
	{
		public int Cells, Up, Down;
		public float Middle;
		public bool Ground;
	}

	/// <summary>Removes every cell that does not show the ground.</summary>
	static void KeepGround(ScanGrid grid, float[] low)
	{
		var width = grid.Width;
		var label = new int[grid.Count];
		Array.Fill(label, -1);
		var surfaces = new List<Surface>();
		var stack = new Stack<int>();
		var heights = new List<float>();
		//a cell and the next one with a value in each direction, at most 1.5 m away
		int Next(int cell, int direction)
		{
			int column = cell % width, row = cell / width;
			for (int step = 1; step <= 3; ++step)
			{
				int x = column + (direction == 0 ? step : direction == 1 ? -step : 0), y = row + (direction == 2 ? step : direction == 3 ? -step : 0);
				if (x < 0 || y < 0 || x >= width || y >= grid.Height) return -1;
				if (!float.IsNaN(low[y * width + x])) return y * width + x;
			}
			return -1;
		}
		for (int start = 0; start < label.Length; ++start)
		{
			if (label[start] >= 0 || float.IsNaN(low[start])) continue;
			var surface = new Surface();
			heights.Clear();
			label[start] = surfaces.Count;
			stack.Push(start);
			while (stack.TryPop(out var cell))
			{
				++surface.Cells;
				heights.Add(low[cell]);
				for (int d = 0; d < 4; ++d)
				{
					var next = Next(cell, d);
					if (next < 0 || label[next] >= 0 || Math.Abs(low[next] - low[cell]) >= Step) continue;
					label[next] = surfaces.Count;
					stack.Push(next);
				}
			}
			heights.Sort();
			surface.Middle = heights[heights.Count / 2];
			surfaces.Add(surface);
		}
		if (surfaces.Count == 0) return;
		for (int cell = 0; cell < label.Length; ++cell)
			for (int d = 0; label[cell] >= 0 && d < 4; ++d)
			{
				var next = Next(cell, d);
				if (next < 0 || label[next] == label[cell]) continue;
				var rise = low[next] - low[cell];
				if (rise > 0.4f) ++surfaces[label[cell]].Up;
				else if (rise < -0.4f) ++surfaces[label[cell]].Down;
			}

		var largest = 0;
		foreach (var s in surfaces) largest = Math.Max(largest, s.Cells);
		Surface? lowest = null;
		foreach (var s in surfaces)
			if (s.Cells >= 0.3 * largest && (lowest == null || s.Middle < lowest.Middle)) lowest = s;
		lowest!.Ground = true;

		var nearest = new int[grid.Count];
		for (int round = 0, added = 1; added > 0 && round < 6; ++round)
		{
			added = 0;
			var distance = grid.Distance(c => label[c] >= 0 && surfaces[label[c]].Ground, nearest);
			//where each surface comes closest to the ground known so far
			var closest = new int[surfaces.Count];
			Array.Fill(closest, -1);
			for (int cell = 0; cell < label.Length; ++cell)
				if (label[cell] is >= 0 and var s && (closest[s] < 0 || distance[cell] < distance[closest[s]])) closest[s] = cell;
			for (int s = 0; s < closest.Length; ++s)
			{
				var surface = surfaces[s];
				if (surface.Ground) continue;
				var gap = distance[closest[s]];
				var rise = Math.Abs(low[closest[s]] - low[nearest[closest[s]]]);
				var ends = surface.Down > 0.3 * (surface.Up + surface.Down);
				if (rise > (ends || surface.Cells < 16 ? 0.3f + 0.04f * gap : 1.2f + 0.06f * gap)) continue;
				surface.Ground = true;
				++added;
			}
		}
		for (int cell = 0; cell < label.Length; ++cell)
			if (label[cell] >= 0 && !surfaces[label[cell]].Ground) low[cell] = float.NaN;
	}
}
