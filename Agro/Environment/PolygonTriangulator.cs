using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>
/// Triangulates one planar polygon with holes, given in three dimensions.
/// </summary>
/// <remarks>
/// <para>
/// The polygons of a building model are not the convex faces an OBJ export produces: a wall
/// follows the roof line, a flat roof is the building's whole footprint with its light wells cut
/// out. Of the 9,209 surfaces in Vienna tile 105080, some 4,300 have more than four corners, many
/// are concave and 131 carry holes. <see cref="MeshObstacle.Triangulate"/> fans from the first
/// vertex, which is only correct for a convex polygon and paints over every notch and courtyard
/// of anything else.
/// </para>
/// <para>
/// The method is ear clipping in the polygon's own plane. Holes are first joined to the outer
/// ring by a bridge from their right-most vertex (Eberly, "Triangulation by Ear Clipping"), which
/// turns the polygon into one simple ring with the bridge traversed in both directions. Ear
/// clipping is quadratic in the corner count, which is the right trade here: the largest ring in
/// the tile has a few hundred corners and the median has four.
/// </para>
/// <para>
/// The instance owns its scratch buffers and is not thread safe. Reuse one per thread.
/// </para>
/// </remarks>
public sealed class PolygonTriangulator
{
	//2D coordinates of every input vertex, outer ring first, then each hole.
	readonly List<double> U = [];
	readonly List<double> V = [];
	//The ring being clipped, as indices into U/V. Bridged holes make indices repeat.
	readonly List<int> Ring = [];
	readonly List<int> HoleOrder = [];
	readonly List<(int First, int Count)> Holes = [];

	/// <summary>Ears that had to be forced because no valid ear was left. Zero for sound input;
	/// anything else means a self-intersecting or numerically degenerate polygon.</summary>
	public int ForcedEars { get; private set; }

	/// <summary>
	/// Appends the triangles of one polygon to <paramref name="triangles"/>.
	/// </summary>
	/// <param name="points">Flat xyz of every vertex: the outer ring, then each hole. Rings are
	/// open - the closing repeat of the first vertex must already be gone.</param>
	/// <param name="outerCount">Number of vertices in the outer ring.</param>
	/// <param name="holeCounts">Vertex count of each hole, in the order they follow the outer
	/// ring in <paramref name="points"/>. May be empty.</param>
	/// <param name="triangles">Receives indices into <paramref name="points"/> (vertex, not
	/// component, indices), three per triangle, wound like the outer ring.</param>
	/// <returns>False when the polygon is degenerate and contributed nothing.</returns>
	public bool Triangulate(ReadOnlySpan<double> points, int outerCount, ReadOnlySpan<int> holeCounts, List<int> triangles)
	{
		if (outerCount < 3) return false;

		//Newell's normal of the outer ring, relative to its first vertex: the coordinates are
		//hundreds of kilometres from the projection's origin and the products would otherwise
		//lose the millimetres the area is made of.
		double ox = points[0], oy = points[1], oz = points[2];
		double nx = 0, ny = 0, nz = 0;
		for (int i = 0, j = outerCount - 1; i < outerCount; j = i++)
		{
			double ax = points[3 * j] - ox, ay = points[3 * j + 1] - oy, az = points[3 * j + 2] - oz;
			double bx = points[3 * i] - ox, by = points[3 * i + 1] - oy, bz = points[3 * i + 2] - oz;
			nx += (ay - by) * (az + bz);
			ny += (az - bz) * (ax + bx);
			nz += (ax - bx) * (ay + by);
		}
		var length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
		//Twice the area. A sliver below a square millimetre is not a surface.
		if (!(length > 2e-6)) return false;

		//Project by dropping the dominant axis, with the two kept axes ordered so the projection
		//preserves the ring's sense of rotation. The outer ring is then counter-clockwise in the
		//plane by construction, and a counter-clockwise triangle there is wound like the source.
		int a, b;
		double ax0 = Math.Abs(nx), ay0 = Math.Abs(ny), az0 = Math.Abs(nz);
		if (ax0 >= ay0 && ax0 >= az0) { a = nx > 0 ? 1 : 2; b = nx > 0 ? 2 : 1; }
		else if (ay0 >= az0) { a = ny > 0 ? 2 : 0; b = ny > 0 ? 0 : 2; }
		else { a = nz > 0 ? 0 : 1; b = nz > 0 ? 1 : 0; }

		var total = points.Length / 3;
		U.Clear(); V.Clear();
		for (int i = 0; i < total; ++i)
		{
			U.Add(points[3 * i + a] - (a == 0 ? ox : a == 1 ? oy : oz));
			V.Add(points[3 * i + b] - (b == 0 ? ox : b == 1 ? oy : oz));
		}

		Ring.Clear();
		for (int i = 0; i < outerCount; ++i) Ring.Add(i);

		if (holeCounts.Length > 0)
		{
			Holes.Clear();
			var first = outerCount;
			for (int h = 0; h < holeCounts.Length; ++h)
			{
				if (holeCounts[h] >= 3) Holes.Add((first, holeCounts[h]));
				first += holeCounts[h];
			}
			//Right-most hole first: its bridge then cannot cross a hole that is still unjoined.
			HoleOrder.Clear();
			for (int h = 0; h < Holes.Count; ++h) HoleOrder.Add(h);
			HoleOrder.Sort((p, q) => MaxU(Holes[q]).CompareTo(MaxU(Holes[p])));
			foreach (var h in HoleOrder) Bridge(Holes[h]);
		}

		Clip(triangles);
		return true;
	}

