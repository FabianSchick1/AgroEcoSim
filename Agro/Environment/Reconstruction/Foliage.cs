using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>Tells the crowns of trees from roofs by their shape.</summary>
/// <remarks>
/// A laser sees into a crown and scatters. Photogrammetry closes it to a lump that is as smooth as a roof, element by
/// element. But no part of a lump is flat over a few metres, there are no walls below its edge, and it does not go on as a
/// roof.
/// </remarks>
static class Foliage
{
	const float Lowest = 1.5f;
	/// <summary>The largest flat piece on a crown: 12 cm of a sphere of 8 m radius are 6 square metres.</summary>
	const double LargestFlat = 12;
	/// <summary>Half the side of the square that is looked at around every place, in cells of the ground.</summary>
	const int Window = 5;
	const float MaxFlatShare = 0.35f;
	const double SmallestArea = 4;
	/// <summary>
	/// Mean of how far the surface looks up. A half sphere seen from above has 0.67; the crowns of a real tile lie between
	/// 0.59 and 0.77, its cluttered roofs mostly above 0.78.
	/// </summary>
	const double MaxUpward = 0.775;
	/// <summary>Flat pieces up to this size inside a crown belong to it, square metres.</summary>
	const double LargestInside = 60;

	/// <summary>Marks the elements that belong to crowns, and takes them out of the planes.</summary>
	public static bool[] Mark(SurfaceElements elements, List<ScanPlane> planes, int[] owner, GroundSurface ground, CityShape? city)
	{
		var result = new bool[elements.Count];
		if (elements.Vegetation is { } known) known.CopyTo(result, 0);
		else Find(elements, planes, owner, ground, city, result);

		//what is left of a plane that a crown had a part of is not one
		var share = new int[planes.Count];
		for (int i = 0; i < owner.Length; ++i) if (owner[i] >= 0 && result[i]) ++share[owner[i]];
		var kept = new int[planes.Count];
		var next = 0;
		for (int p = 0; p < planes.Count; ++p)
		{
			if (2 * share[p] > planes[p].Elements.Count) { kept[p] = -1; continue; }
			kept[p] = next;
			planes[next++] = planes[p];
		}
		planes.RemoveRange(next, planes.Count - next);
		for (int i = 0; i < owner.Length; ++i) if (owner[i] >= 0) owner[i] = kept[owner[i]];
		return result;
	}

