using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Agro;

/// <summary>What stands out from the walls - balconies, bays, cornices - as boxes in front of them.</summary>
/// <remarks>The wall itself stays flat and whole. Its boxes are of the kind "other", so aligning a facade only sees the wall.</remarks>
static class WallRelief
{
	const float Cell = 0.25f;
	/// <summary>Nearer to the wall than this is the wall, metres.</summary>
	const float Shallowest = 0.15f;
	const float Deepest = 2.5f;
	/// <summary>Up to here it can as well be a car, a hedge or a shop's goods, metres above the ground.</summary>
	const float Lowest = 2.4f;
	const float SmallestArea = 0.5f;
	public const int FacesOfBox = 6;
	/// <summary>A tile of old town has ten thousands of cornices and sills. The largest are kept, and those near the point of interest.</summary>
	const int MostBoxes = 10_000;
	const double Near = 100;
	/// <summary>Leaves scatter more than this across the surface they seem to have.</summary>
	const float MaxRoughness = 0.08f;

	/// <summary>Returns the boxes; <paramref name="explained"/> tells which elements lie on a wall or in one of them.</summary>
	public static List<BuildingFace> Of(List<BuildingFace> faces, SurfaceElements elements, List<ScanPlane> planes, int[] owner, GroundSurface ground, bool[] buildings, bool[] foliage, double focusX, double focusY, out bool[] explained)
	{
		//what lies on a wall already is part of it, whichever wall it stands in front of
		var known = (bool[])foliage.Clone();
		Work.For(0, faces.Count, f =>
		{
			if (faces[f].Kind == BuildingSurfaceKind.Wall) new Front(faces[f], elements).Each(-Shallowest, Shallowest, 0.3, (i, _, _) => known[i] = true);
		});
		var found = new List<BuildingFace>?[faces.Count];
		var boxed = new bool[elements.Count];
		Work.For(0, faces.Count, f =>
		{
			if (faces[f].Kind == BuildingSurfaceKind.Wall) found[f] = Of(faces[f], elements, planes, owner, known, boxed, ground, buildings);
		});
		var result = new List<BuildingFace>();
		foreach (var list in found) if (list != null) result.AddRange(list);
		for (int i = 0; i < boxed.Length; ++i) boxed[i] = (boxed[i] || known[i]) && !foliage[i];
		if (result.Count > MostBoxes * FacesOfBox) result = Largest(result, focusX, focusY);
		explained = boxed;
		return result;
	}

	static List<BuildingFace> Largest(List<BuildingFace> boxes, double focusX, double focusY)
	{
		var order = new int[boxes.Count / FacesOfBox];
		var weight = new double[order.Length];
		for (int k = 0; k < order.Length; ++k)
		{
			//its front, and how far that stands out
			var p = boxes[k * FacesOfBox].Corners;
			var side = boxes[k * FacesOfBox + 2].Corners;
			double width = Math.Sqrt((p[3] - p[0]) * (p[3] - p[0]) + (p[4] - p[1]) * (p[4] - p[1])), reach = Math.Sqrt((side[3] - side[0]) * (side[3] - side[0]) + (side[4] - side[1]) * (side[4] - side[1]));
			var away = Math.Sqrt((p[0] - focusX) * (p[0] - focusX) + (p[1] - focusY) * (p[1] - focusY));
			(order[k], weight[k]) = (k, width * (p[8] - p[5]) * reach * (away < Near ? 10 : 1));
		}
		Array.Sort(order, (a, b) => weight[b].CompareTo(weight[a]) is var by and not 0 ? by : a.CompareTo(b));
		Array.Sort(order, 0, MostBoxes);
		var result = new List<BuildingFace>(MostBoxes * FacesOfBox);
		for (int k = 0; k < MostBoxes; ++k) result.AddRange(boxes.GetRange(order[k] * FacesOfBox, FacesOfBox));
		return result;
	}

	/// <summary>The space in front of a wall: along it, up, and out.</summary>
	sealed class Front
	{
		readonly BuildingFace Wall;
		readonly SurfaceElements Elements;
		public readonly double X, Y, UX, UY, From, To, Low, High;

