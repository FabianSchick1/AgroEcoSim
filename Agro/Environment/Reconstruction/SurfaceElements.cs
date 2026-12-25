using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Agro;

/// <summary>Number, sum and products of points: enough to fit a plane to them, and to join two sets without the points.</summary>
public struct PointMoments
{
	public double N, X, Y, Z, XX, XY, XZ, YY, YZ, ZZ;

	public void Add(double x, double y, double z)
	{
		++N;
		X += x; Y += y; Z += z;
		XX += x * x; XY += x * y; XZ += x * z; YY += y * y; YZ += y * z; ZZ += z * z;
	}

	public void Add(in PointMoments other)
	{
		N += other.N;
		X += other.X; Y += other.Y; Z += other.Z;
		XX += other.XX; XY += other.XY; XZ += other.XZ; YY += other.YY; YZ += other.YZ; ZZ += other.ZZ;
	}

	/// <summary>The same points seen from another origin.</summary>
	public readonly PointMoments Moved(double x, double y, double z)
	{
		var m = this;
		m.X += N * x; m.Y += N * y; m.Z += N * z;
		m.XX += 2 * x * X + N * x * x; m.YY += 2 * y * Y + N * y * y; m.ZZ += 2 * z * Z + N * z * z;
		m.XY += x * Y + y * X + N * x * y; m.XZ += x * Z + z * X + N * x * z; m.YZ += y * Z + z * Y + N * y * z;
		return m;
	}

	/// <summary>
	/// The plane through the points: its normal, the variance across it, and the two along it, smallest first.
	/// </summary>
	public readonly (double X, double Y, double Z) Normal(out double across, out double narrow, out double wide)
	{
		double mx = X / N, my = Y / N, mz = Z / N;
		Span<double> a = [XX / N - mx * mx, XY / N - mx * my, XZ / N - mx * mz, YY / N - my * my, YZ / N - my * mz, ZZ / N - mz * mz];
		//Jacobi rotations: a few sweeps are exact for a 3 x 3 matrix, and nothing in them can fail
		Span<double> v = [1, 0, 0, 0, 1, 0, 0, 0, 1];
		double xx = a[0], xy = a[1], xz = a[2], yy = a[3], yz = a[4], zz = a[5];
		for (int sweep = 0; sweep < 8 && Math.Abs(xy) + Math.Abs(xz) + Math.Abs(yz) > 1e-14 * (xx + yy + zz); ++sweep)
		{
			Rotate(ref xx, ref yy, ref xy, ref xz, ref yz, v, 0, 1);
			Rotate(ref xx, ref zz, ref xz, ref xy, ref yz, v, 0, 2);
			Rotate(ref yy, ref zz, ref yz, ref xy, ref xz, v, 1, 2);
		}
		var least = xx <= yy && xx <= zz ? 0 : yy <= zz ? 1 : 2;
		var (p, q) = least == 0 ? (yy, zz) : least == 1 ? (xx, zz) : (xx, yy);
		across = Math.Max(0, least == 0 ? xx : least == 1 ? yy : zz);
		narrow = Math.Min(p, q);
		wide = Math.Max(p, q);
		return (v[least], v[3 + least], v[6 + least]);
	}

	static void Rotate(ref double pp, ref double qq, ref double pq, ref double rp, ref double rq, Span<double> v, int p, int q)
	{
		if (pq == 0) return;
		var theta = (qq - pp) / (2 * pq);
		var t = (theta >= 0 ? 1 : -1) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1));
		double c = 1 / Math.Sqrt(t * t + 1), s = t * c;
		pp -= t * pq;
		qq += t * pq;
		pq = 0;
		(rp, rq) = (c * rp - s * rq, s * rp + c * rq);
		for (int k = 0; k < 9; k += 3) (v[k + p], v[k + q]) = (c * v[k + p] - s * v[k + q], s * v[k + p] + c * v[k + q]);
	}
}

/// <summary>
/// Everything above the ground as elements of 30 cm: where its points lie on average, which way their surface faces, and
/// how flat it is there.
/// </summary>
public sealed class SurfaceElements
{
	public const float Cell = 0.3f;