	static void Find(SurfaceElements elements, List<ScanPlane> planes, int[] owner, GroundSurface ground, CityShape? city, bool[] result)
	{
		var grid = ground.Grid;
		var top = new int[grid.Count];
		var wall = new float[grid.Count];
		Array.Fill(top, -1);
		Array.Fill(wall, float.MinValue);
		for (int i = 0; i < elements.Count; ++i)
		{
			var c = grid.At(elements.X[i], elements.Y[i]);
			if (elements.Z[i] - ground.Level[c] < Lowest) continue;
			if (top[c] < 0 || elements.Z[i] > elements.Z[top[c]]) top[c] = i;
			if (owner[i] >= 0 && planes[owner[i]] is { IsWall: true, Area: >= LargestFlat }) wall[c] = Math.Max(wall[c], elements.Z[i]);
		}
		var height = new float[grid.Count];
		var flat = new bool[grid.Count];
		for (int c = 0; c < top.Length; ++c)
		{
			height[c] = top[c] < 0 ? float.NaN : elements.Z[top[c]];
			flat[c] = top[c] >= 0 && owner[top[c]] >= 0 && planes[owner[top[c]]].Area >= LargestFlat;
		}
		var lumpy = new bool[grid.Count];
		Work.For(0, grid.Height, row =>
		{
			for (int column = 0; column < grid.Width; ++column)
			{
				var c = row * grid.Width + column;
				//the top of a wall is as uneven when only its front was seen
				if (top[c] < 0 || flat[c] || wall[c] > height[c] - 1) continue;
				int all = 0, even = 0;
				for (int y = Math.Max(0, row - Window); y <= Math.Min(grid.Height - 1, row + Window); ++y)
					for (int x = Math.Max(0, column - Window); x <= Math.Min(grid.Width - 1, column + Window); ++x)
					{
						var other = y * grid.Width + x;
						//the roof beside a crown says nothing about it; comparing with NaN is false
						if (!(Math.Abs(height[other] - height[c]) < 3)) continue;
						++all;
						if (flat[other]) ++even;
					}
				lumpy[c] = even < MaxFlatShare * all;
			}
		});

		var crown = new bool[grid.Count];
		var seen = new bool[grid.Count];
		var stack = new Stack<int>();
		var region = new List<int>();
		for (int start = 0; start < lumpy.Length; ++start)
		{
			if (!lumpy[start] || seen[start]) continue;
			region.Clear();
			seen[start] = true;
			stack.Push(start);
			int edge = 0, roof = 0, walled = 0, built = 0;
			var upward = 0.0;
			while (stack.TryPop(out var c))
			{
				region.Add(c);
				upward += Math.Abs(elements.NormalZ[top[c]]);
				if (city != null && city.House[c] >= 0) ++built;
				int column = c % grid.Width, row = c / grid.Width;
				for (int k = 0; k < 4; ++k)
				{
					int x = column + (k == 0 ? 1 : k == 1 ? -1 : 0), y = row + (k == 2 ? 1 : k == 3 ? -1 : 0);
					if (x < 0 || y < 0 || x >= grid.Width || y >= grid.Height) continue;
					var next = y * grid.Width + x;
					if (lumpy[next] && Math.Abs(height[next] - height[c]) < 3)
					{
						if (seen[next]) continue;
						seen[next] = true;
						stack.Push(next);
						continue;
					}
					++edge;
					if (wall[next] > height[c] - 1) ++walled;
					else if (Math.Abs(height[next] - height[c]) < 1.5f) ++roof;
				}
			}
			//a crown is a closed patch; roofs seen at a grazing angle are full of holes, and the tops of walls are strips
			if (region.Count * grid.Cell * grid.Cell < SmallestArea || edge > region.Count || 5 * roof > 2 * edge || 3 * walled > edge || 2 * built > region.Count
				|| !(upward < MaxUpward * region.Count)) continue;
			foreach (var c in region) crown[c] = true;
		}

		//photogrammetry leaves flat spots of a few metres on large crowns
		var inside = new bool[planes.Count];
		var edges = new (int All, int Crown, int Walled)[planes.Count];
		for (int round = 0, joined = 1; round < 4 && joined > 0; ++round)
		{
			Array.Clear(edges);
			joined = 0;
			for (int row = 1; row < grid.Height - 1; ++row)
				for (int column = 1; column < grid.Width - 1; ++column)
				{
					var c = row * grid.Width + column;
					if (!flat[c] || crown[c]) continue;
					var plane = owner[top[c]];
					ref var edge = ref edges[plane];
					var onEdge = false;
					for (int k = 0; k < 4; ++k)
					{
						var next = c + (k == 0 ? 1 : k == 1 ? -1 : k == 2 ? grid.Width : -grid.Width);
						if (flat[next] && owner[top[next]] == plane) continue;
						onEdge = true;
						++edge.All;
						if (crown[next]) ++edge.Crown;
					}
					if (onEdge && wall[c] > height[c] - 1) ++edge.Walled;
				}
			for (int p = 0; p < inside.Length; ++p)
				if (!inside[p] && planes[p].Area < LargestInside && 5 * edges[p].Crown > 3 * edges[p].All && 5 * edges[p].Walled < edges[p].All) { inside[p] = true; ++joined; }
			for (int c = 0; c < crown.Length; ++c) if (flat[c] && inside[owner[top[c]]]) crown[c] = true;
		}
		//and steep ones on their sides, which are not walls when nothing but the crown stands on them
		for (int p = 0; p < inside.Length; ++p)
		{
			if (!planes[p].IsWall || planes[p].Area < LargestFlat || planes[p].Area >= LargestInside) continue;
			var below = 0;
			foreach (var e in planes[p].Elements)
			{
				var c = grid.At(elements.X[e], elements.Y[e]);
				int column = c % grid.Width, row = c / grid.Width;
				bool leaves = false, roof = false;
				for (int y = Math.Max(0, row - 1); y <= Math.Min(grid.Height - 1, row + 1); ++y)
					for (int x = Math.Max(0, column - 1); x <= Math.Min(grid.Width - 1, column + 1); ++x)
					{
						var other = y * grid.Width + x;
						leaves |= crown[other];
						roof |= flat[other] && !crown[other] && !planes[owner[top[other]]].IsWall;
					}
				if (leaves && !roof) ++below;
			}
			inside[p] = 3 * below > 2 * planes[p].Elements.Count;
		}

		for (int c = 0; c < crown.Length; ++c)
		{
			if (!crown[c]) continue;
			var (x, y) = grid.Middle(c);
			//its skirt reaches a little further
			int x0 = Math.Max(0, (int)((x - 0.75f) / SurfaceElements.Cell)), x1 = Math.Min(elements.Grid.Width - 1, (int)((x + 0.75f) / SurfaceElements.Cell));
			int y0 = Math.Max(0, (int)((y - 0.75f) / SurfaceElements.Cell)), y1 = Math.Min(elements.Grid.Height - 1, (int)((y + 0.75f) / SurfaceElements.Cell));
			for (int ey = y0; ey <= y1; ++ey)
				for (int ex = x0; ex <= x1; ++ex)
				{
					var column = ey * elements.Grid.Width + ex;
					for (int i = elements.ColumnFirst[column]; i < elements.ColumnFirst[column + 1]; ++i)
						if (elements.Z[i] < height[c] + 1.5f && (owner[i] < 0 || planes[owner[i]].Area < LargestFlat || inside[owner[i]])) result[i] = true;
				}
		}
	}
}