		public Front(BuildingFace wall, SurfaceElements elements)
		{
			(Wall, Elements) = (wall, elements);
			(X, Y, UX, UY) = (wall.Corners[0], wall.Corners[1], -wall.NY, wall.NX);
			(From, To, Low, High) = (double.MaxValue, double.MinValue, double.MaxValue, double.MinValue);
			for (int i = 0; i < wall.Corners.Count; i += 3)
			{
				var t = (wall.Corners[i] - X) * UX + (wall.Corners[i + 1] - Y) * UY;
				(From, To) = (Math.Min(From, t), Math.Max(To, t));
				(Low, High) = (Math.Min(Low, wall.Corners[i + 2]), Math.Max(High, wall.Corners[i + 2]));
			}
		}

		/// <summary>Every element between two distances from the wall, with its place along the wall and its distance.</summary>
		public void Each(double near, double far, double around, Action<int, double, double> visit)
		{
			var grid = Elements.Grid;
			var visited = new HashSet<int>();
			for (double t = From - around; t < To + around + 0.2; t += 0.2)
				for (double d = near - 0.2; d < far + 0.4; d += 0.2)
				{
					float px = (float)(X + UX * t + Wall.NX * d), py = (float)(Y + UY * t + Wall.NY * d);
					if (!grid.Contains(px, py)) continue;
					var column = grid.At(px, py);
					if (!visited.Add(column)) continue;
					for (int i = Elements.ColumnFirst[column]; i < Elements.ColumnFirst[column + 1]; ++i)
					{
						if (Elements.Z[i] < Low - around || Elements.Z[i] > High + around) continue;
						double ex = Elements.X[i] - X, ey = Elements.Y[i] - Y, along = ex * UX + ey * UY, away = ex * Wall.NX + ey * Wall.NY;
						if (along >= From - around && along <= To + around && away >= near && away <= far) visit(i, along, away);
					}
				}
		}
	}

