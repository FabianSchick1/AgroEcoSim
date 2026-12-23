using System;
using System.Threading.Tasks;

namespace Agro;

/// <summary>
/// Nearest-neighbour search among oriented surface points: the closest point whose surface faces roughly the same way.
/// </summary>
/// <remarks>Asking for the direction inside the search matters. The nearest point of a wall's foot is usually on the
/// ground, and a wall's two sides are closer to each other than either is to its counterpart in another dataset.</remarks>
sealed class KdTree
{
	const int LeafSize = 12, ParallelSize = 1 << 15;

	readonly float[] Points, Normals;
	readonly float[] Split;
	readonly byte[] Axis;
	readonly int Count;

	public KdTree(float[] points, float[] normals)
	{
		Count = points.Length / 3;
		var order = new int[Count];
		for (int i = 0; i < Count; ++i) order[i] = i;
		var leaves = 1;
		while (leaves * LeafSize < Count) leaves <<= 1;
		Split = new float[leaves];
		Axis = new byte[leaves];
		Build(points, order, 1, 0, Count);
		Points = new float[points.Length];
		Normals = new float[normals.Length];
		for (int i = 0; i < Count; ++i)
			for (int k = 0; k < 3; ++k)
			{
				Points[3 * i + k] = points[3 * order[i] + k];
				Normals[3 * i + k] = normals[3 * order[i] + k];
			}
	}

	/// <summary>Node n has the children 2n and 2n+1; those from <c>Split.Length</c> on are leaves.</summary>
	void Build(float[] points, int[] order, int node, int first, int end)
	{
		if (node >= Split.Length) return;
		Span<float> min = [float.MaxValue, float.MaxValue, float.MaxValue], max = [float.MinValue, float.MinValue, float.MinValue];
		for (int i = first; i < end; ++i)
			for (int k = 0; k < 3; ++k)
			{
				var value = points[3 * order[i] + k];
				if (value < min[k]) min[k] = value;
				if (value > max[k]) max[k] = value;
			}
		var axis = 0;
		for (int k = 1; k < 3; ++k)
			if (max[k] - min[k] > max[axis] - min[axis]) axis = k;
		var middle = (first + end) / 2;
		if (end - first > 1) Select(points, order, axis, first, end - 1, middle);
		Axis[node] = (byte)axis;
		Split[node] = middle < end ? points[3 * order[middle] + axis] : 0f;
		if (end - first > ParallelSize)
			Parallel.Invoke(() => Build(points, order, 2 * node, first, middle), () => Build(points, order, 2 * node + 1, middle, end));
		else
		{
			Build(points, order, 2 * node, first, middle);
			Build(points, order, 2 * node + 1, middle, end);
		}
	}

	static void Select(float[] points, int[] order, int axis, int low, int high, int wanted)
	{
		while (low < high)
		{
			var pivot = points[3 * order[(low + high) >> 1] + axis];
			int i = low, j = high;
			while (i <= j)
			{
				while (points[3 * order[i] + axis] < pivot) ++i;
				while (points[3 * order[j] + axis] > pivot) --j;
				if (i > j) break;
				(order[i], order[j]) = (order[j], order[i]);
				++i;
				--j;
			}
			if (wanted <= j) high = j;
			else if (wanted >= i) low = i;
			else return;
		}
	}

	/// <summary>
	/// The closest point within <paramref name="radius"/> whose normal agrees with the given one, or false.
	/// </summary>
	public bool Nearest(float x, float y, float z, float nx, float ny, float nz, float agreement, float radius,
		out float px, out float py, out float pz)
	{
		var best = radius * radius;
		var found = -1;
		Span<(int Node, int First, int End, float Distance)> stack = stackalloc (int, int, int, float)[64];
		var top = 0;
		stack[top++] = (1, 0, Count, 0f);
		while (top > 0)
		{
			var (node, first, end, distance) = stack[--top];
			if (distance >= best) continue;
			while (node < Split.Length)
			{
				var axis = Axis[node];
				var offset = (axis == 0 ? x : axis == 1 ? y : z) - Split[node];
				var middle = (first + end) / 2;
				var far = Math.Max(distance, offset * offset);
				if (offset < 0)
				{
					if (far < best) stack[top++] = (2 * node + 1, middle, end, far);
					node = 2 * node;
					end = middle;
				}
				else
				{
					if (far < best) stack[top++] = (2 * node, first, middle, far);
					node = 2 * node + 1;
					first = middle;
				}
			}
			for (int i = 3 * first; i < 3 * end; i += 3)
			{
				float dx = Points[i] - x, dy = Points[i + 1] - y, dz = Points[i + 2] - z;
				var d = dx * dx + dy * dy + dz * dz;
				if (d < best && Normals[i] * nx + Normals[i + 1] * ny + Normals[i + 2] * nz > agreement)
				{
					best = d;
					found = i;
				}
			}
		}
		if (found < 0) { px = py = pz = 0f; return false; }
		(px, py, pz) = (Points[found], Points[found + 1], Points[found + 2]);
		return true;
	}
}
