using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AgentsSystem;

namespace Agro;

/// <summary>
/// Single trees out of what is neither ground nor building: a trunk, and a closed crown that follows the scan in every
/// direction.
/// </summary>
/// <remarks>
/// Crowns are told apart by their tops, as hills are by the saddles between them. Where trunks were seen, they decide:
/// one trunk is one tree, however many tops it has.
/// </remarks>
static class TreeBuilder
{
	const float Smallest = 2;
	/// <summary>What is higher than any tree of the city is a spire.</summary>
	const float Highest = 45;
	const float LowestCrown = 1.2f;
	/// <summary>Leaves scatter more than this across the surface they seem to have.</summary>
	const float Leafy = 0.03f;
	/// <summary>A top that rises less than this share of its height above the saddle to a higher one belongs to it.</summary>
	const float Rise = 0.03f;
	/// <summary>The same in metres where one of the two has a trunk and the other has none.</summary>
	const float RiseWithoutTrunk = 1.5f;
	const int TrunkSides = 6;
	/// <summary>Crowns with a smaller radius than this need no more than 80 triangles, metres.</summary>
	const double Bush = 2;
	const int MostTriangles = 250_000;
	/// <summary>
	/// What a tree has to show: the share of its surroundings where ground was seen, plus the share of its crown that was.
	/// Leaves let the scanner through, so a crown is seen from most sides and stands on open ground. Bits of a house that was
	/// not seen as a whole show one side, and no ground.
	/// </summary>
	const double ShownByFoliage = 0.6, ShownByOthers = 0.9;

	sealed class Trunk
	{
		public double X, Y, Radius;
	}