	static List<BuildingFace>? Of(BuildingFace wall, SurfaceElements elements, List<ScanPlane> planes, int[] owner, bool[] known, bool[] boxed, GroundSurface ground, bool[] buildings)
	{
		var front = new Front(wall, elements);
		double ux = front.UX, uy = front.UY, x0 = front.X, y0 = front.Y, from = front.From, to = front.To, high = front.High;
		var low = Math.Max(front.Low + 0.3, ground.At((float)(x0 + ux * (from + to) / 2), (float)(y0 + uy * (from + to) / 2)) + Lowest);
		int width = (int)Math.Ceiling((to - from) / Cell), height = (int)Math.Ceiling((high - low) / Cell);
		if (width < 3 || height < 1) return null;

		//in front of a step between two roofs stand chimneys and dormers
		int open = 0, places = 0;
		bool IsOpen(double t, double d)
		{
			float px = (float)(x0 + ux * t + wall.NX * d), py = (float)(y0 + uy * t + wall.NY * d);
			return ground.Grid.Contains(px, py) && !buildings[ground.Grid.At(px, py)];
		}
		for (var t = from + 0.25; t < to; t += 0.5, ++places) if (IsOpen(t, 1.5)) ++open;
		if (2 * open <= places) return null;

		//deepest and shallowest thing in front of every cell of the wall
		var depth = new float[width * height];
		var nearest = new float[width * height];
		Array.Fill(nearest, float.MaxValue);
		var any = false;
		front.Each(Shallowest, Deepest, 0, (i, along, away) =>
		{
			if (known[i] || elements.Z[i] < low || elements.Z[i] >= high || elements.Roughness[i] > MaxRoughness || !IsOpen(along, away + 0.5)) return;
			//a large surface that runs another way is the next building
			if (owner[i] >= 0 && planes[owner[i]] is { Area: > 10 } plane && Math.Abs(plane.NX * wall.NX + plane.NY * wall.NY) < 0.9) return;
			var c = Math.Min((int)((elements.Z[i] - low) / Cell), height - 1) * width + Math.Min((int)((along - from) / Cell), width - 1);
			depth[c] = Math.Max(depth[c], (float)away);
			nearest[c] = Math.Min(nearest[c], (float)away);
			any = true;
		});
		if (!any) return null;
		//elements are a little larger than these cells
		var closed = (float[])depth.Clone();
		for (int row = 0; row < height; ++row)
			for (int column = 0; column < width; ++column)
			{
				if (depth[row * width + column] > 0) continue;
				float left = column > 0 ? depth[row * width + column - 1] : 0, right = column + 1 < width ? depth[row * width + column + 1] : 0;
				float below = row > 0 ? depth[(row - 1) * width + column] : 0, above = row + 1 < height ? depth[(row + 1) * width + column] : 0;
				if ((left > 0 && right > 0) || (below > 0 && above > 0)) closed[row * width + column] = Math.Max(Math.Max(left, right), Math.Max(below, above));
			}

		var boxes = new List<(int Left, int Bottom, int Right, int Top, float Reach)>();
		var seen = new bool[closed.Length];
		var stack = new Stack<int>();
		var patch = new List<int>();
		for (int start = 0; start < closed.Length; ++start)
		{
			if (seen[start] || closed[start] == 0) continue;
			patch.Clear();
			var attached = float.MaxValue;
			seen[start] = true;
			stack.Push(start);
			while (stack.TryPop(out var c))
			{
				patch.Add(c);
				attached = Math.Min(attached, nearest[c]);
				int column = c % width, row = c / width;
				for (int y = Math.Max(0, row - 1); y <= Math.Min(height - 1, row + 1); ++y)
					for (int x = Math.Max(0, column - 1); x <= Math.Min(width - 1, column + 1); ++x)
					{
						var next = y * width + x;
						if (seen[next] || closed[next] == 0 || Math.Abs(closed[next] - closed[c]) > 1) continue;
						seen[next] = true;
						stack.Push(next);
					}
			}
			//a lamp or a sign across the street does not reach the wall
			if (patch.Count * Cell * Cell < SmallestArea || attached > 0.6f) continue;
			Divide(patch, closed, width, (left, bottom, right, top, reach) => boxes.Add((left, bottom, right, top, reach)));
		}
		if (boxes.Count == 0) return null;

		//cells are coarse: the elements in a box, and in the fringe around it, tell where it ends
		var inside = new int[closed.Length];
		for (int k = boxes.Count - 1; k >= 0; --k)
		{
			var (left, bottom, right, top, _) = boxes[k];
			for (int y = Math.Max(0, bottom - 1); y < Math.Min(height, top + 1); ++y)
				for (int x = Math.Max(0, left - 1); x < Math.Min(width, right + 1); ++x)
					if (inside[y * width + x] == 0 || (y >= bottom && y < top && x >= left && x < right)) inside[y * width + x] = k + 1;
		}
		var ends = new List<float>[4 * boxes.Count];
		for (int k = 0; k < ends.Length; ++k) ends[k] = [];
		front.Each(0, Deepest, 0.3, (i, along, away) =>
		{
			var c = Math.Clamp((int)Math.Floor((elements.Z[i] - low) / Cell), 0, height - 1) * width + Math.Clamp((int)Math.Floor((along - from) / Cell), 0, width - 1);
			if (elements.Z[i] < low - Cell || inside[c] == 0) return;
			var k = inside[c] - 1;
			if (away > boxes[k].Reach + 0.3) return;
			boxed[i] = true;
			//beside the wall, an element holds some of both
			if (known[i] || away < Math.Min(0.35, 0.6 * boxes[k].Reach)) return;
			ref readonly var m = ref elements.Moments[i];
			double x = m.X / m.N, y = m.Y / m.N, z = m.Z / m.N;
			//points fill their element evenly
			var upright = (float)Math.Sqrt(3 * Math.Max(0, m.ZZ / m.N - z * z));
			var level = (float)Math.Sqrt(3 * Math.Max(0, ux * ux * (m.XX / m.N - x * x) + uy * uy * (m.YY / m.N - y * y) + 2 * ux * uy * (m.XY / m.N - x * y)));
			ends[4 * k].Add((float)(along - from) - level);
			ends[4 * k + 1].Add(elements.Z[i] - upright);
			ends[4 * k + 2].Add((float)(along - from) + level);
			ends[4 * k + 3].Add(elements.Z[i] + upright);
		});
		var result = new List<BuildingFace>();
		for (int k = 0; k < boxes.Count; ++k)
		{
			var (left, bottom, right, top, reach) = boxes[k];
			double t0 = End(4 * k, 0.03, left * Cell), z0 = End(4 * k + 1, 0.03, low + bottom * Cell), t1 = End(4 * k + 2, 0.97, right * Cell), z1 = End(4 * k + 3, 0.97, low + top * Cell);
			if (t1 - t0 < 0.1 || z1 - z0 < 0.05) continue;
			result.AddRange(Box(wall, x0 + ux * from, y0 + uy * from, Math.Max(0, t0), Math.Min(t1, to - from), z0, Math.Min(z1, high), reach));
		}
		return result;

		double End(int list, double share, double cell)
		{
			if (ends[list].Count == 0) return cell;
			ends[list].Sort();
			return Math.Clamp(ends[list][(int)(share * (ends[list].Count - 1))], cell - 1.2 * Cell, cell + 1.2 * Cell);
		}
	}

