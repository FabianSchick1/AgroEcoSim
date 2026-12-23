using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Agro;

/// <summary>Scale, rotation and shift of a source relative to the middle of its reference, metres.</summary>
sealed class Pose
{
	public double[] R = [1, 0, 0, 0, 1, 0, 0, 0, 1];
	public double[] T = [0, 0, 0];
	public double S = 1.0;

	public Pose Copy() => new() { R = [.. R], T = [.. T], S = S };

	public void Apply(double x, double y, double z, Span<double> to)
	{
		for (int k = 0; k < 3; ++k) to[k] = T[k] + S * (R[3 * k] * x + R[3 * k + 1] * y + R[3 * k + 2] * z);
	}

	/// <summary>Applies a small correction about the source's middle: shift, turn (radians), relative scale.</summary>
	public void Correct(ReadOnlySpan<double> x)
	{
		for (int k = 0; k < 3; ++k) T[k] += x[k];
		R = Matrix3.Orthonormal(Matrix3.Multiply(Matrix3.FromVector(x[3], x[4], x[5]), R));
		S *= 1 + x[6];
	}
}

/// <summary>
/// Refines a pose until the source's surfaces lie on the reference's.
/// </summary>
/// <remarks>
/// <para>
/// Every reference point looks for the nearest source point that faces the same way, and only the distance along the
/// reference's normal counts. Two walls may therefore slide along each other, as they must: their samples are not the same
/// points. Pairs that disagree - a parked car, a tree in front of a wall, a dormer the city model leaves out - lose
/// their weight as the fit tightens.
/// </para>
/// <para>
/// The search runs from the reference to the source because the reference is clean. A scan's cars and trees then find no
/// partner instead of pulling on one.
/// </para>
/// </remarks>
sealed class SurfaceFit
{
	const float Agreement = 0.85f;
	/// <summary>Pairs further apart than this in the end are not the same surface.</summary>
	const double Tolerance = 0.5;
	const int Chunk = 1024;
	/// <summary>Side of the blocks for the error estimate, metres, unless the source is so large that five of them suffice.
	/// Smaller ones would split a building, whose walls share their error.</summary>
	const double BlockSize = 25.0;
	/// <summary>
	/// How far a single building of a city model is from the real one, metres, and the side of such a building. Measured on 250
	/// pieces of the city scan, 30 to 250 m wide: with this value the expected errors are as large as the real ones.
	/// </summary>
	public const double BuildingError = 0.15;
	const double BuildingSide = 25.0;
	public const int Unknowns = 7;

	public readonly record struct Cell(double E, double N, int Matched, double[] A, double[] B);

	readonly KdTree Tree;
	/// <summary>Metres between source points.</summary>
	readonly double Spacing;
	/// <summary>Blocks per side of the source, and the side of one in metres.</summary>
	readonly int Blocks;
	readonly double BlockSide;
	readonly float[] P, N;
	readonly bool[] IsBuilding;
	readonly float Flip;
	readonly (int First, int End, int Cell)[] Chunks;
	readonly int[] CellOf;
	readonly double[] Error, X;
	readonly bool[] Matched;

	/// <param name="origin">What the poses are relative to, in the reference's coordinates.</param>
	/// <param name="flip">-1 when the source's triangles face inwards.</param>
	public SurfaceFit(KdTree tree, double spacing, SurfaceSample buildings, SurfaceSample? terrain, double[] origin, Pose about, double radius, float flip)
	{
		Tree = tree;
		Spacing = spacing;
		Blocks = Math.Clamp((int)(2 * radius / BlockSize), 2, 5);
		BlockSide = 2 * radius / Blocks;
		Flip = flip;
		var count = buildings.Count + (terrain?.Count ?? 0);
		P = new float[3 * count];
		N = new float[3 * count];
		IsBuilding = new bool[count];
		CellOf = new int[count];
		Error = new double[count];
		X = new double[3 * count];
		Matched = new bool[count];

		//sorted into square blocks, so that whole blocks can be left out for the error estimate
		var cells = new int[count];
		var order = new int[count];
		for (int i = 0; i < count; ++i)
		{
			var p = At(i, 0) - about.T[0];
			var q = At(i, 1) - about.T[1];
			cells[i] = Block(p) + Blocks * Block(q);
			order[i] = i;
		}
		Array.Sort((int[])cells.Clone(), order);
		for (int j = 0; j < count; ++j)
		{
			var i = order[j];
			for (int k = 0; k < 3; ++k) P[3 * j + k] = (float)At(i, k);
			var (from, at) = i < buildings.Count ? (buildings, i) : (terrain!, i - buildings.Count);
			for (int k = 0; k < 3; ++k) N[3 * j + k] = from.Normals[3 * at + k];
			IsBuilding[j] = i < buildings.Count;
			CellOf[j] = cells[i];
		}
		var chunks = new List<(int, int, int)>();
		for (int first = 0; first < count;)
		{
			var end = first;
			while (end < count && end < first + Chunk && CellOf[end] == CellOf[first]) ++end;
			chunks.Add((first, end, CellOf[first]));
			first = end;
		}
		Chunks = [.. chunks];

		double At(int i, int k)
		{
			var (from, at) = i < buildings.Count ? (buildings, i) : (terrain!, i - buildings.Count);
			return from.Points[3 * at + k] + (from.Pivot[k] - origin[k]);
		}
		int Block(double offset) => Math.Clamp((int)((offset / radius + 1) * 0.5 * Blocks), 0, Blocks - 1);
	}