	public required ScanGrid Grid { get; init; }
	/// <summary>The elements of column c, from the bottom up, are <c>ColumnFirst[c]..ColumnFirst[c + 1]</c>.</summary>
	public required int[] ColumnFirst { get; init; }
	public required int[] Column { get; init; }
	public required int[] Level { get; init; }
	public required float[] X { get; init; }
	public required float[] Y { get; init; }
	public required float[] Z { get; init; }
	public required float[] NormalX { get; init; }
	public required float[] NormalY { get; init; }
	public required float[] NormalZ { get; init; }
	/// <summary>Share of the scatter that is across the surface: 0 for a plane, a third for a cloud of leaves.</summary>
	public required float[] Roughness { get; init; }
	public required PointMoments[] Moments { get; init; }
	/// <summary>Mean colour, three bytes per element, or null when the scan has none. Black where no point has a colour.</summary>
	public byte[]? Colour { get; init; }
	/// <summary>Elements that the file itself says are vegetation, or null when it does not say.</summary>
	public bool[]? Vegetation { get; init; }
	public int Count => X.Length;

	public static SurfaceElements Of(ThinnedCloud cloud, ScanArea area, GroundSurface ground)
	{
		var grid = ScanGrid.Over(area, cloud, Cell);
		var above = new bool[cloud.Count];
		Work.For(0, (cloud.Count + 65535) / 65536, chunk =>
		{
			for (int i = chunk * 65536; i < Math.Min(cloud.Count, (chunk + 1) * 65536); ++i)
				above[i] = cloud.Z[i] - ground.At(cloud.X[i], cloud.Y[i]) > GroundSurface.Thickness;
		});
		var (first, order) = grid.Sort(cloud.X, cloud.Y, i => above[i]);

		var vegetation = 0;
		foreach (var type in cloud.Class) if (type == PointClass.Vegetation) ++vegetation;
		var classified = vegetation > cloud.Count / 100;

		//a row of columns at a time; each row's elements are then put one after the other
		var rows = new (int[] PerColumn, List<int> Level, List<PointMoments> Moments, List<byte>? Colour, List<bool>? Vegetation)[grid.Height];
		Work.For(0, grid.Height, row =>
		{
			var levels = new List<int>();
			var moments = new List<PointMoments>();
			var colours = cloud.Colour == null ? null : new List<byte>();
			var plants = classified ? new List<bool>() : null;
			var perColumn = new int[grid.Width];
			int[] items = [];
			float[] heights = [];
			for (int column = 0; column < grid.Width; ++column)
			{
				var c = row * grid.Width + column;
				var count = first[c + 1] - first[c];
				if (count == 0) continue;
				if (items.Length < count) (items, heights) = (new int[2 * count], new float[2 * count]);
				for (int i = 0; i < count; ++i)
				{
					items[i] = order[first[c] + i];
					heights[i] = cloud.Z[items[i]];
				}
				Array.Sort(heights, items, 0, count);
				var before = moments.Count;
				var current = int.MinValue;
				PointMoments sum = default;
				(int R, int G, int B, int N) colour = default;
				var green = 0;
				for (int i = 0; i < count; ++i)
				{
					var level = (int)MathF.Floor(heights[i] / Cell);
					if (level != current && sum.N > 0) Close();
					current = level;
					if (cloud.Class[items[i]] == PointClass.Vegetation) ++green;
					if (colours != null && (cloud.Coloured == null || cloud.Coloured[items[i]]))
					{
						var at = 3 * items[i];
						colour = (colour.R + cloud.Colour![at], colour.G + cloud.Colour[at + 1], colour.B + cloud.Colour[at + 2], colour.N + 1);
					}
					//relative to the middle of the column's cell, where products keep their digits
					sum.Add(cloud.X[items[i]] - (column + 0.5) * Cell, cloud.Y[items[i]] - (row + 0.5) * Cell, heights[i] - (level + 0.5) * Cell);
				}
				Close();
				perColumn[column] = moments.Count - before;

				void Close()
				{
					levels.Add(current);
					moments.Add(sum);
					plants?.Add(2 * green > sum.N);
					sum = default;
					green = 0;
					if (colours == null) return;
					var n = Math.Max(1, colour.N);
					colours.AddRange([(byte)(colour.R / n), (byte)(colour.G / n), (byte)(colour.B / n)]);
					colour = default;
				}
			}
			rows[row] = (perColumn, levels, moments, colours, plants);
		});

		var columnFirst = new int[grid.Count + 1];
		var total = 0;
		for (int row = 0; row < grid.Height; ++row)
			for (int column = 0; column < grid.Width; ++column)
			{
				columnFirst[row * grid.Width + column] = total;
				total += rows[row].PerColumn[column];
			}
		columnFirst[grid.Count] = total;
		var result = new SurfaceElements
		{
			Grid = grid, ColumnFirst = columnFirst, Column = new int[total], Level = new int[total],
			X = new float[total], Y = new float[total], Z = new float[total],
			NormalX = new float[total], NormalY = new float[total], NormalZ = new float[total],
			Roughness = new float[total], Moments = new PointMoments[total],
			Colour = cloud.Colour == null ? null : new byte[3 * total], Vegetation = classified ? new bool[total] : null,
		};
		Work.For(0, grid.Height, row =>
		{
			var at = columnFirst[row * grid.Width];
			rows[row].Level.CopyTo(result.Level, at);
			rows[row].Moments.CopyTo(result.Moments, at);
			rows[row].Colour?.CopyTo(result.Colour!, 3 * at);
			rows[row].Vegetation?.CopyTo(result.Vegetation!, at);
			for (int column = 0; column < grid.Width; ++column)
				for (int c = row * grid.Width + column, i = columnFirst[c]; i < columnFirst[c + 1]; ++i)
				{
					result.Column[i] = c;
					ref readonly var m = ref result.Moments[i];
					result.X[i] = (float)(m.X / m.N + (column + 0.5) * Cell);
					result.Y[i] = (float)(m.Y / m.N + (row + 0.5) * Cell);
					result.Z[i] = (float)(m.Z / m.N + (result.Level[i] + 0.5) * Cell);
				}
		});
		Work.For(0, grid.Height, row =>
		{
			Span<int> around = stackalloc int[27];
			for (int i = columnFirst[row * grid.Width]; i < columnFirst[(row + 1) * grid.Width]; ++i)
			{
				PointMoments sum = default;
				foreach (var other in around[..result.Around(i, around)])
				{
					int dc = result.Column[other] % grid.Width - result.Column[i] % grid.Width, dr = result.Column[other] / grid.Width - row;
					sum.Add(result.Moments[other].Moved(dc * (double)Cell, dr * (double)Cell, (result.Level[other] - result.Level[i]) * (double)Cell));
				}
				if (sum.N < 5) { result.Roughness[i] = 1; continue; }
				var (x, y, z) = sum.Normal(out var across, out var narrow, out var wide);
				(result.NormalX[i], result.NormalY[i], result.NormalZ[i]) = ((float)x, (float)y, (float)z);
				//points along a line have no surface
				result.Roughness[i] = narrow < 0.05 * wide || !(wide > 0) ? 1 : (float)(across / (across + narrow + wide));
			}
		});
		return result;
	}

	/// <summary>The elements in the 27 cells around one, itself included; returns their number.</summary>
	public int Around(int element, Span<int> result)
	{
		int column = Column[element] % Grid.Width, row = Column[element] / Grid.Width, level = Level[element];
		var count = 0;
		for (int y = Math.Max(0, row - 1); y <= Math.Min(Grid.Height - 1, row + 1); ++y)
			for (int x = Math.Max(0, column - 1); x <= Math.Min(Grid.Width - 1, column + 1); ++x)
			{
				int first = ColumnFirst[y * Grid.Width + x], last = ColumnFirst[y * Grid.Width + x + 1];
				if (first == last) continue;
				var at = Level.AsSpan(first, last - first).BinarySearch(level - 1);
				for (int i = first + (at < 0 ? ~at : at); i < last && Level[i] <= level + 1; ++i) result[count++] = i;
			}
		return count;
	}

	/// <summary>The moments of an element in the cloud's coordinates.</summary>
	public PointMoments Of(int element) =>
		Moments[element].Moved((Column[element] % Grid.Width + 0.5) * Cell, (Column[element] / Grid.Width + 0.5) * Cell, (Level[element] + 0.5) * Cell);
}