	public static EnvironmentDataset Of(SurfaceElements elements, int[] owner, List<ScanPlane> planes, GroundSurface ground, bool[] buildings, bool[] explained, bool[] foliage, double[] origin, string? crs, out double leftOut)
	{
		var grid = ground.Grid;
		var beside = grid.Distance(c => buildings[c]);
		var free = new bool[elements.Count];
		var height = new float[elements.Count];
		Work.For(0, (elements.Count + 65535) / 65536, chunk =>
		{
			for (int i = chunk * 65536; i < Math.Min(elements.Count, (chunk + 1) * 65536); ++i)
			{
				ref readonly var m = ref elements.Moments[i];
				//of its upper edge: points fill an element evenly, and their middle would make every tree lower than it is
				var spread = Math.Sqrt(3 * Math.Max(0, m.ZZ / m.N - m.Z / m.N * (m.Z / m.N)));
				height[i] = (float)(elements.Z[i] + spread) - ground.At(elements.X[i], elements.Y[i]);
				var cell = grid.At(elements.X[i], elements.Y[i]);
				if (elements.Vegetation != null) { free[i] = elements.Vegetation[i]; continue; }
				if (explained[i]) continue;
				if (foliage[i] && beside[cell] > 0) { free[i] = true; continue; }
				//small smooth things on a house are parts of it
				free[i] = beside[cell] > 0.6f && (owner[i] < 0 || planes[owner[i]].Area < 6) && (beside[cell] > 2.5f || elements.Roughness[i] > Leafy);
			}
		});

		var top = new float[grid.Count];
		for (int i = 0; i < free.Length; ++i)
		{
			if (!free[i] || height[i] < LowestCrown) continue;
			var cell = grid.At(elements.X[i], elements.Y[i]);
			top[cell] = Math.Max(top[cell], height[i]);
		}
		var trunks = Trunks(elements, free, height, top, grid);
		var label = Crowns(Smooth(top, grid), grid, trunks, out var crowns);

		var members = new List<int>[crowns.Count];
		for (int k = 0; k < members.Length; ++k) members[k] = [];
		for (int i = 0; i < free.Length; ++i)
			if (free[i] && height[i] > 0.4f && label[grid.At(elements.X[i], elements.Y[i])] is >= 0 and var k) members[k].Add(i);

		var (sphere, coarse) = (TreeCatalogSource.SphereOf(2), TreeCatalogSource.SphereOf(1));
		var trees = new Shape?[crowns.Count];
		for (var bush = Bush; ; bush *= 1.5)
		{
			Work.For(0, trees.Length, k => trees[k] = ShapeOf(members[k], crowns[k], elements, foliage, height, ground, beside, sphere, coarse, bush));
			var triangles = 0;
			foreach (var tree in trees) triangles += (tree?.Triangles.Length ?? 0) / 3;
			if (triangles <= MostTriangles || bush > 20) break;
		}

		//cars, people and poles
		int standing = 0, unexplained = 0;
		for (int i = 0; i < free.Length; ++i)
		{
			if (height[i] < 0.4f) continue;
			++standing;
			var cell = grid.At(elements.X[i], elements.Y[i]);
			if (beside[cell] > 1 && !explained[i] && (!free[i] || label[cell] < 0 || trees[label[cell]] == null)) ++unexplained;
		}
		leftOut = (double)unexplained / Math.Max(1, standing);

		var positions = new List<double>();
		var indices = new List<int>();
		var appearance = new List<byte>();
		var objects = new List<EnvironmentObject>();
		var used = new HashSet<string>(StringComparer.Ordinal);
		foreach (var tree in trees)
		{
			if (tree == null) continue;
			var name = string.Create(CultureInfo.InvariantCulture, $"E{tree.X + origin[0]:F0}_N{tree.Y + origin[1]:F0}");
			var id = name;
			for (int suffix = 2; !used.Add(id); ++suffix) id = $"{name}#{suffix}";
			var item = new EnvironmentObject
			{
				VertexFirst = positions.Count / 3, IndexFirst = indices.Count, Parts = 1, Id = id, Name = id,
				Height = (float)tree.Height, GroundHeight = BuildingLayer.Rounded(tree.Ground + origin[2]),
			};
			for (int i = 0; i < tree.Corners.Length; ++i) positions.Add(BuildingLayer.Rounded(tree.Corners[i] + origin[i % 3]));
			foreach (var i in tree.Triangles) indices.Add(item.VertexFirst + i);
			appearance.AddRange(tree.Appearance);
			item.VertexCount = tree.Corners.Length / 3;
			item.IndexCounts[3] = tree.Triangles.Length;
			objects.Add(item);
		}
		return new("", "", ObstacleCategory.Tree, crs, [.. positions], [.. indices], [.. objects], 0, 0) { Appearance = [.. appearance] };
	}

	static float[] Smooth(float[] top, ScanGrid grid)
	{
		var result = new float[top.Length];
		Work.For(0, grid.Height, row =>
		{
			for (int column = 0; column < grid.Width; ++column)
			{
				var c = row * grid.Width + column;
				if (top[c] == 0) continue;
				float sum = 0, weights = 0;
				for (int y = Math.Max(0, row - 1); y <= Math.Min(grid.Height - 1, row + 1); ++y)
					for (int x = Math.Max(0, column - 1); x <= Math.Min(grid.Width - 1, column + 1); ++x)
					{
						var value = top[y * grid.Width + x];
						if (value == 0) continue;
						var weight = (x == column ? 2 : 1) * (y == row ? 2 : 1);
						sum += weight * value;
						weights += weight;
					}
				result[c] = sum / weights;
			}
		});
		return result;
	}