	/// <summary>Pairs up and returns the median distance along the normal; NaN with fewer than 50 pairs.</summary>
	double Pair(Pose pose, double reach)
	{
		var lateral = Math.Max(1.0, 1.5 * Spacing);
		var radius = (float)(Math.Sqrt(reach * reach + lateral * lateral) / pose.S);
		Parallel.For(0, Chunks.Length, c =>
		{
			var r = pose.R;
			Span<double> at = stackalloc double[3];
			for (int i = Chunks[c].First; i < Chunks[c].End; ++i)
			{
				Matched[i] = false;
				double x = P[3 * i] - pose.T[0], y = P[3 * i + 1] - pose.T[1], z = P[3 * i + 2] - pose.T[2];
				double nx = N[3 * i], ny = N[3 * i + 1], nz = N[3 * i + 2];
				if (!Tree.Nearest(
					(float)((r[0] * x + r[3] * y + r[6] * z) / pose.S), (float)((r[1] * x + r[4] * y + r[7] * z) / pose.S), (float)((r[2] * x + r[5] * y + r[8] * z) / pose.S),
					Flip * (float)(r[0] * nx + r[3] * ny + r[6] * nz), Flip * (float)(r[1] * nx + r[4] * ny + r[7] * nz), Flip * (float)(r[2] * nx + r[5] * ny + r[8] * nz),
					Agreement, radius, out var px, out var py, out var pz)) continue;
				pose.Apply(px, py, pz, at);
				var error = (at[0] - P[3 * i]) * nx + (at[1] - P[3 * i + 1]) * ny + (at[2] - P[3 * i + 2]) * nz;
				if (Math.Abs(error) > reach) continue;
				Matched[i] = true;
				Error[i] = error;
				for (int k = 0; k < 3; ++k) X[3 * i + k] = at[k] - pose.T[k];
			}
		});
		var errors = new List<double>(Matched.Length);
		for (int i = 0; i < Matched.Length; ++i)
			if (Matched[i]) errors.Add(Math.Abs(Error[i]));
		if (errors.Count < 50) return double.NaN;
		errors.Sort();
		return errors[errors.Count / 2];
	}

	/// <summary>Normal equations of the paired points, one set per block.</summary>
	Cell[] Equations(double median)
	{
		var limit = 2 * (1.48 * median + 0.02);
		var parts = new Cell[Chunks.Length];
		Parallel.For(0, Chunks.Length, c =>
		{
			var a = new double[Unknowns * Unknowns];
			var b = new double[Unknowns];
			Span<double> j = stackalloc double[Unknowns];
			var matched = 0;
			for (int i = Chunks[c].First; i < Chunks[c].End; ++i)
			{
				if (!Matched[i]) continue;
				++matched;
				double nx = N[3 * i], ny = N[3 * i + 1], nz = N[3 * i + 2], x = X[3 * i], y = X[3 * i + 1], z = X[3 * i + 2], e = Error[i];
				var w = 1 / (1 + e * e / (limit * limit));
				w *= w;
				j[0] = nx; j[1] = ny; j[2] = nz;
				j[3] = y * nz - z * ny; j[4] = z * nx - x * nz; j[5] = x * ny - y * nx;
				j[6] = x * nx + y * ny + z * nz;
				for (int p = 0; p < Unknowns; ++p)
				{
					b[p] -= w * e * j[p];
					for (int q = p; q < Unknowns; ++q) a[p * Unknowns + q] += w * j[p] * j[q];
				}
			}
			parts[c] = new(0, 0, matched, a, b);
		});
		var cells = new Cell[Blocks * Blocks];
		var position = new (double E, double N, int Count)[cells.Length];
		for (int i = 0; i < cells.Length; ++i) cells[i] = new(0, 0, 0, new double[Unknowns * Unknowns], new double[Unknowns]);
		for (int c = 0; c < parts.Length; ++c)
		{
			var cell = Chunks[c].Cell;
			for (int i = 0; i < parts[c].A.Length; ++i) cells[cell].A[i] += parts[c].A[i];
			for (int i = 0; i < parts[c].B.Length; ++i) cells[cell].B[i] += parts[c].B[i];
			cells[cell] = cells[cell] with { Matched = cells[cell].Matched + parts[c].Matched };
			for (int i = Chunks[c].First; i < Chunks[c].End; ++i)
				if (Matched[i]) position[cell] = (position[cell].E + P[3 * i], position[cell].N + P[3 * i + 1], position[cell].Count + 1);
		}
		for (int i = 0; i < cells.Length; ++i)
			if (position[i].Count > 0) cells[i] = cells[i] with { E = position[i].E / position[i].Count, N = position[i].N / position[i].Count };
		return cells;
	}

