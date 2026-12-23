using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;

namespace Agro;

/// <summary>What the alignment of a layer concluded, and the numbers it concluded it from.</summary>
public sealed class LayerAlignment
{
	/// <summary>The frame file was right: its placement is used unchanged.</summary>
	public const string Declared = "declared";
	/// <summary>The frame file was close; the placement was corrected to the buildings.</summary>
	public const string Refined = "refined";
	/// <summary>There was no frame file; the placement was found.</summary>
	public const string Fitted = "fitted";
	/// <summary>The frame file's placement is used, but nothing loaded could confirm it.</summary>
	public const string Unchecked = "unchecked";
	/// <summary>No trustworthy placement; the layer is neither drawn nor simulated.</summary>
	public const string Rejected = "rejected";

	public string State { get; set; } = Rejected;
	public string Message { get; set; } = "";
	public LayerPlacement? Placement { get; set; }

	/// <summary>Metres per unit of the file as the fit found it, and its up axis ("z" or "y").</summary>
	public double? Unit { get; set; }
	public string? Up { get; set; }
	/// <summary>Share of the building surfaces below the layer that were found in it, 0 to 1.</summary>
	public double? Found { get; set; }
	/// <summary>Median distance between matching surfaces, metres.</summary>
	public double? Residual { get; set; }
	/// <summary>Expected error (one standard deviation) at the layer's farthest corner, metres.</summary>
	public double? EdgeError { get; set; }
	/// <summary>How far the frame file's placement is from the buildings: at the farthest corner in metres, and its heading in degrees.</summary>
	public double? Deviation { get; set; }
	public double? DeviationHeading { get; set; }
	/// <summary>Evidence for the second-best placement relative to the best, 0 to 1.</summary>
	public double? RunnerUp { get; set; }
	/// <summary>Largest remaining shift of a part of the layer, metres: a bent or drifting reconstruction shows here.</summary>
	public double? Drift { get; set; }
}

/// <summary>
/// Finds or checks where a dataset belongs, by its surfaces alone.
/// </summary>
/// <remarks>
/// <para>
/// A declared placement is checked, not replaced: survey-grade coordinates are better than any fit to a generalised city
/// model. Without one, every plausible unit and up axis is tried at every heading, the best few candidates are refined,
/// and the winner has to beat the next different one clearly.
/// </para>
/// <para>
/// The scale is a unit of measurement, not a free parameter: stretching a mesh until it fits hides the fact that it does
/// not. Tilt and a scale correction are only used when the data demands them.
/// </para>
/// </remarks>
public static class LayerRegistration
{
	/// <summary>A declared placement that is this close, metres at the farthest corner, is left alone.</summary>
	public const double KeepWithin = 0.15;
	public const double MaxEdgeError = 0.15;
	public const double MaxResidual = 0.25;
	/// <summary>The second-best placement may have at most this share of the best one's evidence.</summary>
	public const double MaxRunnerUp = 0.8;
	public const double MinFound = 0.35;
	/// <summary>
	/// What no fit can see: how far the generalised walls and roofs of a city model as a whole are from the real ones, metres. The
	/// city scan with survey-grade coordinates lies 4 to 6 cm beside Vienna's.
	/// </summary>
	const double ReferenceBias = 0.05;
	/// <summary>Square metres of building surface that have to agree at least.</summary>
	const double MinArea = 200;

	static readonly (double Scale, string Name)[] Units = [(1.0, "metres"), (0.01, "centimetres"), (0.001, "millimetres"), (0.3048, "feet"), (0.0254, "inches")];
	static readonly double[] ZUp = [1, 0, 0, 0, 1, 0, 0, 0, 1], YUp = [1, 0, 0, 0, 0, -1, 0, 1, 0];
	/// <summary>Plausible sizes, metres. Something smaller than a house cannot be recognised in a city model.</summary>
	const double MinExtent = 20, MaxExtent = 4000, MaxHeight = 500;
	const int CoarseSamples = 300_000, QuickSamples = 12_000, FineSamples = 150_000;
	const int PeaksPerYaw = 2, Candidates = 6;
	/// <summary>From this extent on, metres, a source is recognised in a map of coarser pixels.</summary>
	const double LargeExtent = 200;

