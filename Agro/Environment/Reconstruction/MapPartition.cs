using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>A line on the map, <c>A x + B y = C</c>. Positions along it are measured in the direction (-B, A).</summary>
readonly record struct MapLine(double A, double B, double C)
{
	public double Distance(double x, double y) => A * x + B * y - C;
	public double Along(double x, double y) => A * y - B * x;
	public (double X, double Y) At(double t) => (A * C - B * t, B * C + A * t);

	public static MapLine Through(double x0, double y0, double x1, double y1)
	{
		double dx = x1 - x0, dy = y1 - y0, length = Math.Sqrt(dx * dx + dy * dy);
		double a = dy / length, b = -dx / length;
		return new(a, b, a * x0 + b * y0);
	}
}

/// <summary>
/// A rectangle of the map cut into convex pieces along lines. A line only cuts the pieces that its segment runs through.
/// </summary>
sealed class MapPartition
{
	/// <summary>Pieces are not cut into anything thinner, metres.</summary>
	const double Thinnest = 0.08;
	/// <summary>Corners closer than this are the same, metres.</summary>
	readonly double Weld;

	public sealed class Piece
	{
		public double[] X = [], Y = [];
		/// <summary>The line on which the edge from corner i to the next one lies.</summary>
		public int[] On = [];
		/// <summary>Raster cells whose middle is in the piece.</summary>
		public List<int> Cells = [];
		public int Index;
		internal int Line = -1;
		internal Piece? Left, Right;

		public double Area
		{
			get
			{
				double sum = 0;
				for (int i = 1; i + 1 < X.Length; ++i) sum += (X[i] - X[0]) * (Y[i + 1] - Y[0]) - (X[i + 1] - X[0]) * (Y[i] - Y[0]);
				return sum / 2;
			}
		}

		public (double X, double Y) Middle
		{
			get
			{
				double x = 0, y = 0;
				for (int i = 0; i < X.Length; ++i) { x += X[i]; y += Y[i]; }
				return (x / X.Length, y / X.Length);
			}
		}
	}

	/// <summary>A stretch between two neighbouring corners with the piece on either side, or -1 at the rim.</summary>
	public readonly record struct Edge(int From, int To, int Left, int Right, int Line);

	public readonly List<MapLine> Lines = [];
	readonly Piece Root;
	readonly ScanGrid Raster;

	public List<Piece> Pieces { get; } = [];
	public List<Edge> Edges { get; } = [];
	public List<(double X, double Y)> Corners { get; } = [];

	public MapPartition(double minX, double minY, double maxX, double maxY, ScanGrid raster, List<int> cells, double weld)
	{
		Weld = weld;
		Raster = raster;
		Lines.AddRange([MapLine.Through(minX, minY, maxX, minY), MapLine.Through(maxX, minY, maxX, maxY), MapLine.Through(maxX, maxY, minX, maxY), MapLine.Through(minX, maxY, minX, minY)]);
		Root = new() { X = [minX, maxX, maxX, minX], Y = [minY, minY, maxY, maxY], On = [0, 1, 2, 3], Cells = cells };
	}

	/// <summary>Cuts along a line between two positions on it. Returns the line's number.</summary>
	public int Cut(MapLine line, double from, double to)
	{
		Lines.Add(line);
		Cut(Root, Lines.Count - 1, from, to);
		return Lines.Count - 1;
	}

	/// <summary>Cuts along a line that is already there, at another stretch of it.</summary>
	public void CutAgain(int number, double from, double to) => Cut(Root, number, from, to);

	void Cut(Piece piece, int number, double from, double to)
	{
		var line = Lines[number];
		if (piece.Line == number)
		{
			//both sides of a line end on it already
			return;
		}
		if (piece.Line >= 0)
		{
			var other = Lines[piece.Line];
			//distance from the other line at both ends of the segment
			var (x0, y0) = line.At(from);
			var (x1, y1) = line.At(to);
			double d0 = other.Distance(x0, y0), d1 = other.Distance(x1, y1);
			if (d0 >= 0 && d1 >= 0) Cut(piece.Left!, number, from, to);
			else if (d0 <= 0 && d1 <= 0) Cut(piece.Right!, number, from, to);
			else
			{
				var middle = from + (to - from) * d0 / (d0 - d1);
				Cut(d0 > 0 ? piece.Left! : piece.Right!, number, from, middle);
				Cut(d0 > 0 ? piece.Right! : piece.Left!, number, middle, to);
			}
			return;
		}
		Split(piece, number, from, to);
	}