	/// <summary>Covers a patch with rectangles, each of about one depth.</summary>
	static void Divide(List<int> patch, float[] depth, int width, Action<int, int, int, int, float> emit)
	{
		patch = WithoutFringe(patch, width);
		if (patch.Count * Cell * Cell < SmallestArea / 2) return;
		int left = int.MaxValue, bottom = int.MaxValue, right = 0, top = 0;
		var depths = new float[patch.Count];
		for (int i = 0; i < patch.Count; ++i)
		{
			int x = patch[i] % width, y = patch[i] / width;
			(left, right, bottom, top) = (Math.Min(left, x), Math.Max(right, x + 1), Math.Min(bottom, y), Math.Max(top, y + 1));
			depths[i] = depth[patch[i]];
		}
		Array.Sort(depths);
		var full = (double)patch.Count / ((right - left) * (top - bottom));
		var even = depths[(int)(0.9 * (depths.Length - 1))] - depths[(int)(0.1 * depths.Length)] < 0.3f;
		if ((full > 0.8 && even) || (right - left <= 2 && top - bottom <= 2)) { emit(left, bottom, right, top, depths[(int)(0.8 * (depths.Length - 1))]); return; }

		//where the two sides are fullest and most even
		var best = double.MaxValue;
		(bool Across, int At) cut = (true, left + 1);
		for (int axis = 0; axis < 2; ++axis)
		{
			var across = axis == 0;
			int first = across ? left : bottom, last = across ? right : top;
			var count = new int[last - first];
			var sum = new double[last - first];
			var squares = new double[last - first];
			var ends = new (int Low, int High)[last - first];
			Array.Fill(ends, (int.MaxValue, -1));
			foreach (var c in patch)
			{
				int at = (across ? c % width : c / width) - first, other = across ? c / width : c % width;
				++count[at];
				sum[at] += depth[c];
				squares[at] += depth[c] * depth[c];
				ends[at] = (Math.Min(ends[at].Low, other), Math.Max(ends[at].High, other));
			}
			for (int split = 1; split < last - first; ++split)
			{
				var cost = Cost(0, split) + Cost(split, last - first);
				if (cost < best) { best = cost; cut = (across, first + split); }
			}
			double Cost(int a, int b)
			{
				int n = 0, lowest = int.MaxValue, highest = -1;
				double s = 0, q = 0;
				for (int i = a; i < b; ++i)
				{
					(n, s, q) = (n + count[i], s + sum[i], q + squares[i]);
					(lowest, highest) = (Math.Min(lowest, ends[i].Low), Math.Max(highest, ends[i].High));
				}
				//empty cells of the rectangle, and how much the depth varies in units of 30 cm
				return n == 0 ? 0 : (double)(b - a) * (highest - lowest + 1) - n + (q - s * s / n) / 0.09;
			}
		}
		List<int> one = [], two = [];
		foreach (var c in patch) ((cut.Across ? c % width : c / width) < cut.At ? one : two).Add(c);
		if (one.Count == 0 || two.Count == 0) return;
		//a strip along the edge of something larger is its edge
		if (one.Count < 0.35 * two.Count && IsStrip(one, width, cut.Across)) one.Clear();
		if (two.Count < 0.35 * one.Count && IsStrip(two, width, cut.Across)) two.Clear();
		Divide(one, depth, width, emit);
		Divide(two, depth, width, emit);
	}