	static readonly double[] QuickReaches = [6, 5, 4, 3, 3, 2, 2, 1.5, 1.5, 1, 1, 0.7];
	static readonly double[] FineReaches = [2, 2, 1.5, 1.5, 1, 1, 1, 0.7, 0.7, 0.7, 0.5, 0.5, 0.5, 0.5];
	/// <summary>For the corrections beyond heading: half a degree of tilt is three metres at 350 m.</summary>
	static readonly double[] WideReaches = [4, 4, 3, 3, .. FineReaches];
	static readonly double[] CheckReaches = [4, 4, 3, 3];

	sealed record Candidate(Pose Pose, double[] Base, double Unit, float Flip, double Found, double Evidence);

	/// <summary>Everything about the source that does not depend on where it is.</summary>
	sealed class Subject(SurfaceSample sample)
	{
		public readonly SurfaceSample Sample = sample;
		/// <summary>All points with their distance in units of the file, and every fourth for quick trials.</summary>
		public readonly (KdTree Points, double Spacing) Fine = Tree(sample, 1), Quick = Tree(sample, 4);
		public readonly double[] Half = [0.5 * (sample.Max[0] - sample.Min[0]), 0.5 * (sample.Max[1] - sample.Min[1]), 0.5 * (sample.Max[2] - sample.Min[2])];

		static (KdTree, double) Tree(SurfaceSample sample, int every)
		{
			var count = (sample.Count + every - 1) / every;
			var spacing = Math.Sqrt(sample.Area / count);
			if (every == 1) return (new(sample.Points, sample.Normals), spacing);
			float[] points = new float[3 * count], normals = new float[3 * count];
			for (int i = 0; i < count; ++i)
				for (int k = 0; k < 3; ++k)
				{
					points[3 * i + k] = sample.Points[3 * every * i + k];
					normals[3 * i + k] = sample.Normals[3 * every * i + k];
				}
			return (new(points, normals), spacing);
		}

		public IEnumerable<double[]> Corners()
		{
			for (int c = 0; c < 8; ++c)
				yield return [(c & 1) == 0 ? -Half[0] : Half[0], (c & 2) == 0 ? -Half[1] : Half[1], (c & 4) == 0 ? -Half[2] : Half[2]];
		}

		/// <summary>Half the extent on the map.</summary>
		public double Radius(Pose pose)
		{
			double x = 0, y = 0;
			for (int k = 0; k < 3; ++k)
			{
				x += Math.Abs(pose.R[k]) * Half[k];
				y += Math.Abs(pose.R[3 + k]) * Half[k];
			}
			return pose.S * Math.Max(x, y);
		}

		/// <summary>Whether the source has anything at a place on the map, in squares of four metres.</summary>
		public Func<double, double, bool> Footprint(Pose pose)
		{
			const double Square = 4.0;
			var squares = new HashSet<(int, int)>();
			Span<double> at = stackalloc double[3];
			for (int i = 0; i < Sample.Points.Length; i += 3 * (1 + Sample.Count / 200_000))
			{
				pose.Apply(Sample.Points[i], Sample.Points[i + 1], Sample.Points[i + 2], at);
				squares.Add(((int)Math.Floor(at[0] / Square), (int)Math.Floor(at[1] / Square)));
			}
			return (x, y) => squares.Contains(((int)Math.Floor(x / Square), (int)Math.Floor(y / Square)));
		}
	}

	/// <param name="declared">Placement from a frame file or an earlier alignment, or null.</param>
	/// <param name="reference">What is already placed; its system becomes the placement's.</param>
	public static LayerAlignment Align(ISurfaceSource source, LayerPlacement? declared, AlignmentReference reference)
	{
		var sample = source.Surface;
		if (declared != null)
		{
			declared.Validate();
			declared = declared.About(sample.Pivot);
		}
		if (reference.IsEmpty)
			return declared != null
				? new() { State = LayerAlignment.Unchecked, Placement = declared, Message = "Placed by its frame file. Load the surrounding buildings to check it." }
				: Reject("There is nothing to align it to. Load the surrounding buildings first, or drop the mesh together with its frame file.");

		double[] origin = [.. Middle(reference.Envelope)];
		var subject = new Subject(sample);
		var known = declared == null ? null : ToPose(declared, reference, origin);
		if (known != null)
		{
			var result = Check(subject, declared!, known, reference, origin);
			if (result != null) return result;
		}
		else if (declared != null)
			return new() { State = LayerAlignment.Unchecked, Placement = declared, Message = $"Placed by its frame file in {declared.Crs}, which cannot be compared with the buildings' {reference.Crs}." };

		var candidates = Search(subject, known, source.Unit, source.Up, reference, origin);
		var found = Judge(subject, candidates, reference, origin);
		if (declared == null) return found;

		if (found.State != LayerAlignment.Fitted)
			return new()
			{
				State = LayerAlignment.Unchecked, Placement = declared, Found = found.Found,
				Message = "Placed by its frame file. The loaded buildings do not confirm the place.",
			};
		SetDeviation(found, subject, known!, ToPose(found.Placement!, reference, origin)!);
		found.State = LayerAlignment.Refined;
		found.Message = $"The frame file is {Metres(found.Deviation!.Value)} off. The mesh was placed on the buildings instead.";
		return found;
	}