	double MaxU((int First, int Count) hole)
	{
		var max = double.NegativeInfinity;
		for (int i = 0; i < hole.Count; ++i) max = Math.Max(max, U[hole.First + i]);
		return max;
	}

	double SignedArea2((int First, int Count) ring)
	{
		double sum = 0;
		for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
			sum += U[ring.First + j] * V[ring.First + i] - U[ring.First + i] * V[ring.First + j];
		return sum;
	}

	/// <summary>Splices a hole into <see cref="Ring"/> through a bridge to a visible vertex.</summary>
	void Bridge((int First, int Count) hole)
	{
		//The hole's right-most vertex. Nothing of the hole lies to its right, so a ray towards +u
		//meets the outer ring first.
		var m = 0;
		for (int i = 1; i < hole.Count; ++i)
			if (U[hole.First + i] > U[hole.First + m]) m = i;
		double mu = U[hole.First + m], mv = V[hole.First + m];

		//Nearest crossing of that ray with an edge of the ring.
		var bestU = double.PositiveInfinity;
		var bestAt = -1; //position in Ring of the candidate vertex
		var count = Ring.Count;
		for (int i = 0, j = count - 1; i < count; j = i++)
		{
			double ju = U[Ring[j]], jv = V[Ring[j]], iu = U[Ring[i]], iv = V[Ring[i]];
			//Only edges that pass the ray going up in v: the ring is counter-clockwise, so its
			//interior lies to the left of every edge, and an edge to the right of the hole faces
			//it exactly when it runs upwards.
			if (!(jv <= mv && iv >= mv) || jv == iv) continue;
			var u = ju + (mv - jv) / (iv - jv) * (iu - ju);
			if (u < mu || u >= bestU) continue;
			bestU = u;
			//The end of the edge further along the ray is the one that can be seen past.
			bestAt = ju > iu ? j : i;
		}
		if (bestAt < 0)
		{
			//No edge to the right: the hole is not inside the ring. Leave it out rather than
			//bridge to something arbitrary and tear the surface.
			return;
		}

		//The candidate may be hidden by a reflex vertex inside the triangle (hole vertex, crossing,
		//candidate). Of those, the one closest in direction to the ray is visible.
		double pu = U[Ring[bestAt]], pv = V[Ring[bestAt]];
		if (pu != bestU || pv != mv)
		{
			var bestTan = double.PositiveInfinity;
			var bestDist = double.PositiveInfinity;
			var chosen = bestAt;
			for (int i = 0; i < count; ++i)
			{
				double u = U[Ring[i]], v = V[Ring[i]];
				if (u < mu || (u == pu && v == pv)) continue;
				if (!InTriangle(mu, mv, bestU, mv, pu, pv, u, v, mv < pv)) continue;
				var prev = Ring[(i + count - 1) % count];
				var next = Ring[(i + 1) % count];
				if (Cross(U[prev], V[prev], u, v, U[next], V[next]) >= 0) continue; //convex, cannot hide
				var tan = Math.Abs(v - mv) / (u - mu);
				var dist = (u - mu) * (u - mu) + (v - mv) * (v - mv);
				if (tan < bestTan || (tan == bestTan && dist < bestDist))
				{
					bestTan = tan;
					bestDist = dist;
					chosen = i;
				}
			}
			bestAt = chosen;
		}

		//A hole must run against the outer ring. Walk it in whichever direction is clockwise.
		var clockwise = SignedArea2(hole) < 0;
		var insert = new int[hole.Count + 2];
		for (int i = 0; i <= hole.Count; ++i)
		{
			var step = clockwise ? i : hole.Count - i;
			insert[i] = hole.First + ((m + step) % hole.Count + hole.Count) % hole.Count;
		}
		insert[hole.Count + 1] = Ring[bestAt];
		Ring.InsertRange(bestAt + 1, insert);
	}

	static bool InTriangle(double au, double av, double bu, double bv, double cu, double cv, double pu, double pv, bool ccw)
	{
		var d1 = Cross(au, av, bu, bv, pu, pv);
		var d2 = Cross(bu, bv, cu, cv, pu, pv);
		var d3 = Cross(cu, cv, au, av, pu, pv);
		return ccw ? d1 >= 0 && d2 >= 0 && d3 >= 0 : d1 <= 0 && d2 <= 0 && d3 <= 0;
	}