	static bool IsStrip(List<int> patch, int width, bool across)
	{
		int first = int.MaxValue, last = 0;
		foreach (var c in patch)
		{
			var at = across ? c % width : c / width;
			(first, last) = (Math.Min(first, at), Math.Max(last, at));
		}
		return first == last;
	}

	/// <summary>
	/// Drops the outermost row or column where it is only partly there and the next one is whole: elements that lie half
	/// over the edge, which would each become a small box.
	/// </summary>
	static List<int> WithoutFringe(List<int> patch, int width)
	{
		int left = int.MaxValue, bottom = int.MaxValue, right = 0, top = 0;
		foreach (var c in patch)
			(left, right, bottom, top) = (Math.Min(left, c % width), Math.Max(right, c % width), Math.Min(bottom, c / width), Math.Max(top, c / width));
		if (right - left < 2 && top - bottom < 2) return patch;
		var columns = new int[right - left + 1];
		var rows = new int[top - bottom + 1];
		foreach (var c in patch) { ++columns[c % width - left]; ++rows[c / width - bottom]; }
		bool low = IsFringe(rows, 0, 1, columns.Length), high = IsFringe(rows, rows.Length - 1, -1, columns.Length);
		bool near = IsFringe(columns, 0, 1, rows.Length), far = IsFringe(columns, columns.Length - 1, -1, rows.Length);
		if (!(low || high || near || far)) return patch;
		return patch.FindAll(c => !(low && c / width == bottom || high && c / width == top || near && c % width == left || far && c % width == right));

		static bool IsFringe(int[] counts, int at, int inward, int whole) => counts.Length > 2 && counts[at] < 0.7 * whole && counts[at + inward] >= 0.7 * whole;
	}

	static List<BuildingFace> Box(BuildingFace wall, double x, double y, double from, double to, double low, double high, double reach)
	{
		double ux = -wall.NY, uy = wall.NX, nx = wall.NX, ny = wall.NY;
		//its back is in the wall, so that no light gets between them
		const double back = -0.02;
		var faces = new List<BuildingFace>(6);
		Add(nx, ny, 0, (from, reach, low), (to, reach, low), (to, reach, high), (from, reach, high));
		Add(-nx, -ny, 0, (to, back, low), (from, back, low), (from, back, high), (to, back, high));
		Add(ux, uy, 0, (to, reach, low), (to, back, low), (to, back, high), (to, reach, high));
		Add(-ux, -uy, 0, (from, back, low), (from, reach, low), (from, reach, high), (from, back, high));
		Add(0, 0, 1, (from, reach, high), (to, reach, high), (to, back, high), (from, back, high));
		Add(0, 0, -1, (from, back, low), (to, back, low), (to, reach, low), (from, reach, low));
		return faces;

		void Add(double a, double b, double c, params (double T, double D, double Z)[] corners)
		{
			var face = new BuildingFace { House = wall.House, Kind = BuildingSurfaceKind.Other, NX = a, NY = b, NZ = c };
			foreach (var (t, d, z) in corners) face.Corners.AddRange([x + t * ux + d * nx, y + t * uy + d * ny, z]);
			face.Triangles.AddRange([0, 1, 2, 0, 2, 3]);
			faces.Add(face);
		}
	}
}