	/// <summary>Solves for the unknowns that are set in <paramref name="free"/>; false when the surfaces leave one undetermined.</summary>
	static bool Solve(Cell[] cells, int without, ReadOnlySpan<bool> free, Span<double> x)
	{
		Span<int> index = stackalloc int[Unknowns];
		var n = 0;
		for (int i = 0; i < Unknowns; ++i)
			if (free[i]) index[n++] = i;
		var m = new double[n, n + 1];
		for (int c = 0; c < cells.Length; ++c)
		{
			if (c == without || cells[c].Matched == 0) continue;
			for (int i = 0; i < n; ++i)
			{
				for (int j = i; j < n; ++j) m[i, j] += cells[c].A[index[i] * Unknowns + index[j]];
				m[i, n] += cells[c].B[index[i]];
			}
		}
		for (int i = 0; i < n; ++i)
			for (int j = 0; j < i; ++j) m[i, j] = m[j, i];
		x.Clear();
		for (int i = 0; i < n; ++i)
		{
			var pivot = i;
			for (int r = i + 1; r < n; ++r)
				if (Math.Abs(m[r, i]) > Math.Abs(m[pivot, i])) pivot = r;
			if (Math.Abs(m[pivot, i]) < 1e-6) return false;
			if (pivot != i)
				for (int j = i; j <= n; ++j) (m[i, j], m[pivot, j]) = (m[pivot, j], m[i, j]);
			for (int r = i + 1; r < n; ++r)
			{
				var f = m[r, i] / m[i, i];
				for (int j = i; j <= n; ++j) m[r, j] -= f * m[i, j];
			}
		}
		for (int i = n - 1; i >= 0; --i)
		{
			var value = m[i, n];
			for (int j = i + 1; j < n; ++j) value -= m[i, j] * x[index[j]];
			x[index[i]] = value / m[i, i];
		}
		return true;
	}

	public static readonly bool[] Heading = [true, true, true, false, false, true, false];
	public static readonly bool[] Tilt = [true, true, true, true, true, true, false];
	public static readonly bool[] TiltAndScale = [true, true, true, true, true, true, true];

	/// <summary>Tightens a pose in place; false when it loses the reference.</summary>
	public bool Refine(Pose pose, bool[] free, ReadOnlySpan<double> reaches)
	{
		Span<double> x = stackalloc double[Unknowns];
		foreach (var reach in reaches)
		{
			var median = Pair(pose, reach);
			if (double.IsNaN(median) || !Solve(Equations(median), -1, free, x)) return false;
			//a step this large has nothing to do with the pairs it was computed from
			if (Math.Abs(x[0]) + Math.Abs(x[1]) + Math.Abs(x[2]) > 20 || Math.Abs(x[3]) + Math.Abs(x[4]) + Math.Abs(x[5]) > 0.3 || Math.Abs(x[6]) > 0.2) return false;
			pose.Correct(x);
		}
		return true;
	}

	/// <summary>Share of the buildings under the source that it shows, and how closely.</summary>
	public (double Found, double Median, int Matched) Quality(Pose pose, Func<double, double, bool> covers)
	{
		var median = Pair(pose, Tolerance);
		int matched = 0, visible = 0;
		for (int i = 0; i < Matched.Length; ++i)
		{
			if (!IsBuilding[i] || !(Matched[i] || covers(P[3 * i], P[3 * i + 1]))) continue;
			++visible;
			if (Matched[i]) ++matched;
		}
		return (visible == 0 ? 0 : matched / (double)visible, median, matched);
	}