	/// <summary>Upright, narrow and continuous between knee and head height, below something larger.</summary>
	static List<Trunk> Trunks(SurfaceElements elements, bool[] free, float[] height, float[] top, ScanGrid grid)
	{
		const float low = 0.7f, high = 2.2f;
		const int slices = 5;
		var at = new Dictionary<int, List<int>>();
		for (int i = 0; i < free.Length; ++i)
		{
			if (!free[i] || height[i] < low || height[i] >= high) continue;
			if (!at.TryGetValue(elements.Column[i], out var list)) at[elements.Column[i]] = list = [];
			list.Add(i);
		}
		var result = new List<Trunk>();
		var seen = new HashSet<int>();
		var order = new List<int>(at.Keys);
		order.Sort();
		var stack = new Stack<int>();
		foreach (var start in order)
		{
			if (!seen.Add(start)) continue;
			stack.Push(start);
			var group = new List<int>();
			while (stack.TryPop(out var c))
			{
				group.AddRange(at[c]);
				for (int dy = -1; dy <= 1; ++dy)
					for (int dx = -1; dx <= 1; ++dx)
					{
						var next = c + dy * elements.Grid.Width + dx;
						if (at.ContainsKey(next) && seen.Add(next)) stack.Push(next);
					}
			}
			double x = 0, y = 0, spread = 0;
			var filled = 0;
			foreach (var i in group)
			{
				(x, y) = (x + elements.X[i], y + elements.Y[i]);
				filled |= 1 << (int)((height[i] - low) / (high - low) * slices);
			}
			(x, y) = (x / group.Count, y / group.Count);
			var widest = 0.0;
			foreach (var i in group)
			{
				var d = Math.Sqrt((elements.X[i] - x) * (elements.X[i] - x) + (elements.Y[i] - y) * (elements.Y[i] - y));
				spread += d;
				widest = Math.Max(widest, d);
			}
			if (widest > 0.7 || int.PopCount(filled) < slices - 1) continue;
			if (!grid.Contains((float)x, (float)y) || top[grid.At((float)x, (float)y)] < Smallest) continue;
			result.Add(new() { X = x, Y = y, Radius = Math.Clamp(spread / group.Count, 0.08, 0.6) });
		}
		return result;
	}

	sealed class Crown
	{
		public float Top;
		public int Cell;
		public Trunk? Trunk;
	}