	static LayerAlignment Reject(string message) => new() { State = LayerAlignment.Rejected, Message = message };
	static string Metres(double value) => value < 1 ? $"{(value * 100).ToString("0", CultureInfo.InvariantCulture)} cm" : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} m";
	static double[] Middle(double[] e) => [0.5 * (e[0] + e[3]), 0.5 * (e[1] + e[4]), 0.5 * (e[2] + e[5])];

	/// <summary>
	/// A placement as a pose in the reference's system, or null when the systems cannot be converted.
	/// </summary>
	/// <remarks>The conversion's local heading and scale come from converting three neighbouring points.</remarks>
	static Pose? ToPose(LayerPlacement placement, AlignmentReference reference, double[] origin)
	{
		double[] t = placement.PivotTarget, r = placement.Rotation;
		var scale = placement.Scale;
		double e = t[0], n = t[1];
		if (GeoProjection.Differ(placement.Crs, reference.Crs, out var from, out var to))
		{
			const double Step = 100;
			if (!GeoProjection.TryConvert(from, to, t[0], t[1], t[2], out e, out n)
				|| !GeoProjection.TryConvert(from, to, t[0] + Step, t[1], t[2], out var e1, out var n1)) return null;
			var turn = Math.Atan2(n1 - n, e1 - e);
			scale *= Math.Sqrt((e1 - e) * (e1 - e) + (n1 - n) * (n1 - n)) / Step;
			r = Matrix3.Multiply(Matrix3.FromVector(0, 0, turn), r);
		}
		else if (GeoProjection.TryParseEpsg(placement.Crs, out var a) && GeoProjection.TryParseEpsg(reference.Crs, out var b) && a != b) return null;
		return new() { R = [.. r], T = [e - origin[0], n - origin[1], t[2] - origin[2]], S = scale };
	}

	static LayerPlacement ToPlacement(Pose pose, Subject subject, AlignmentReference reference, double[] origin) => new()
	{
		Crs = reference.Crs, PivotSource = [.. subject.Sample.Pivot], Scale = pose.S, Rotation = [.. pose.R],
		PivotTarget = [origin[0] + pose.T[0], origin[1] + pose.T[1], origin[2] + pose.T[2]],
	};

	static SurfaceFit? FitFor(Subject subject, Pose pose, AlignmentReference reference, double[] origin, int samples, float flip, out double area)
	{
		var radius = subject.Radius(pose);
		double e = origin[0] + pose.T[0], n = origin[1] + pose.T[1], margin = 10;
		double[] box = [e - radius - margin, n - radius - margin, e + radius + margin, n + radius + margin];
		var buildings = reference.Sample(false, box, samples);
		area = buildings == null ? 0 : buildings.Area / buildings.Count;
		if (buildings == null) return null;
		var (points, spacing) = samples == QuickSamples ? subject.Quick : subject.Fine;
		return new(points, spacing * pose.S, buildings, reference.Sample(true, box, samples / 4), origin, pose, radius, flip);
	}

	/// <summary>Compares a declared placement with the buildings under it; null when they cannot be recognised there.</summary>
	static LayerAlignment? Check(Subject subject, LayerPlacement declared, Pose known, AlignmentReference reference, double[] origin)
	{
		var fit = FitFor(subject, known, reference, origin, FineSamples, 1, out var area);
		if (fit == null)
			return new() { State = LayerAlignment.Unchecked, Placement = declared, Message = "Placed by its frame file. No loaded building lies within it, so nothing confirms the place." };
		var pose = known.Copy();
		if (!fit.Refine(pose, SurfaceFit.Heading, CheckReaches)) return null;
		var result = Finish(subject, fit, pose, reference, origin, area, out var overlap);
		//A small mesh cannot place itself, but it can still speak for or against a place that is known.
		if (!(result.Found >= MinFound && overlap >= MinArea && result.Residual <= MaxResidual && result.EdgeError <= 2 * MaxEdgeError)) return null;
		SetDeviation(result, subject, known, ToPose(result.Placement!, reference, origin)!);
		//no correction below what the correction itself is worth
		if (result.Deviation <= Math.Max(KeepWithin, 2 * result.EdgeError!.Value))
		{
			result.State = LayerAlignment.Declared;
			result.Placement = declared;
			result.Message = $"The frame file agrees with the buildings to {Metres(result.Deviation!.Value)} at the farthest corner"
				+ (result.EdgeError > MaxEdgeError ? ", as exactly as such a small overlap can tell." : ".");
		}
		else if (result.EdgeError > MaxEdgeError) return null;
		else
		{
			result.State = LayerAlignment.Refined;
			result.Message = $"The frame file is {Metres(result.Deviation!.Value)} off at the farthest corner. The mesh was moved onto the buildings.";
		}
		return result;
	}

	static void SetDeviation(LayerAlignment result, Subject subject, Pose declared, Pose fitted)
	{
		double worst = 0;
		Span<double> a = stackalloc double[3], b = stackalloc double[3];
		foreach (var corner in subject.Corners())
		{
			declared.Apply(corner[0], corner[1], corner[2], a);
			fitted.Apply(corner[0], corner[1], corner[2], b);
			worst = Math.Max(worst, Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2])));
		}
		result.Deviation = worst;
		var turn = Matrix3.Multiply(fitted.R, [declared.R[0], declared.R[3], declared.R[6], declared.R[1], declared.R[4], declared.R[7], declared.R[2], declared.R[5], declared.R[8]]);
		result.DeviationHeading = Math.Atan2(turn[3], turn[0]) * 180 / Math.PI;
	}

	/// <summary>Tries units, up axes, headings and shifts without a starting point. Strongest evidence first.</summary>
	/// <remarks>What the format says about unit and axis only decides what is tried first: exporters get both wrong.</remarks>
	static List<Candidate> Search(Subject subject, Pose? known, double? unit, UpAxis? up, AlignmentReference reference, double[] origin)
	{
		var whole = reference.Sample(false, null, CoarseSamples)!;
		var ground = reference.Sample(true, null, CoarseSamples / 4);
		var referenceExtent = Math.Max(reference.Envelope[3] - reference.Envelope[0], reference.Envelope[4] - reference.Envelope[1]);
		var heights = new HeightMap(whole, ground, origin);

		var readings = new List<(double[] Upright, double Scale)>();
		if (known != null) readings.Add((known.R, known.S));
		else
			foreach (var (scale, _) in Units)
				foreach (var upright in (double[][])(up == UpAxis.Y ? [YUp, ZUp] : [ZUp, YUp]))
					readings.Insert(scale == unit && upright == (up == UpAxis.Y ? YUp : ZUp) ? 0 : readings.Count, (upright, scale));

		var maps = new Dictionary<(double, int), WallMap>();
		var result = new List<Candidate>();
		foreach (var (upright, scale) in readings)
		{
			var pose = new Pose { R = upright, S = scale };
			double extent = 2 * subject.Radius(pose), height = 0;
			for (int k = 0; k < 3; ++k) height += 2 * scale * Math.Abs(upright[6 + k]) * subject.Half[k];
			if (extent is < MinExtent or > MaxExtent || height > MaxHeight) continue;
			//in steps, so that units of similar size share a map
			var span = 1536 * Math.Pow(2, Math.Ceiling(2 * Math.Log2(Math.Max(1, (referenceExtent + 1.42 * extent) / 1536))) / 2);
			var size = extent < LargeExtent ? 1024 : 512;
			if (!maps.TryGetValue((span, size), out var map)) maps[(span, size)] = map = new(whole, span, size);
			var walls = new WallMap.Walls(subject.Sample, upright, scale);
			if (walls.Points.Count < 200) continue;

			var starts = Coarse(map, walls, 0.5 * extent);
			var tried = new Candidate?[starts.Count];
			Parallel.For(0, starts.Count, i =>
			{
				var (_, yaw, x, y) = starts[i];
				var start = new Pose { S = scale, R = Matrix3.Multiply(Matrix3.FromVector(0, 0, yaw), upright) };
				start.T = [whole.Pivot[0] - origin[0] + x, whole.Pivot[1] - origin[1] + y, 0];
				start.T[2] = heights.Lift(subject.Sample, start);
				tried[i] = Quick(subject, start.Copy(), upright, scale, 1, reference, origin);
				//triangles may be wound the other way round throughout
				if (!(tried[i]?.Found >= MinFound) && Quick(subject, start, upright, scale, -1, reference, origin) is { } turned
					&& !(tried[i]?.Evidence >= turned.Evidence)) tried[i] = turned;
			});
			foreach (var candidate in tried)
				if (candidate != null) result.Add(candidate);
			//no other size or axis can show half of the buildings as well
			if (result.Exists(c => c.Found >= 0.5 && c.Evidence >= 1000)) break;
		}
		result.Sort((a, b) => b.Evidence.CompareTo(a.Evidence));
		return result;
	}

	static List<(double Score, double Yaw, double X, double Y)> Coarse(WallMap map, WallMap.Walls walls, double radius)
	{
		map.Prepare(walls);
		//each thread keeps up to 8 MB of its own
		var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 2, 1, 16) };
		//between two headings the source's edge moves by four pixels
		const int Finer = 8;
		var turns = (int)Math.Ceiling(2 * Math.PI / Math.Min(4 * map.Cell / radius, 0.09));
		var step = 2 * Math.PI / turns;
		var perYaw = new List<(double Score, double Yaw, double X, double Y)>[turns];
		Parallel.For(0, turns, parallel, i => perYaw[i] = map.Match(walls, i * step, PeaksPerYaw));
		var best = Distinct(perYaw, 3 * step);

		var finer = new List<(double Score, double Yaw, double X, double Y)>[best.Count * (Finer + 1)];
		Parallel.For(0, finer.Length, parallel, i =>
			finer[i] = map.Match(walls, best[i / (Finer + 1)].Yaw + (i % (Finer + 1) - Finer / 2) * step / Finer, PeaksPerYaw));
		return Distinct(finer, 3 * step);
	}

	static List<(double Score, double Yaw, double X, double Y)> Distinct(List<(double Score, double Yaw, double X, double Y)>[] lists, double angle)
	{
		var all = new List<(double Score, double Yaw, double X, double Y)>();
		foreach (var list in lists) all.AddRange(list);
		all.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Yaw.CompareTo(b.Yaw));
		var result = new List<(double Score, double Yaw, double X, double Y)>();
		foreach (var item in all)
		{
			if (result.Exists(r => Math.Abs(Math.IEEERemainder(r.Yaw - item.Yaw, 2 * Math.PI)) < angle && Math.Abs(r.X - item.X) + Math.Abs(r.Y - item.Y) < 12)) continue;
			result.Add(item);
			if (result.Count == Candidates) break;
		}
		return result;
	}

	static Candidate? Quick(Subject subject, Pose pose, double[] upright, double unit, float flip, AlignmentReference reference, double[] origin)
	{
		var fit = FitFor(subject, pose, reference, origin, QuickSamples, flip, out var area);
		if (fit == null || !fit.Refine(pose, SurfaceFit.Heading, QuickReaches)) return null;
		var (found, _, matched) = fit.Quality(pose, subject.Footprint(pose));
		//how much agrees, times how much of what should agree does
		return new(pose, upright, unit, flip, found, matched * area * found);
	}

	static LayerAlignment Judge(Subject subject, List<Candidate> candidates, AlignmentReference reference, double[] origin)
	{
		const string Remedy = " Drop the mesh together with a frame file that says where it belongs.";
		if (candidates.Count == 0) return Reject("The mesh does not resemble the loaded buildings at any size or heading, or is too small to tell." + Remedy);
		var best = candidates[0];
		var second = candidates.Find(c => !SamePlace(subject, best.Pose, c.Pose));
		var runnerUp = second == null ? 0 : best.Evidence > 0 ? second.Evidence / best.Evidence : 1;

		var pose = best.Pose.Copy();
		var overlap = 0.0;
		var fit = FitFor(subject, pose, reference, origin, FineSamples, best.Flip, out var area);
		var result = fit != null && fit.Refine(pose, SurfaceFit.Heading, FineReaches[..2]) ? Finish(subject, fit, pose, reference, origin, area, out overlap) : null;
		if (result == null) return Reject("The mesh does not hold on to the loaded buildings." + Remedy);
		result.RunnerUp = runnerUp;
		result.Unit = best.Unit;
		result.Up = ReferenceEquals(best.Base, YUp) ? "y" : "z";

		var failure =
			result.Found < MinFound ? $"only {Percent(result.Found)} of the building surfaces under it were found in the mesh"
			: result.Residual > MaxResidual ? $"matching surfaces are {Metres(result.Residual!.Value)} apart"
			: runnerUp > MaxRunnerUp ? "it fits in more than one place about equally well"
			: overlap < MinArea || result.EdgeError is not { } error ? "too little of it overlaps the buildings to fix its place"
			: error > MaxEdgeError ? $"its far edge could be {Metres(error)} off"
			: null;
		if (failure != null)
		{
			result.State = LayerAlignment.Rejected;
			result.Placement = null;
			result.Message = $"No reliable place found: {failure}." + Remedy;
			return result;
		}
		result.State = LayerAlignment.Fitted;
		result.Message = $"Placed on the buildings, read in {UnitName(best.Unit)}. Expected error {Metres(result.EdgeError!.Value)} at the farthest corner.";
		return result;
	}

	/// <summary>A number that could not be computed counts as missing: every limit would let NaN pass, and JSON cannot carry it.</summary>
	static double? Finite(double value) => double.IsFinite(value) ? value : null;

	static string Percent(double? share) => $"{(100 * (share ?? 0)).ToString("0", CultureInfo.InvariantCulture)} %";
	static string UnitName(double scale) => Array.Find(Units, u => u.Scale == scale).Name ?? "its declared unit";

	static bool SamePlace(Subject subject, Pose a, Pose b)
	{
		Span<double> p = stackalloc double[3], q = stackalloc double[3];
		foreach (var corner in subject.Corners())
		{
			a.Apply(corner[0], corner[1], corner[2], p);
			b.Apply(corner[0], corner[1], corner[2], q);
			if (Math.Abs(p[0] - q[0]) + Math.Abs(p[1] - q[1]) + Math.Abs(p[2] - q[2]) > 5) return false;
		}
		return true;
	}

	/// <summary>The last, tightest part of a fit and the numbers that judge it.</summary>
	/// <param name="overlap">Square metres of building surface that were found in the source.</param>
	static LayerAlignment Finish(Subject subject, SurfaceFit fit, Pose pose, AlignmentReference reference, double[] origin, double area, out double overlap)
	{
		overlap = 0;
		var result = new LayerAlignment();
		if (!fit.Refine(pose, SurfaceFit.Heading, FineReaches)) return result;
		var estimate = fit.Estimated(pose, SurfaceFit.Heading);
		var footprint = subject.Footprint(pose);
		var disputed = 0.0;
		if (estimate != null)
			foreach (var free in (bool[][])[SurfaceFit.Tilt, SurfaceFit.TiltAndScale])
			{
				var other = pose.Copy();
				if (!fit.Refine(other, free, WideReaches) || fit.Estimated(other, free) is not { } more) continue;
				//Used when it moves the edge by more than it could be wrong and the surfaces agree better for it. A roof edge
				//or a bay the city model leaves out looks like a wrong scale too, but giving in to it improves nothing. What
				//is not used still counts as doubt, unless it fits worse.
				double moved = 0, doubt = 0;
				Span<double> a = stackalloc double[3], b = stackalloc double[3];
				foreach (var corner in subject.Corners())
				{
					pose.Apply(corner[0], corner[1], corner[2], a);
					other.Apply(corner[0], corner[1], corner[2], b);
					moved = Math.Max(moved, Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]) + (a[2] - b[2]) * (a[2] - b[2])));
					doubt = Math.Max(doubt, more.At(b[0] - other.T[0], b[1] - other.T[1], b[2] - other.T[2]));
				}
				var change = Mismatch(other) / Mismatch(pose);
				if (!(change < 0.95) || moved < 3 * Math.Sqrt(doubt * doubt + SurfaceFit.BuildingError * SurfaceFit.BuildingError))
				{
					if (change < 1.01) disputed = Math.Max(disputed, moved);
					continue;
				}
				pose = other;
				estimate = more;
				disputed = 0;
			}

		double Mismatch(Pose pose)
		{
			var (found, median, _) = fit.Quality(pose, footprint);
			return median / Math.Max(found, 0.01);
		}

		var (found, median, matched) = fit.Quality(pose, footprint);
		result.Found = Finite(found) ?? 0;
		result.Residual = Finite(median);
		result.Placement = ToPlacement(pose, subject, reference, origin);
		if (estimate != null)
		{
			double error = 0, drift = 0;
			Span<double> at = stackalloc double[3];
			foreach (var corner in subject.Corners())
			{
				pose.Apply(corner[0], corner[1], corner[2], at);
				error = Math.Max(error, estimate.At(at[0] - pose.T[0], at[1] - pose.T[1], at[2] - pose.T[2]));
			}
			foreach (var cell in estimate.Cells)
				if (SurfaceFit.Drift(cell) is { } d) drift = Math.Max(drift, Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]));
			result.EdgeError = Finite(Math.Sqrt(error * error + ReferenceBias * ReferenceBias + 0.25 * disputed * disputed));
			result.Drift = Finite(drift);
		}
		overlap = matched * area;
		return result;
	}

	/// <summary>Heights of the reference's upward surfaces, for finding how far a source has to be lifted.</summary>
	sealed class HeightMap
	{
		const double Square = 2.0, Step = 0.25;
		readonly Dictionary<(int, int), List<float>> Levels = [];

		public HeightMap(SurfaceSample buildings, SurfaceSample? terrain, double[] origin)
		{
			foreach (var sample in (SurfaceSample?[])[buildings, terrain])
				for (int i = 0; i < (sample?.Points.Length ?? 0); i += 3)
				{
					if (sample!.Normals[i + 2] < 0.8f) continue;
					Add(Levels, sample.Points[i] + sample.Pivot[0] - origin[0], sample.Points[i + 1] + sample.Pivot[1] - origin[1], sample.Points[i + 2] + sample.Pivot[2] - origin[2]);
				}
		}

		static void Add(Dictionary<(int, int), List<float>> levels, double x, double y, double z)
		{
			var key = ((int)Math.Floor(x / Square), (int)Math.Floor(y / Square));
			if (!levels.TryGetValue(key, out var list)) levels[key] = list = [];
			foreach (var level in list)
				if (Math.Abs(level - z) < 0.5) return;
			list.Add((float)z);
		}

		/// <summary>The lift most upward surfaces agree on, of a source whose place on the map is known.</summary>
		public double Lift(SurfaceSample sample, Pose pose)
		{
			var levels = new Dictionary<(int, int), List<float>>();
			Span<double> at = stackalloc double[3];
			var r = pose.R;
			for (int i = 0; i < sample.Points.Length; i += 3 * (1 + sample.Count / 200_000))
			{
				if (Math.Abs(r[6] * sample.Normals[i] + r[7] * sample.Normals[i + 1] + r[8] * sample.Normals[i + 2]) < 0.8) continue;
				pose.Apply(sample.Points[i], sample.Points[i + 1], sample.Points[i + 2], at);
				if (Levels.ContainsKey(((int)Math.Floor(at[0] / Square), (int)Math.Floor(at[1] / Square)))) Add(levels, at[0], at[1], at[2]);
			}
			var votes = new Dictionary<int, int>();
			foreach (var (key, list) in levels)
				foreach (var level in list)
					foreach (var other in Levels[key])
					{
						var vote = (int)Math.Round((other - level) / Step);
						for (int spread = -1; spread <= 1; ++spread)
							votes[vote + spread] = votes.GetValueOrDefault(vote + spread) + (spread == 0 ? 2 : 1);
					}
			int best = 0, most = 0;
			foreach (var (vote, count) in votes)
				if (count > most || (count == most && vote < best)) (best, most) = (vote, count);
			return best * Step;
		}
	}
}
