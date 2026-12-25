using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>Repairs and improves the triangles of a polygon on the map, given as flat x, y, z.</summary>
static class FlatTriangles
{
	/// <summary>
	/// Splits triangles at corners that lie on one of their edges. The triangulator leaves such a corner out when only
	/// a strip without area is left, but the walls below have it.
	/// </summary>
	public static void UseEveryCorner(double[] flat, List<List<int>> rings, List<int> triangles)
	{
		var rim = new HashSet<(int, int)>();
		var first = 0;
		foreach (var ring in rings)
		{
			for (int i = 0; i < ring.Count; ++i) rim.Add((first + i, first + (i + 1) % ring.Count));
			first += ring.Count;
		}
		var sides = new HashSet<(int, int)>();
		var loose = new SortedSet<int>();
		var on = new List<(double T, int Corner)>();
		for (int round = 0; round < 6; ++round)
		{
			sides.Clear();
			loose.Clear();
			for (int i = 0; i < triangles.Count; ++i) sides.Add((triangles[i], triangles[i - i % 3 + (i + 1) % 3]));
			foreach (var (a, b) in sides)
				if (!sides.Contains((b, a)) && !rim.Contains((a, b))) { loose.Add(a); loose.Add(b); }
			foreach (var (a, b) in rim)
				if (!sides.Contains((a, b))) { loose.Add(a); loose.Add(b); }
			if (loose.Count == 0) return;
			var changed = false;
			for (int t = triangles.Count - 3; t >= 0; t -= 3)
				for (int k = 0; k < 3; ++k)
				{
					int a = triangles[t + k], b = triangles[t + (k + 1) % 3], c = triangles[t + (k + 2) % 3];
					if (sides.Contains((b, a)) || rim.Contains((a, b))) continue;
					double ax = flat[3 * a], ay = flat[3 * a + 1], dx = flat[3 * b] - ax, dy = flat[3 * b + 1] - ay, length = Math.Sqrt(dx * dx + dy * dy);
					on.Clear();
					foreach (var corner in loose)
					{
						if (corner == a || corner == b || corner == c) continue;
						double px = flat[3 * corner] - ax, py = flat[3 * corner + 1] - ay, along = (px * dx + py * dy) / length;
						if (along > 1e-6 && along < length - 1e-6 && Math.Abs(px * dy - py * dx) / length < 1e-3) on.Add((along, corner));
					}
					if (on.Count == 0) continue;
					on.Sort();
					triangles[t + (k + 1) % 3] = on[0].Corner;
					for (int i = 0; i < on.Count; ++i) triangles.AddRange([on[i].Corner, i + 1 < on.Count ? on[i + 1].Corner : b, c]);
					changed = true;
					break;
				}
			if (!changed) return;
		}
	}

	/// <summary>
	/// Flips diagonals until no triangle is reversed and thin ones are as wide as they can be. Ear clipping leaves both where
	/// an outline is almost straight.
	/// </summary>
	public static void Improve(IReadOnlyList<double> flat, List<int> triangles)
	{
		var at = new Dictionary<(int, int), int>();
		for (int i = 0; i < triangles.Count; ++i) at[(triangles[i], Next(i))] = i;
		var open = new Queue<int>();
		for (int i = 0; i < triangles.Count; ++i) open.Enqueue(i);
		for (int budget = 12 * triangles.Count; budget > 0 && open.TryDequeue(out var i); --budget)
		{
			int a = triangles[i], b = Next(i), c = triangles[After(After(i))];
			if (!at.TryGetValue((b, a), out var j)) continue;
			var d = triangles[After(After(j))];
			if (c == d || at.ContainsKey((c, d)) || at.ContainsKey((d, c))) continue;
			double before = Math.Min(Area(a, b, c), Area(b, a, d)), after = Math.Min(Area(a, d, c), Area(d, b, c));
			var better = before < 1e-9 ? after > before + 1e-9 : after > 1e-9 && Roundness(a, b, c, d) > 1e-6;
			if (!better) continue;
			at.Remove((a, b));
			at.Remove((b, a));
			Put(i / 3 * 3, a, d, c);
			Put(j / 3 * 3, d, b, c);
		}

		int After(int i) => i - i % 3 + (i + 1) % 3;
		int Next(int i) => triangles[After(i)];
		void Put(int first, int a, int b, int c)
		{
			(triangles[first], triangles[first + 1], triangles[first + 2]) = (a, b, c);
			for (int i = first; i < first + 3; ++i)
			{
				at[(triangles[i], Next(i))] = i;
				open.Enqueue(i);
			}
		}
		double Area(int a, int b, int c)
			=> (flat[3 * b] - flat[3 * a]) * (flat[3 * c + 1] - flat[3 * a + 1]) - (flat[3 * b + 1] - flat[3 * a + 1]) * (flat[3 * c] - flat[3 * a]);
		//positive when the fourth corner lies in the circle through the other three
		double Roundness(int a, int b, int c, int d)
		{
			double ax = flat[3 * a] - flat[3 * d], ay = flat[3 * a + 1] - flat[3 * d + 1], bx = flat[3 * b] - flat[3 * d], by = flat[3 * b + 1] - flat[3 * d + 1], cx = flat[3 * c] - flat[3 * d], cy = flat[3 * c + 1] - flat[3 * d + 1];
			double aa = ax * ax + ay * ay, bb = bx * bx + by * by, cc = cx * cx + cy * cy;
			var scale = Math.Max(aa, Math.Max(bb, cc));
			return (ax * (by * cc - bb * cy) - ay * (bx * cc - bb * cx) + aa * (bx * cy - by * cx)) / (scale * scale + 1e-12);
		}
	}
}
