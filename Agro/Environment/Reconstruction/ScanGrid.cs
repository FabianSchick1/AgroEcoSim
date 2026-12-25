using System;
using System.Threading.Tasks;

namespace Agro;

/// <summary>Square cells over the area of a scan, in the coordinates of its <see cref="ThinnedCloud"/>.</summary>
public readonly record struct ScanGrid(int Width, int Height, float Cell)
{
	public int Count => Width * Height;

	public static ScanGrid Over(ScanArea area, ThinnedCloud cloud, float cell) =>
		new((int)Math.Ceiling((area.Extent[2] - cloud.Origin[0]) / cell), (int)Math.Ceiling((area.Extent[3] - cloud.Origin[1]) / cell), cell);

	public int Column(float x) => Math.Clamp((int)(x / Cell), 0, Width - 1);
	public int Row(float y) => Math.Clamp((int)(y / Cell), 0, Height - 1);
	public int At(float x, float y) => Row(y) * Width + Column(x);
	public bool Contains(float x, float y) => x >= 0 && y >= 0 && x < Width * Cell && y < Height * Cell;
	public (float X, float Y) Middle(int cell) => ((cell % Width + 0.5f) * Cell, (cell / Width + 0.5f) * Cell);

	/// <summary>The points of each cell: those of cell c are <c>Order[First[c]..First[c + 1]]</c>, in the cloud's own order.</summary>
	public (int[] First, int[] Order) Sort(float[] x, float[] y, Predicate<int>? keep = null)
	{
		var first = new int[Count + 1];
		var cells = new int[x.Length];
		for (int i = 0; i < x.Length; ++i)
		{
			cells[i] = keep == null || keep(i) ? At(x[i], y[i]) : -1;
			if (cells[i] >= 0) ++first[cells[i] + 1];
		}
		for (int c = 0; c < Count; ++c) first[c + 1] += first[c];
		var next = first.AsSpan(0, Count).ToArray();
		var order = new int[first[Count]];
		for (int i = 0; i < x.Length; ++i)
			if (cells[i] >= 0) order[next[cells[i]]++] = i;
		return (first, order);
	}

	/// <summary>Distance of every cell to the nearest marked one, metres, and optionally which one that is.</summary>
	/// <remarks>Two sweeps over the grid. At most 8 % too long, which is enough for all uses here.</remarks>
	public float[] Distance(Predicate<int> marked, int[]? nearest = null)
	{
		var distance = new float[Count];
		for (int i = 0; i < distance.Length; ++i)
		{
			distance[i] = marked(i) ? 0 : float.PositiveInfinity;
			if (nearest != null) nearest[i] = distance[i] == 0 ? i : -1;
		}
		var width = Width;
		float straight = Cell, diagonal = Cell * MathF.Sqrt(2);
		void Take(int to, int from, float step)
		{
			if (!(distance[from] + step < distance[to])) return;
			distance[to] = distance[from] + step;
			if (nearest != null) nearest[to] = nearest[from];
		}
		for (int row = 0; row < Height; ++row)
			for (int column = 0; column < width; ++column)
			{
				var i = row * width + column;
				if (column > 0) Take(i, i - 1, straight);
				if (row == 0) continue;
				Take(i, i - width, straight);
				if (column > 0) Take(i, i - width - 1, diagonal);
				if (column < width - 1) Take(i, i - width + 1, diagonal);
			}
		for (int row = Height - 1; row >= 0; --row)
			for (int column = width - 1; column >= 0; --column)
			{
				var i = row * width + column;
				if (column < width - 1) Take(i, i + 1, straight);
				if (row == Height - 1) continue;
				Take(i, i + width, straight);
				if (column < width - 1) Take(i, i + width + 1, diagonal);
				if (column > 0) Take(i, i + width - 1, diagonal);
			}
		return distance;
	}

	/// <summary>Fills the cells without a value (NaN) smoothly from those around them.</summary>
	public void Fill(float[] values) => Fill(values, Width, Height);

	static void Fill(float[] values, int width, int height)
	{
		if (Array.FindIndex(values, float.IsNaN) < 0) return;
		int w = (width + 1) / 2, h = (height + 1) / 2;
		var coarse = new float[w * h];
		var known = false;
		for (int row = 0; row < h; ++row)
			for (int column = 0; column < w; ++column)
			{
				var sum = 0f;
				var count = 0;
				for (int dy = 0; dy < 2; ++dy)
					for (int dx = 0; dx < 2; ++dx)
					{
						int x = 2 * column + dx, y = 2 * row + dy;
						if (x >= width || y >= height || float.IsNaN(values[y * width + x])) continue;
						sum += values[y * width + x];
						++count;
					}
				coarse[row * w + column] = count > 0 ? sum / count : float.NaN;
				known |= count > 0;
			}
		if (!known) return;
		if (width > 1 || height > 1) Fill(coarse, w, h);
		for (int y = 0; y < height; ++y)
			for (int x = 0; x < width; ++x)
			{
				if (!float.IsNaN(values[y * width + x])) continue;
				float cx = Math.Clamp((x - 0.5f) / 2, 0, w - 1), cy = Math.Clamp((y - 0.5f) / 2, 0, h - 1);
				int x0 = (int)cx, y0 = (int)cy, x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
				float fx = cx - x0, fy = cy - y0;
				values[y * width + x] = (1 - fy) * ((1 - fx) * coarse[y0 * w + x0] + fx * coarse[y0 * w + x1])
					+ fy * ((1 - fx) * coarse[y1 * w + x0] + fx * coarse[y1 * w + x1]);
			}
	}
}