	/// <summary>The crown of every cell, -1 where there is none.</summary>
	static int[] Crowns(float[] top, ScanGrid grid, List<Trunk> trunks, out List<Crown> crowns)
	{
		var order = new List<int>();
		for (int c = 0; c < top.Length; ++c) if (top[c] > 0) order.Add(c);
		order.Sort((a, b) => top[b].CompareTo(top[a]) is var by and not 0 ? by : a.CompareTo(b));
		var label = new int[top.Length];
		Array.Fill(label, -1);
		var parent = new List<int>();
		var peaks = new List<Crown>();
		var saddles = new List<(float Height, int A, int B)>();
		int Find(int i)
		{
			while (parent[i] != i) i = parent[i] = parent[parent[i]];
			return i;
		}
		//from the tops down: a cell joins the crown it touches, and where two meet is their saddle
		foreach (var c in order)
		{
			int column = c % grid.Width, row = c / grid.Width, home = -1;
			for (int y = Math.Max(0, row - 1); y <= Math.Min(grid.Height - 1, row + 1); ++y)
				for (int x = Math.Max(0, column - 1); x <= Math.Min(grid.Width - 1, column + 1); ++x)
				{
					if (label[y * grid.Width + x] < 0) continue;
					var other = Find(label[y * grid.Width + x]);
					if (home < 0) { home = other; continue; }
					if (home == other) continue;
					var (higher, lower) = peaks[home].Top >= peaks[other].Top ? (home, other) : (other, home);
					if (peaks[lower].Top - top[c] < Math.Clamp(Rise * peaks[lower].Top, 0.2f, 0.7f)) { parent[lower] = higher; home = higher; }
					else
					{
						saddles.Add((top[c], higher, lower));
						home = higher;
					}
				}
			if (home < 0)
			{
				home = parent.Count;
				parent.Add(home);
				peaks.Add(new() { Top = top[c], Cell = c });
			}
			label[c] = home;
		}

		//a trunk belongs to the crown above it
		foreach (var trunk in trunks)
		{
			var crown = peaks[Find(label[grid.At((float)trunk.X, (float)trunk.Y)])];
			crown.Trunk ??= trunk;
		}
		foreach (var (saddle, one, two) in saddles)
		{
			int a = Find(one), b = Find(two);
			if (a == b) continue;
			var (higher, lower) = peaks[a].Top >= peaks[b].Top ? (a, b) : (b, a);
			if ((peaks[a].Trunk == null) == (peaks[b].Trunk == null) || peaks[lower].Top - saddle > RiseWithoutTrunk) continue;
			parent[lower] = higher;
			peaks[higher].Trunk ??= peaks[lower].Trunk;
		}

		for (int c = 0; c < label.Length; ++c) if (label[c] >= 0) label[c] = Find(label[c]);
		var waists = Waists(top, grid, label);
		foreach (var (cell, region) in waists)
		{
			//a part of its own, with the trunk that stands below it
			var part = parent.Count;
			parent.Add(part);
			peaks.Add(new() { Top = top[cell], Cell = cell });
			foreach (var c in region) label[c] = part;
		}
		if (waists.Count > 0) foreach (var peak in peaks) peak.Trunk = null;

		//several trunks below one crown: every cell to the nearest
		var number = new Dictionary<int, List<int>>();
		crowns = [];
		var own = new List<Trunk>[peaks.Count];
		foreach (var trunk in trunks)
		{
			var k = Find(label[grid.At((float)trunk.X, (float)trunk.Y)]);
			(own[k] ??= []).Add(trunk);
			peaks[k].Trunk ??= trunk;
		}
		for (int k = 0; k < peaks.Count; ++k)
		{
			if (Find(k) != k) continue;
			var list = number[k] = [];
			if (own[k] is not { Count: > 1 } several) { list.Add(crowns.Count); crowns.Add(peaks[k]); continue; }
			foreach (var trunk in several)
			{
				//two stems of one tree
				var twin = false;
				foreach (var other in list) twin |= Math.Abs(crowns[other].Trunk!.X - trunk.X) + Math.Abs(crowns[other].Trunk!.Y - trunk.Y) < 1.5;
				if (twin) continue;
				list.Add(crowns.Count);
				crowns.Add(new() { Top = peaks[k].Top, Cell = peaks[k].Cell, Trunk = trunk });
			}
		}
		for (int c = 0; c < label.Length; ++c)
		{
			if (label[c] < 0) continue;
			var list = number[Find(label[c])];
			var best = list[0];
			if (list.Count > 1)
			{
				var (x, y) = grid.Middle(c);
				var least = double.MaxValue;
				foreach (var k in list)
				{
					double dx = crowns[k].Trunk!.X - x, dy = crowns[k].Trunk!.Y - y;
					if (dx * dx + dy * dy < least) { least = dx * dx + dy * dy; best = k; }
				}
			}
			label[c] = best;
		}
		return label;
	}

