using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>A wall as seen on the map: a stretch of a line, and what the scan shows of it every half metre.</summary>
sealed class WallStretch
{
	public const double Bin = 0.5;
	public MapLine Line;
	public int First;
	/// <summary>Square metres seen in each bin, and the highest and lowest of it.</summary>
	public float[] Seen = [], High = [], Low = [];
	/// <summary>Height at which the wall ends in each bin, without the gaps and spikes of single bins.</summary>
	public float[] Top = [];
	/// <summary>Bins at which the top changes to another height.</summary>
	public readonly List<int> Steps = [];
	/// <summary>1 when the line's normal points outside, -1 when it points into the building, 0 when that is not known.</summary>
	public int Outward;
	/// <summary>Positions along the line between which the wall was seen.</summary>
	public double From, To;
	public double Area;

	public void FindSteps()
	{
		const float step = 1;
		const int lasting = 5;
		Top = new float[High.Length];
		var part = new List<float>();
		var start = 0;
		for (int bin = 0; bin <= High.Length; ++bin)
		{
			var ends = bin == High.Length;
			if (!ends && part.Count > 0 && Seen[bin] > 0)
			{
				//only a change that lasts is one
				var level = Median(part);
				int count = 0, sign = 0;
				for (int next = bin; next < High.Length && count < lasting; ++next)
				{
					if (Seen[next] == 0) continue;
					var d = High[next] - level;
					if (Math.Abs(d) < step || (sign != 0 && Math.Sign(d) != sign)) break;
					sign = Math.Sign(d);
					++count;
				}
				if (count == lasting) { ends = true; Steps.Add(bin); }
			}
			if (ends && part.Count > 0)
			{
				Array.Fill(Top, Median(part), start, bin - start);
				(start, part) = (bin, []);
			}
			if (bin < High.Length && Seen[bin] > 0) part.Add(High[bin]);
		}
	}

	static float Median(List<float> values)
	{
		var sorted = values.ToArray();
		Array.Sort(sorted);
		return sorted[sorted.Length / 2];
	}

	/// <summary>Whether the wall was seen down to the ground at a position along it.</summary>
	public bool StandsOnGround(GroundSurface ground, double t)
	{
		var bin = Math.Clamp((int)Math.Floor(t / Bin) - First, 0, Low.Length - 1);
		var (x, y) = Line.At(t);
		return Seen[bin] > 0 && Low[bin] - ground.At((float)x, (float)y) < 2;
	}

	/// <summary>Share of the line between two positions along which the wall was seen.</summary>
	public double Covered(double from, double to)
	{
		if (to < from) (from, to) = (to, from);
		if (!(to - from > 1e-6)) return 0;
		var length = to - from;
		(from, to) = (Math.Max(from, From), Math.Min(to, To));
		double seen = 0;
		for (int bin = Math.Max(0, (int)Math.Floor(from / Bin) - First); bin < Seen.Length && (First + bin) * Bin < to; ++bin)
			if (Seen[bin] > 0) seen += Math.Min(to, (First + bin + 1) * Bin) - Math.Max(from, (First + bin) * Bin);
		return Math.Max(0, seen) / length;
	}
}

static class WallLines
{
	/// <summary>Walls whose ends are this close to a longer one's line continue it, metres.</summary>
	const double Join = 0.10;
	/// <summary>Farthest gap in a wall that is still the same stretch.</summary>
	const double Gap = 2.0;

	sealed class Group
	{
		public MapLine Line;
		public PointMoments Moments;
		public double From, To;
		public readonly List<ScanPlane> Members = [];

		public void Fit()
		{
			double n = Moments.N, x = Moments.X / n, y = Moments.Y / n;
			double xx = Moments.XX / n - x * x, xy = Moments.XY / n - x * y, yy = Moments.YY / n - y * y;
			var angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
			double a = -Math.Sin(angle), b = Math.Cos(angle);
			//keep pointing the same way, so that positions along the line stay comparable
			if (a * Line.A + b * Line.B < 0) (a, b) = (-a, -b);
			Line = new(a, b, a * x + b * y);
		}
	}

