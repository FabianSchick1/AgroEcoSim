using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>
/// Triangles over a height grid of 2^n + 1 points a side, large where it is flat: right-angled triangles that are halved
/// until they follow the heights within a given error.
/// </summary>
/// <remarks>Neighbours always share whole edges, because the error of a point is at least that of every finer point below it.</remarks>
sealed class TerrainMesh
{
	readonly int Size;
	readonly float[] Heights;
	readonly float[] Errors;

	public TerrainMesh(int size, float[] heights)
	{
		Size = size;
		Heights = heights;
		Errors = new float[heights.Length];
		var tile = size - 1;
		var triangles = 2 * tile * tile - 2;
		var parents = triangles - tile * tile;
		for (int i = triangles - 1; i >= 0; --i)
		{
			//the path from the root triangles is in the bits of the number
			var id = i + 2;
			int ax = 0, ay = 0, bx = 0, by = 0, cx = 0, cy = 0;
			if ((id & 1) != 0) bx = by = cx = tile;
			else ax = ay = cy = tile;
			while ((id >>= 1) > 1)
			{
				int x = ax + bx >> 1, y = ay + by >> 1;
				if ((id & 1) != 0) { (bx, by) = (ax, ay); (ax, ay) = (cx, cy); }
				else { (ax, ay) = (bx, by); (bx, by) = (cx, cy); }
				(cx, cy) = (x, y);
			}
			int mx = ax + bx >> 1, my = ay + by >> 1;
			int rx = mx + my - ay, ry = my + ax - mx;
			var middle = my * size + mx;
			var error = Math.Max(Errors[middle], Math.Abs((heights[ay * size + ax] + heights[by * size + bx]) / 2 - heights[middle]));
			if (i < parents)
				error = Math.Max(error, Math.Max(Errors[(ay + ry >> 1) * size + (ax + rx >> 1)], Errors[(by + ry >> 1) * size + (bx + rx >> 1)]));
			Errors[middle] = error;
		}
	}

	/// <summary>Grid points of the triangles, three each. Legs are at most <paramref name="longest"/> steps long.</summary>
	public List<int> Triangles(float error, int longest)
	{
		var result = new List<int>();
		var tile = Size - 1;
		Split(0, 0, tile, tile, tile, 0);
		Split(tile, tile, 0, 0, 0, tile);
		return result;

		void Split(int ax, int ay, int bx, int by, int cx, int cy)
		{
			int mx = ax + bx >> 1, my = ay + by >> 1;
			var leg = Math.Abs(ax - cx) + Math.Abs(ay - cy);
			if (leg > 1 && (leg > longest || Errors[my * Size + mx] > error))
			{
				Split(cx, cy, ax, ay, mx, my);
				Split(bx, by, cx, cy, mx, my);
			}
			else result.AddRange([ay * Size + ax, by * Size + bx, cy * Size + cx]);
		}
	}
}