	/// <summary>Twice the signed area of the triangle a, b, c; positive when counter-clockwise.</summary>
	static double Cross(double au, double av, double bu, double bv, double cu, double cv)
		=> (bu - au) * (cv - av) - (bv - av) * (cu - au);

	void Clip(List<int> triangles)
	{
		ForcedEars = 0;
		var ring = Ring;
		//Relative to the polygon's extent, so the test means the same for a dormer and a hall.
		double minU = double.PositiveInfinity, maxU = double.NegativeInfinity, minV = minU, maxV = maxU;
		foreach (var i in ring)
		{
			minU = Math.Min(minU, U[i]); maxU = Math.Max(maxU, U[i]);
			minV = Math.Min(minV, V[i]); maxV = Math.Max(maxV, V[i]);
		}
		var extent = Math.Max(maxU - minU, maxV - minV);
		var epsilon = extent * extent * 1e-12;

		var at = 0;
		var sinceEar = 0;
		while (ring.Count > 3)
		{
			var count = ring.Count;
			var prev = ring[(at + count - 1) % count];
			var cur = ring[at % count];
			var next = ring[(at + 1) % count];

			//A corner on a straight edge is NOT clipped here, although it would be the easy thing
			//to do: the neighbouring surface has that vertex too, and a triangle spanning past it
			//leaves a T-junction along the shared edge. Left alone, it ends up as the corner of
			//two proper triangles.
			var area = Cross(U[prev], V[prev], U[cur], V[cur], U[next], V[next]);
			if (area > epsilon && IsEar(prev, cur, next))
			{
				triangles.Add(prev);
				triangles.Add(cur);
				triangles.Add(next);
				ring.RemoveAt(at % count);
				if (at >= ring.Count) at = 0;
				sinceEar = 0;
				continue;
			}

			++at;
			if (at >= count) at = 0;
			if (++sinceEar <= count) continue;

			//A whole turn without an ear. Two things look like that and only one is a fault.
			sinceEar = 0;
			at = 0;

			//What is left may simply have no area: a run of collinear corners, or the zero-width
			//spike a bridge leaves once its hole is consumed. Dropping such a corner loses
			//nothing, so it is not counted against the polygon.
			var flat = -1;
			for (int i = 0; i < count && flat < 0; ++i)
			{
				var p = ring[(i + count - 1) % count];
				var n = ring[(i + 1) % count];
				if (Math.Abs(Cross(U[p], V[p], U[ring[i]], V[ring[i]], U[n], V[n])) <= epsilon) flat = i;
			}
			if (flat >= 0)
			{
				ring.RemoveAt(flat);
				continue;
			}

			//Otherwise the polygon is not simple, or precision ate the margin. Clip the most
			//convex corner regardless, so the surface stays covered and the loop ends; the
			//caller can see it happened.
			var best = 0;
			var bestArea = double.NegativeInfinity;
			for (int i = 0; i < count; ++i)
			{
				var p = ring[(i + count - 1) % count];
				var n = ring[(i + 1) % count];
				var candidate = Cross(U[p], V[p], U[ring[i]], V[ring[i]], U[n], V[n]);
				if (candidate > bestArea) { bestArea = candidate; best = i; }
			}
			if (bestArea > epsilon)
			{
				triangles.Add(ring[(best + count - 1) % count]);
				triangles.Add(ring[best]);
				triangles.Add(ring[(best + 1) % count]);
			}
			ring.RemoveAt(best);
			++ForcedEars;
		}

		if (ring.Count == 3)
		{
			var area = Cross(U[ring[0]], V[ring[0]], U[ring[1]], V[ring[1]], U[ring[2]], V[ring[2]]);
			if (Math.Abs(area) > epsilon)
			{
				triangles.Add(ring[0]);
				triangles.Add(ring[1]);
				triangles.Add(ring[2]);
			}
		}
	}

	/// <summary>Whether no other corner of the ring lies inside the candidate ear.</summary>
	bool IsEar(int prev, int cur, int next)
	{
		double au = U[prev], av = V[prev], bu = U[cur], bv = V[cur], cu = U[next], cv = V[next];
		var ring = Ring;
		for (int i = 0; i < ring.Count; ++i)
		{
			var p = ring[i];
			if (p == prev || p == cur || p == next) continue;
			double u = U[p], v = V[p];
			//A bridge visits its two end vertices twice, under the same index or - for vertices
			//the source repeats - under another one at the same place. Neither is "inside".
			if ((u == au && v == av) || (u == bu && v == bv) || (u == cu && v == cv)) continue;
			if (Cross(au, av, bu, bv, u, v) >= 0 && Cross(bu, bv, cu, cv, u, v) >= 0 && Cross(cu, cv, au, av, u, v) >= 0)
				return false;
		}
		return true;
	}
}