	/// <summary>What the fit is worth, from how much it changes when one part of the site is left out.</summary>
	/// <remarks>
	/// The usual error formula takes every sample for an independent measurement and promises tenths of a millimetre. But
	/// the errors belong to whole buildings and whole flights, so the parts of the site are compared instead (a block
	/// jackknife). A small source shows only one or two buildings, whose parts agree with each other however wrong the
	/// buildings are. <paramref name="Shifts"/> therefore holds what the fit does when one block is off by as much as
	/// buildings in a city model are.
	/// </remarks>
	public sealed record Estimate(double[] Step, double[][] Deviations, double[][] Shifts, Cell[] Cells)
	{
		/// <summary>One standard error of the position of a point, given relative to the source's middle.</summary>
		public double At(double x, double y, double z)
		{
			return Math.Sqrt(Sum(Deviations) * (Deviations.Length - 1) / Deviations.Length + Sum(Shifts));

			double Sum(double[][] changes)
			{
				double sum = 0;
				foreach (var d in changes)
				{
					double ex = d[0] + d[4] * z - d[5] * y + d[6] * x, ey = d[1] + d[5] * x - d[3] * z + d[6] * y, ez = d[2] + d[3] * y - d[4] * x + d[6] * z;
					sum += ex * ex + ey * ey + ez * ez;
				}
				return sum;
			}
		}
	}

	public Estimate? Estimated(Pose pose, bool[] free)
	{
		var median = Pair(pose, Tolerance);
		if (double.IsNaN(median)) return null;
		var cells = Equations(median);
		var step = new double[Unknowns];
		if (!Solve(cells, -1, free, step)) return null;
		var solutions = new List<double[]>();
		for (int c = 0; c < cells.Length; ++c)
		{
			if (cells[c].Matched == 0) continue;
			var x = new double[Unknowns];
			//the fit hangs on this one block alone
			if (!Solve(cells, c, free, x)) return null;
			solutions.Add(x);
		}
		if (solutions.Count < 3) return null;
		var mean = new double[Unknowns];
		foreach (var x in solutions)
			for (int k = 0; k < Unknowns; ++k) mean[k] += x[k] / solutions.Count;
		foreach (var x in solutions)
			for (int k = 0; k < Unknowns; ++k) x[k] -= mean[k];
		return new(step, [.. solutions], Shifts(cells, free), cells);
	}

	/// <summary>How the solution moves when the surfaces of one block are off together, for each block and direction.</summary>
	double[][] Shifts(Cell[] cells, bool[] free)
	{
		//a block with several buildings averages their errors; several blocks on one building share its error
		var error = BuildingError * BuildingSide / BlockSide;
		var result = new List<double[]>();
		var none = new double[Unknowns];
		var changed = Array.ConvertAll(cells, cell => cell with { B = none });
		for (int c = 0; c < cells.Length; ++c)
		{
			if (cells[c].Matched == 0) continue;
			for (int axis = 0; axis < 3; ++axis)
			{
				var b = new double[Unknowns];
				for (int p = 0; p < Unknowns; ++p) b[p] = error * cells[c].A[Math.Min(axis, p) * Unknowns + Math.Max(axis, p)];
				changed[c] = cells[c] with { B = b };
				var x = new double[Unknowns];
				if (Solve(changed, -1, free, x)) result.Add(x);
			}
			changed[c] = cells[c] with { B = none };
		}
		return [.. result];
	}

	/// <summary>Shift that would bring one block alone into place, or null where its surfaces do not fix one.</summary>
	public static double[]? Drift(Cell cell)
	{
		if (cell.Matched < 200) return null;
		double[] a = cell.A, m = [a[0], a[1], a[2], a[1], a[8], a[9], a[2], a[9], a[16]];
		var determinant = Matrix3.Determinant(m);
		var mean = (m[0] + m[4] + m[8]) / 3;
		if (determinant < 0.02 * mean * mean * mean) return null;
		var x = new double[3];
		for (int k = 0; k < 3; ++k)
		{
			var column = (double[])m.Clone();
			for (int row = 0; row < 3; ++row) column[3 * row + k] = cell.B[row];
			x[k] = Matrix3.Determinant(column) / determinant;
		}
		return x;
	}
}