	/// <summary>Joins wall planes that lie on one line and lists their stretches, largest first.</summary>
	public static List<WallStretch> Of(IReadOnlyList<ScanPlane> planes, SurfaceElements elements, GroundSurface ground)
	{
		var groups = new List<Group>();
		var ends = new List<double>();
		foreach (var plane in planes)
		{
			if (!plane.IsWall) continue;
			double length = Math.Sqrt(plane.NX * plane.NX + plane.NY * plane.NY), a = plane.NX / length, b = plane.NY / length;
			double mx = plane.Moments.X / plane.Moments.N, my = plane.Moments.Y / plane.Moments.N;
			//garden walls and the sides of cars are no buildings
			if (plane.High - ground.At((float)mx, (float)my) < 2.5) continue;
			var own = new MapLine(a, b, a * mx + b * my);
			ends.Clear();
			foreach (var e in plane.Elements) ends.Add(own.Along(elements.X[e], elements.Y[e]));
			ends.Sort();
			var (x0, y0) = own.At(ends[ends.Count / 50]);
			var (x1, y1) = own.At(ends[ends.Count - 1 - ends.Count / 50]);

			Group? home = null;
			foreach (var group in groups)
			{
				if (Math.Abs(group.Line.Distance(x0, y0)) > Join || Math.Abs(group.Line.Distance(x1, y1)) > Join) continue;
				double t0 = group.Line.Along(x0, y0), t1 = group.Line.Along(x1, y1);
				if (Math.Abs(t1 - t0) < 0.5 * (ends[^1] - ends[0])) continue;
				if (Math.Min(t0, t1) > group.To + 10 || Math.Max(t0, t1) < group.From - 10) continue;
				home = group;
				break;
			}
			if (home == null) groups.Add(home = new() { Line = own, From = double.MaxValue, To = double.MinValue });
			home.Members.Add(plane);
			home.Moments.Add(plane.Moments);
			home.Fit();
			double s0 = home.Line.Along(x0, y0), s1 = home.Line.Along(x1, y1);
			home.From = Math.Min(home.From, Math.Min(s0, s1));
			home.To = Math.Max(home.To, Math.Max(s0, s1));
		}

		var result = new List<WallStretch>();
		var bins = new SortedDictionary<int, (float Seen, float High, float Low, double From, double To)>();
		foreach (var group in groups)
		{
			bins.Clear();
			foreach (var plane in group.Members)
				foreach (var e in plane.Elements)
				{
					var t = group.Line.Along(elements.X[e], elements.Y[e]);
					var bin = (int)Math.Floor(t / WallStretch.Bin);
					var (seen, high, low, first, last) = bins.TryGetValue(bin, out var known) ? known : (0, float.MinValue, float.MaxValue, t, t);
					bins[bin] = (seen + SurfaceElements.Cell * SurfaceElements.Cell * 0.8f, Math.Max(high, elements.Z[e]), Math.Min(low, elements.Z[e]), Math.Min(first, t), Math.Max(last, t));
				}
			var run = new List<int>();
			void Close()
			{
				if (run.Count == 0) return;
				//the last element is centred half its width before the end, and seldom a whole one
				var stretch = new WallStretch { Line = group.Line, First = run[0], From = bins[run[0]].From - 0.07, To = bins[run[^1]].To + 0.07 };
				var count = run[^1] - run[0] + 1;
				(stretch.Seen, stretch.High, stretch.Low) = (new float[count], new float[count], new float[count]);
				foreach (var bin in run)
				{
					(stretch.Seen[bin - run[0]], stretch.High[bin - run[0]], stretch.Low[bin - run[0]], _, _) = bins[bin];
					stretch.Area += bins[bin].Seen;
				}
				stretch.FindSteps();
				if (stretch.Area >= 1.5) result.Add(stretch);
				run.Clear();
			}
			foreach (var (bin, content) in bins)
			{
				//a single element at the end of a wall is as likely the next wall's
				if (content.Seen < 0.1f) continue;
				if (run.Count > 0 && (bin - run[^1] - 1) * WallStretch.Bin > Gap) Close();
				run.Add(bin);
			}
			Close();
		}
		result.Sort((a, b) => b.Area.CompareTo(a.Area) is var order and not 0 ? order
			: a.Line.C.CompareTo(b.Line.C) is var c and not 0 ? c : a.First.CompareTo(b.First));
		return result;
	}
}
