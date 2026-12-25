using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Agro;

/// <summary>
/// The straight edges of the roofs on the map, traced on the raster of what covers each cell.
/// </summary>
static class RoofOutlines
{
	/// <summary>An edge, the roof it belongs to and what lies beyond it: another roof, or a negative label.</summary>
	public readonly record struct Side(MapLine Line, double From, double To, int Roof, int Beyond);

	const double Tolerance = 0.45;
	const double Shortest = 1.2;

	public static List<Side> Trace(ScanGrid grid, int[] label, int roofs)
	{
		var boxes = new (int X0, int Y0, int X1, int Y1)[roofs];
		Array.Fill(boxes, (int.MaxValue, int.MaxValue, -1, -1));
		for (int c = 0; c < label.Length; ++c)
		{
			if (label[c] < 0) continue;
			ref var box = ref boxes[label[c]];
			int x = c % grid.Width, y = c / grid.Width;
			box = (Math.Min(box.X0, x), Math.Min(box.Y0, y), Math.Max(box.X1, x), Math.Max(box.Y1, y));
		}
		var found = new List<Side>[roofs];
		Work.For(0, roofs, roof => found[roof] = Trace(grid, label, roof, boxes[roof]));
		var result = new List<Side>();
		foreach (var list in found) result.AddRange(list);
		return result;
	}

	static List<Side> Trace(ScanGrid grid, int[] label, int roof, (int X0, int Y0, int X1, int Y1) box)
	{
		var result = new List<Side>();
		if (box.X1 < 0) return result;
		int Label(int x, int y) => x < 0 || y < 0 || x >= grid.Width || y >= grid.Height ? -2 : label[y * grid.Width + x];
		//the edges of cells with the roof on their left: 0 east, 1 north, 2 west, 3 south
		(int X, int Y)[] steps = [(1, 0), (0, 1), (-1, 0), (0, -1)];
		//the cells left and right of an edge that starts at a corner
		(int X, int Y)[] left = [(0, 0), (-1, 0), (-1, -1), (0, -1)], right = [(0, -1), (0, 0), (-1, 0), (-1, -1)];
		bool IsEdge(int x, int y, int d) => Label(x + left[d].X, y + left[d].Y) == roof && Label(x + right[d].X, y + right[d].Y) != roof;
		var visited = new HashSet<(int, int, int)>();
		var loop = new List<(int X, int Y, int Beyond)>();
		for (int y0 = box.Y0; y0 <= box.Y1 + 1; ++y0)
			for (int x0 = box.X0; x0 <= box.X1 + 1; ++x0)
			{
				if (!IsEdge(x0, y0, 0) || visited.Contains((x0, y0, 0))) continue;
				loop.Clear();
				int x = x0, y = y0, d = 0;
				while (visited.Add((x, y, d)))
				{
					loop.Add((x, y, Label(x + right[d].X, y + right[d].Y)));
					(x, y) = (x + steps[d].X, y + steps[d].Y);
					//left first, so that cells which only touch at a corner stay apart
					for (int turn = 1; turn >= -1; --turn)
						if (IsEdge(x, y, (d + turn + 4) % 4)) { d = (d + turn + 4) % 4; break; }
				}
				if (loop.Count >= 12) Straighten(grid, loop, roof, result);
			}
		return result;
	}

	static void Straighten(ScanGrid grid, List<(int X, int Y, int Beyond)> loop, int roof, List<Side> result)
	{
		var count = loop.Count;
		(double X, double Y) At(int i) => (loop[i % count].X * (double)grid.Cell, loop[i % count].Y * (double)grid.Cell);
		//two corners far apart to begin with
		var far = 0;
		double best = -1;
		for (int i = 0; i < count; ++i)
		{
			var d = Square(At(i), At(0));
			if (d > best) { best = d; far = i; }
		}
		var ends = new List<int>();
		Split(0, far);
		Split(far, count);
		for (int e = 0; e < ends.Count; ++e)
		{
			int first = ends[e], last = e + 1 < ends.Count ? ends[e + 1] : count + ends[0];
			//the middles of the raster's steps lie on the true line on average
			PointMoments m = default;
			var beyond = new Dictionary<int, int>();
			for (int i = first; i < last; ++i)
			{
				var (ax, ay) = At(i);
				var (bx, by) = At(i + 1);
				m.Add((ax + bx) / 2, (ay + by) / 2, 0);
				var other = loop[i % count].Beyond;
				beyond[other] = beyond.GetValueOrDefault(other) + 1;
			}
			var (x0, y0) = At(first);
			var (x1, y1) = At(last);
			if (!(Square((x0, y0), (x1, y1)) >= Shortest * Shortest)) continue;
			double mx = m.X / m.N, my = m.Y / m.N, xx = m.XX / m.N - mx * mx, xy = m.XY / m.N - mx * my, yy = m.YY / m.N - my * my;
			var angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
			var line = MapLine.Through(mx, my, mx + Math.Cos(angle), my + Math.Sin(angle));
			double t0 = line.Along(x0, y0), t1 = line.Along(x1, y1);
			int most = -2, votes = 0;
			foreach (var (other, n) in beyond)
				if (n > votes || (n == votes && other > most)) (most, votes) = (other, n);
			result.Add(new(line, Math.Min(t0, t1), Math.Max(t0, t1), roof, most));
		}

		void Split(int from, int to)
		{
			var (ax, ay) = At(from);
			var (bx, by) = At(to);
			double length = Math.Sqrt(Square((ax, ay), (bx, by))), worst = 0;
			var at = -1;
			for (int i = from + 1; i < to; ++i)
			{
				var (px, py) = At(i);
				var d = length > 1e-9 ? Math.Abs((bx - ax) * (py - ay) - (by - ay) * (px - ax)) / length : Math.Sqrt(Square((px, py), (ax, ay)));
				if (d > worst) { worst = d; at = i; }
			}
			if (worst <= Tolerance) { ends.Add(from); return; }
			Split(from, at);
			Split(at, to);
		}
	}

	static double Square((double X, double Y) a, (double X, double Y) b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
}