	bool Split(Piece piece, int number, double from, double to)
	{
		var line = Lines[number];
		var count = piece.X.Length;
		double high = 0, low = 0, first = double.MaxValue, last = double.MinValue;
		var side = new double[count];
		for (int i = 0; i < count; ++i)
		{
			side[i] = line.Distance(piece.X[i], piece.Y[i]);
			if (Math.Abs(side[i]) < 1e-7) side[i] = 0;
			high = Math.Max(high, side[i]);
			low = Math.Min(low, side[i]);
		}
		if (high < Thinnest || -low < Thinnest) return false;
		for (int i = 0; i < count; ++i)
		{
			var j = i + 1 == count ? 0 : i + 1;
			if (side[i] == 0) Reach(line.Along(piece.X[i], piece.Y[i]));
			if (side[i] * side[j] >= 0) continue;
			var (x, y) = Crossing(piece.On[i], number);
			Reach(line.Along(x, y));
		}
		void Reach(double t) { first = Math.Min(first, t); last = Math.Max(last, t); }
		//the segment has to run through the piece, not only touch it
		if (Math.Min(last, to) - Math.Max(first, from) < Math.Min(0.3, 0.5 * (last - first))) return false;

		piece.Left = Clip(piece, side, number, 1);
		piece.Right = Clip(piece, side, number, -1);
		foreach (var cell in piece.Cells)
		{
			var (x, y) = Raster.Middle(cell);
			(line.Distance(x, y) >= 0 ? piece.Left : piece.Right).Cells.Add(cell);
		}
		piece.Line = number;
		piece.Cells = [];
		return true;
	}

	Piece Clip(Piece piece, double[] side, int number, int sign)
	{
		List<double> x = [], y = [];
		List<int> on = [];
		for (int i = 0; i < side.Length; ++i)
		{
			var j = i + 1 == side.Length ? 0 : i + 1;
			double a = sign * side[i], b = sign * side[j];
			if (a >= 0)
			{
				x.Add(piece.X[i]); y.Add(piece.Y[i]);
				//from a corner on the line back to the other side runs the new edge
				on.Add(a == 0 && b < 0 ? number : piece.On[i]);
			}
			if (a * b >= 0) continue;
			var (cx, cy) = Crossing(piece.On[i], number);
			x.Add(cx); y.Add(cy);
			on.Add(a > 0 ? number : piece.On[i]);
		}
		return new() { X = [.. x], Y = [.. y], On = [.. on] };
	}

	/// <summary>Where two lines meet; bit for bit the same whichever comes first.</summary>
	(double X, double Y) Crossing(int one, int two)
	{
		MapLine a = Lines[Math.Min(one, two)], b = Lines[Math.Max(one, two)];
		var det = a.A * b.B - b.A * a.B;
		return ((a.C * b.B - b.C * a.B) / det, (a.A * b.C - b.A * a.C) / det);
	}

	/// <summary>Cuts pieces for which <paramref name="line"/> gives a line, until it gives none.</summary>
	public void Refine(Func<Piece, (MapLine Line, double From, double To)?> line)
	{
		var open = new Stack<Piece>();
		open.Push(Root);
		while (open.TryPop(out var piece))
		{
			if (piece.Line < 0)
			{
				if (line(piece) is not { } cut) continue;
				Lines.Add(cut.Line);
				if (!Split(piece, Lines.Count - 1, cut.From, cut.To)) continue;
			}
			open.Push(piece.Right!);
			open.Push(piece.Left!);
		}
	}