	/// <summary>
	/// Crowns that touch without a saddle between their tops, because one is much lower, still show in the outline: it has a
	/// waist where they meet. Returns the parts to separate.
	/// </summary>
	static List<(int Cell, List<int> Region)> Waists(float[] top, ScanGrid grid, int[] label)
	{
		//the outline is where the crowns end or drop
		const float drop = 1.2f;
		bool IsEdge(int c)
		{
			if (top[c] == 0) return true;
			int column = c % grid.Width, row = c / grid.Width;
			return (column > 0 && top[c - 1] > top[c] + drop) || (column + 1 < grid.Width && top[c + 1] > top[c] + drop)
				|| (row > 0 && top[c - grid.Width] > top[c] + drop) || (row + 1 < grid.Height && top[c + grid.Width] > top[c] + drop);
		}
		var inside = grid.Distance(IsEdge);
		var cells = new Dictionary<int, List<int>>();
		for (int c = 0; c < label.Length; ++c)
		{
			if (label[c] < 0) continue;
			if (!cells.TryGetValue(label[c], out var list)) cells[label[c]] = list = [];
			list.Add(c);
		}
		var result = new List<(int, List<int>)>();
		var part = new Dictionary<int, int>();
		var parent = new List<int>();
		var peak = new List<int>();
		int Find(int i)
		{
			while (parent[i] != i) i = parent[i] = parent[parent[i]];
			return i;
		}
		foreach (var region in cells.Values)
		{
			//seen from the street, tops are ragged and say nothing
			var ragged = 0;
			foreach (var c in region) if (inside[c] == 0) ++ragged;
			if (region.Count * grid.Cell * grid.Cell < 12 || ragged > 0.3 * region.Count) continue;
			region.Sort((a, b) => inside[b].CompareTo(inside[a]) is var by and not 0 ? by : a.CompareTo(b));
			part.Clear();
			parent.Clear();
			peak.Clear();
			foreach (var c in region)
			{
				var home = -1;
				for (int dy = -1; dy <= 1; ++dy)
					for (int dx = -1; dx <= 1; ++dx)
					{
						if (c % grid.Width + dx < 0 || c % grid.Width + dx >= grid.Width || !part.TryGetValue(c + dy * grid.Width + dx, out var other)) continue;
						other = Find(other);
						if (home < 0) { home = other; continue; }
						if (home == other) continue;
						var (wider, narrower) = inside[peak[home]] >= inside[peak[other]] ? (home, other) : (other, home);
						if (inside[peak[narrower]] < 1.1f || inside[c] > 0.7f * inside[peak[narrower]]) parent[narrower] = wider;
						home = wider;
					}
				if (home < 0)
				{
					home = parent.Count;
					parent.Add(home);
					peak.Add(c);
				}
				part[c] = home;
			}
			var separate = new Dictionary<int, List<int>>();
			foreach (var c in region)
			{
				var k = Find(part[c]);
				if (k == 0) continue;
				if (!separate.TryGetValue(k, out var list)) separate[k] = list = [];
				list.Add(c);
			}
			foreach (var (k, list) in separate) if (inside[peak[k]] >= 1.1f) result.Add((peak[k], list));
		}
		return result;
	}

	sealed class Shape
	{
		public double X, Y, Ground, Height;
		public double[] Corners = [];
		public int[] Triangles = [];
		public byte[] Appearance = [];
	}

	/// <summary>The share of a circle where the ground was seen.</summary>
	static double GroundAround(GroundSurface ground, double x, double y, double radius)
	{
		var grid = ground.Grid;
		int measured = 0, all = 0;
		for (var dy = -radius; dy <= radius; dy += grid.Cell)
			for (var dx = -radius; dx <= radius; dx += grid.Cell)
			{
				if (dx * dx + dy * dy > radius * radius) continue;
				++all;
				if (ground.IsMeasured(grid.At((float)(x + dx), (float)(y + dy)))) ++measured;
			}
		return (double)measured / Math.Max(1, all);
	}