	/// <summary>Lists the pieces, and the edges between them so that both sides of a line have the same corners.</summary>
	public void Finish()
	{
		var open = new Stack<Piece>();
		open.Push(Root);
		while (open.TryPop(out var piece))
		{
			if (piece.Line >= 0) { open.Push(piece.Right!); open.Push(piece.Left!); continue; }
			piece.Index = Pieces.Count;
			Pieces.Add(piece);
		}

		var near = new Dictionary<(long, long), List<int>>();
		int CornerAt(double x, double y)
		{
			//cells twice as wide as the tolerance: whatever is close enough is in this one or the next on one side
			long cx = (long)Math.Floor(x / (2 * Weld)), cy = (long)Math.Floor(y / (2 * Weld));
			for (long i = cx - 1; i <= cx + 1; ++i)
				for (long j = cy - 1; j <= cy + 1; ++j)
					if (near.TryGetValue((i, j), out var there))
						foreach (var id in there)
							if (Math.Abs(Corners[id].X - x) <= Weld && Math.Abs(Corners[id].Y - y) <= Weld) return id;
			if (!near.TryGetValue((cx, cy), out var list)) near[(cx, cy)] = list = [];
			list.Add(Corners.Count);
			Corners.Add((x, y));
			return Corners.Count - 1;
		}

		var corners = new int[Pieces.Count][];
		var onLine = new Dictionary<int, List<int>>();
		foreach (var piece in Pieces)
		{
			var ids = corners[piece.Index] = new int[piece.X.Length];
			for (int i = 0; i < ids.Length; ++i) ids[i] = CornerAt(piece.X[i], piece.Y[i]);
			for (int i = 0; i < ids.Length; ++i)
			{
				if (!onLine.TryGetValue(piece.On[i], out var list)) onLine[piece.On[i]] = list = [];
				list.Add(ids[i]);
				list.Add(ids[(i + 1) % ids.Length]);
			}
		}
		var position = new Dictionary<(int Line, int Corner), int>();
		foreach (var (number, list) in onLine)
		{
			var line = Lines[number];
			list.Sort((a, b) => line.Along(Corners[a].X, Corners[a].Y).CompareTo(line.Along(Corners[b].X, Corners[b].Y)) is var order and not 0 ? order : a.CompareTo(b));
			var kept = 0;
			for (int i = 0; i < list.Count; ++i)
				if (i == 0 || list[i] != list[i - 1]) { position[(number, list[i])] = kept; list[kept++] = list[i]; }
			list.RemoveRange(kept, list.Count - kept);
		}

		var sides = new List<(int P, int Q, int Line, int Piece, bool Left)>();
		foreach (var piece in Pieces)
		{
			var ids = corners[piece.Index];
			for (int i = 0; i < ids.Length; ++i)
			{
				int a = ids[i], b = ids[(i + 1) % ids.Length], number = piece.On[i];
				if (a == b) continue;
				var list = onLine[number];
				int at = position[(number, a)], end = position[(number, b)], step = Math.Sign(end - at);
				for (; at != end; at += step)
				{
					int p = list[at], q = list[at + step];
					sides.Add(p < q ? (p, q, number, piece.Index, true) : (q, p, number, piece.Index, false));
				}
			}
		}
		sides.Sort((a, b) => a.P != b.P ? a.P.CompareTo(b.P) : a.Q != b.Q ? a.Q.CompareTo(b.Q) : a.Piece != b.Piece ? a.Piece.CompareTo(b.Piece) : a.Left.CompareTo(b.Left));
		List<int> left = [], right = [];
		for (int i = 0; i < sides.Count;)
		{
			var (p, q, number, _, _) = sides[i];
			left.Clear();
			right.Clear();
			for (; i < sides.Count && sides[i].P == p && sides[i].Q == q; ++i)
			{
				number = Math.Min(number, sides[i].Line);
				(sides[i].Left ? left : right).Add(sides[i].Piece);
			}
			//a sliver whose corners were welded lies on both sides of its own edge and separates nothing
			for (int k = left.Count - 1; k >= 0; --k)
				if (right.Remove(left[k])) left.RemoveAt(k);
			for (int k = 0; k < Math.Max(left.Count, right.Count); ++k)
				Edges.Add(new(p, q, k < left.Count ? left[k] : -1, k < right.Count ? right[k] : -1, number));
		}
	}
}