	static Shape? ShapeOf(List<int> members, Crown crown, SurfaceElements elements, bool[] foliage, float[] height, GroundSurface ground, float[] beside, TreeCatalogSource.Sphere sphere, TreeCatalogSource.Sphere coarse, double bush)
	{
		if (members.Count < 25) return null;
		var rough = 0;
		foreach (var i in members) if (foliage[i] || elements.Roughness[i] > Leafy) ++rough;
		if (rough < 0.4 * members.Count) return null;
		var certain = 0;
		foreach (var i in members) if (foliage[i]) ++certain;

		//the middle of what is seen from above, each half metre once
		double x = 0, y = 0;
		var cells = new HashSet<int>();
		foreach (var i in members)
			if (height[i] > LowestCrown && cells.Add(ground.Grid.At(elements.X[i], elements.Y[i]))) (x, y) = (x + elements.X[i], y + elements.Y[i]);
		if (cells.Count < 5) return null;
		(x, y) = (x / cells.Count, y / cells.Count);
		//a small lump on a wall can also be a cornice or a sign
		var isFoliage = 2 * certain > members.Count && cells.Count * ground.Grid.Cell * ground.Grid.Cell > 7;
		double tx = crown.Trunk?.X ?? x, ty = crown.Trunk?.Y ?? y;

		//the crown begins where the tree gets wide
		var layers = new List<double>[64];
		var heights = new List<float>();
		foreach (var i in members)
		{
			heights.Add(height[i]);
			(layers[Math.Min(63, (int)(height[i] * 2))] ??= []).Add(Math.Sqrt((elements.X[i] - tx) * (elements.X[i] - tx) + (elements.Y[i] - ty) * (elements.Y[i] - ty)));
		}
		heights.Sort();
		var top = (double)heights[(int)(0.998 * (heights.Count - 1))];
		if (!(top >= Smallest && top <= Highest)) return null;
		//what hangs from the eaves, or stands on a roof that was not recognised
		var atWall = 0;
		foreach (var i in members) if (beside[ground.Grid.At(elements.X[i], elements.Y[i])] < 2.5f) ++atWall;
		if (crown.Trunk == null && !isFoliage && 2 * atWall > members.Count && heights[heights.Count / 10] > 0.6 * top) return null;
		var bottom = 0.0;
		for (int k = 0; k < layers.Length; ++k)
		{
			if (layers[k] is not { Count: >= 4 } layer) continue;
			layer.Sort();
			if (layer[(int)(0.8 * layer.Count)] < 0.9) continue;
			bottom = k / 2.0;
			break;
		}
		if (bottom <= 0 || top - bottom < 0.8) bottom = Math.Max(0.5, 0.45 * top);
		var z0 = ground.At((float)tx, (float)ty);
		double middle = (top + bottom) / 2, halfHeight = (top - bottom) / 2 + 0.1;
		var reach = new List<double>();
		foreach (var i in members)
			if (height[i] >= bottom) reach.Add(Math.Sqrt((elements.X[i] - x) * (elements.X[i] - x) + (elements.Y[i] - y) * (elements.Y[i] - y)));
		if (reach.Count < 20) return null;
		reach.Sort();
		var halfWidth = Math.Max(0.5, reach[(int)(0.95 * (reach.Count - 1))]);
		//too slender for a tree
		if (crown.Trunk == null && !isFoliage && halfWidth < (2 * atWall > members.Count ? 0.15 : 0.07) * top) return null;

		if (halfWidth < bush) sphere = coarse;

		//distance in every direction, as a share of an ellipsoid with the crown's size
		var points = sphere.Points;
		var count = points.Length / 3;
		var distances = new List<float>[count];
		var colours = elements.Colour == null ? null : new List<int>[count];
		foreach (var i in members)
		{
			if (height[i] < bottom) continue;
			double u = (elements.X[i] - x) / halfWidth, v = (elements.Y[i] - y) / halfWidth, w = (height[i] - middle) / halfHeight, d = Math.Sqrt(u * u + v * v + w * w);
			if (d < 1e-3) continue;
			var best = 0;
			var most = double.MinValue;
			for (int k = 0; k < count; ++k)
			{
				var dot = u * points[3 * k] + v * points[3 * k + 1] + w * points[3 * k + 2];
				if (dot > most) { most = dot; best = k; }
			}
			(distances[best] ??= []).Add((float)d);
			if (colours != null) (colours[best] ??= []).Add(i);
		}
		var neighbours = new HashSet<int>[count];
		for (int k = 0; k < count; ++k) neighbours[k] = [];
		for (int t = 0; t < sphere.Triangles.Length; ++t)
		{
			int a = sphere.Triangles[t], b = sphere.Triangles[t - t % 3 + (t + 1) % 3];
			neighbours[a].Add(b);
			neighbours[b].Add(a);
		}
		var share = new double[count];
		var isSeen = new bool[count];
		var seen = 0;
		for (int k = 0; k < count; ++k)
		{
			share[k] = double.NaN;
			if (distances[k] is not { } list) continue;
			list.Sort();
			share[k] = Math.Clamp(list[(int)(0.9 * (list.Count - 1))], 0.3, 1.25);
			isSeen[k] = true;
			++seen;
		}
		//a scan that names its plants needs no proof
		if (elements.Vegetation == null && GroundAround(ground, x, y, halfWidth + 1) + (double)seen / count < (2 * certain > members.Count ? ShownByFoliage : ShownByOthers)) return null;
		for (int round = 0; round < 12; ++round)
		{
			var next = (double[])share.Clone();
			for (int k = 0; k < count; ++k)
			{
				if (!double.IsNaN(share[k])) continue;
				double sum = 0;
				var n = 0;
				foreach (var other in neighbours[k]) if (!double.IsNaN(share[other])) { sum += share[other]; ++n; }
				//an unseen side is about as full as an ellipsoid
				if (n > 0) next[k] = (sum / n + 1) / 2;
			}
			share = next;
		}
		var smooth = new double[count];
		for (int k = 0; k < count; ++k)
		{
			double sum = 0;
			foreach (var other in neighbours[k]) sum += double.IsNaN(share[other]) ? 1 : share[other];
			smooth[k] = 0.6 * (double.IsNaN(share[k]) ? 1 : share[k]) + 0.4 * sum / neighbours[k].Count;
		}

		var corners = new List<double>(3 * (2 * TrunkSides + count));
		var appearance = new List<byte>();
		var radius = crown.Trunk?.Radius ?? Math.Clamp(0.012 * top, 0.1, 0.4);
		for (int k = 0; k < TrunkSides; ++k)
		{
			var angle = 2 * Math.PI * k / TrunkSides;
			double dx = radius * Math.Cos(angle), dy = radius * Math.Sin(angle);
			corners.AddRange([tx + dx, ty + dy, z0]);
			//up into the crown, where that is
			corners.AddRange([(crown.Trunk == null ? x : tx) + dx, (crown.Trunk == null ? y : ty) + dy, z0 + middle]);
		}
		var trunkColour = Colour(members.FindAll(i => height[i] < bottom && height[i] > 0.4f));
		var trunkSeen = crown.Trunk != null;
		for (int k = 0; k < 2 * TrunkSides; ++k)
			appearance.AddRange([(byte)(trunkColour >> 16), (byte)(trunkColour >> 8), (byte)trunkColour, (byte)((trunkSeen ? 0 : EnvironmentDataset.Guessed) | (trunkColour != 0 && trunkSeen ? EnvironmentDataset.Coloured : 0))]);
		var crownColour = Colour(members.FindAll(i => height[i] >= bottom));
		for (int k = 0; k < count; ++k)
		{
			corners.AddRange([x + halfWidth * smooth[k] * points[3 * k], y + halfWidth * smooth[k] * points[3 * k + 1], z0 + middle + halfHeight * smooth[k] * points[3 * k + 2]]);
			var near = isSeen[k];
			foreach (var other in neighbours[k]) near |= isSeen[other];
			var colour = colours?[k] is { } list ? Colour(list) : 0;
			if (colour == 0) colour = crownColour;
			appearance.AddRange([(byte)(colour >> 16), (byte)(colour >> 8), (byte)colour, (byte)((near ? 0 : EnvironmentDataset.Guessed) | (colour != 0 ? EnvironmentDataset.Coloured : 0))]);
		}
		var triangles = new List<int>();
		for (int k = 0; k < TrunkSides; ++k)
		{
			int b0 = 2 * k, t0 = b0 + 1, b1 = 2 * ((k + 1) % TrunkSides), t1 = b1 + 1;
			triangles.AddRange([b0, b1, t1, b0, t1, t0]);
		}
		foreach (var i in sphere.Triangles) triangles.Add(2 * TrunkSides + i);
		return new() { X = tx, Y = ty, Ground = z0, Height = top, Corners = [.. corners], Triangles = [.. triangles], Appearance = [.. appearance] };

		//the mean as 0xRRGGBB, 0 without colours
		int Colour(List<int> some)
		{
			if (elements.Colour is not { } source) return 0;
			long r = 0, g = 0, b = 0, n = 0;
			foreach (var i in some)
			{
				if ((source[3 * i] | source[3 * i + 1] | source[3 * i + 2]) == 0) continue;
				(r, g, b, n) = (r + source[3 * i], g + source[3 * i + 1], b + source[3 * i + 2], n + 1);
			}
			return n == 0 ? 0 : (int)(r / n) << 16 | (int)(g / n) << 8 | (int)(b / n);
		}
	}
}
