using System;
using System.Collections.Generic;
using System.IO;

namespace Agro;

public sealed class FacadeShape
{
	public double MinX { get; set; }
	public double MaxX { get; set; }
	public double PlaneZ { get; set; }
}

public sealed class FacadeAlignmentBuildings
{
	public string? Hash { get; set; }
	public string[]? Ids { get; set; }
}

public sealed class FacadeAlignmentRequest
{
	public string[]? Hashes { get; set; }
	public FacadeShape? Facade { get; set; }
	public double? Latitude { get; set; }
	public double? Longitude { get; set; }
	public double? Facing { get; set; }
	public FacadeAlignmentBuildings[]? Buildings { get; set; }
}

public sealed class FacadeAlignmentResult
{
	public GeoReferenceRequest GeoReference { get; set; } = new();
	public string LayerHash { get; set; } = "";
	public string BuildingId { get; set; } = "";
	public double WallFacing { get; set; }
	public double WallLength { get; set; }
	public double FacadeWidth { get; set; }
	public double GapStart { get; set; }
	public double GapEnd { get; set; }
	public double PlaneDeviation { get; set; }
	public double GroundHeight { get; set; }
	public double? HintDistance { get; set; }
	public double? HintAlong { get; set; }
	public double? FacingError { get; set; }
	public double? Latitude { get; set; }
	public double? Longitude { get; set; }
}

public static class FacadeAlignment
{
	public const double SearchRadius = 40.0;
	const double AngleTolerance = 4.0;
	const double PlaneTolerance = 0.75;
	const double RunGap = 0.5;

	readonly struct Wall(int dataset, int item, int first, double ce, double cn, double ne, double nn, double area)
	{
		public readonly int Dataset = dataset, Item = item, First = first;
		public readonly double CE = ce, CN = cn, NE = ne, NN = nn, Area = area;
	}

	sealed class Run
	{
		public double Start, End;
		public readonly List<int> Members = [];
		public double Length => End - Start;
	}

	public static FacadeAlignmentResult Align(IReadOnlyList<EnvironmentDataset> datasets, FacadeAlignmentRequest request)
	{
		var facade = request.Facade ?? throw new InvalidDataException("The request does not describe the facade model.");
		var width = facade.MaxX - facade.MinX;
		if (!(width > 0.5)) throw new InvalidDataException("The facade model is less than half a metre wide.");
		if (datasets.Count == 0) throw new InvalidDataException("No building layer is loaded.");

		var epsg = 0;
		string? crs = null;
		foreach (var d in datasets)
			if (d.Epsg != 0) { epsg = d.Epsg; crs = d.Crs; break; }
		crs ??= datasets[0].Crs;

		var marked = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
		foreach (var b in request.Buildings ?? [])
			if (!string.IsNullOrEmpty(b.Hash) && b.Ids?.Length > 0)
				marked[b.Hash] = new HashSet<string>(b.Ids, StringComparer.Ordinal);

		bool hasHint = request.Latitude.HasValue && request.Longitude.HasValue;
		double hintE = 0, hintN = 0;
		if (hasHint)
		{
			if (epsg == 0 || !GeoProjection.TryFromWgs84(epsg, request.Latitude!.Value, request.Longitude!.Value, 0.0, out hintE, out hintN))
				throw new InvalidDataException("The buildings are in a coordinate system the server cannot place a latitude and longitude in.");
		}
		else if (marked.Count == 0)
			throw new InvalidDataException("Give a reference position or mark the facade building.");

		var walls = CollectWalls(datasets, marked, hasHint, hintE, hintN);
		if (walls.Count == 0)
			throw new InvalidDataException(marked.Count > 0
				? "The marked facade building has no vertical walls."
				: $"No building wall lies within {SearchRadius:F0} m of the reference position.");

		var facing = request.Facing;
		Run? bestRun = null;
		double bestScore = double.MaxValue, bestE = 0, bestN = 0, bestD = 0;
		foreach (var run in Runs(datasets, walls))
		{
			Plane(walls, run.Members, out var ne, out var nn, out var d);
			var facingError = facing.HasValue ? Math.Abs(AngleDifference(Bearing(ne, nn), facing.Value)) : 0.0;
			if (facingError > 60.0) continue;
			Span(datasets, walls, run, -nn, ne);
			double score;
			if (hasHint)
			{
				var sh = hintE * -nn + hintN * ne;
				var outside = sh < run.Start ? run.Start - sh : sh > run.End ? sh - run.End : 0.0;
				score = NearestOffset(datasets, walls, run, -nn, ne, hintE, hintN, sh) + outside;
			}
			else
				score = -0.001 * run.Length;
			score += 0.5 * Math.Max(0.0, width - run.Length) + facingError / 10.0;
			if (score < bestScore)
			{
				bestScore = score;
				bestRun = run;
				bestE = ne; bestN = nn; bestD = d;
			}
		}
		if (bestRun == null)
			throw new InvalidDataException("No wall faces the given direction within 60 degrees.");

		double ue = 0, un = 0, s0 = 0, start = 0, end = 0;
		var span = new List<int>();
		for (int pass = 0; pass < 2; ++pass)
		{
			ue = -bestN; un = bestE;
			Span(datasets, walls, bestRun, ue, un);
			start = bestRun.Start;
			end = bestRun.End;
			var length = end - start;
			var centre = hasHint ? hintE * ue + hintN * un : 0.5 * (start + end);
			s0 = length >= width ? Math.Clamp(centre - 0.5 * width, start, end - width) : 0.5 * (start + end) - 0.5 * width;

			span.Clear();
			foreach (var w in bestRun.Members)
			{
				Extent(datasets, walls[w], ue, un, out var a, out var b);
				if (Math.Min(b, s0 + width) - Math.Max(a, s0) > 0.0) span.Add(w);
			}
			if (span.Count == 0) span.AddRange(bestRun.Members);
			if (pass == 0) Plane(walls, span, out bestE, out bestN, out bestD);
		}

		var ground = double.MaxValue;
		double deviation = 0, total = 0;
		var areas = new Dictionary<(int, int), double>();
		foreach (var w in span)
		{
			var wall = walls[w];
			var ds = datasets[wall.Dataset];
			for (int k = 0; k < 3; ++k)
				ground = Math.Min(ground, ds.Positions[3 * ds.Indices[wall.First + k] + 2]);
			var off = wall.CE * bestE + wall.CN * bestN - bestD;
			deviation += wall.Area * off * off;
			total += wall.Area;
			areas[(wall.Dataset, wall.Item)] = areas.GetValueOrDefault((wall.Dataset, wall.Item)) + wall.Area;
		}
		var owner = (0, 0);
		var ownerArea = -1.0;
		foreach (var (key, area) in areas)
			if (area > ownerArea) { ownerArea = area; owner = key; }

		var along = s0 - facade.MinX;
		var originE = ue * along + bestE * bestD - bestE * facade.PlaneZ;
		var originN = un * along + bestN * bestD - bestN * facade.PlaneZ;
		var wallFacing = Bearing(bestE, bestN);

		var result = new FacadeAlignmentResult
		{
			GeoReference = new GeoReferenceRequest
			{
				Crs = crs,
				OriginE = Math.Round(originE, 3),
				OriginN = Math.Round(originN, 3),
				OriginH = Math.Round(ground, 3),
				Rotation = Math.Round((wallFacing + 180.0) % 360.0, 3),
			},
			LayerHash = datasets[owner.Item1].Hash,
			BuildingId = datasets[owner.Item1].Objects[owner.Item2].Id,
			WallFacing = Math.Round(wallFacing, 2),
			WallLength = Math.Round(end - start, 2),
			FacadeWidth = Math.Round(width, 2),
			GapStart = Math.Round(s0 - start, 2),
			GapEnd = Math.Round(end - (s0 + width), 2),
			PlaneDeviation = Math.Round(total > 0 ? Math.Sqrt(deviation / total) : 0.0, 3),
			GroundHeight = Math.Round(ground, 3),
		};
		if (hasHint)
		{
			result.HintDistance = Math.Round(hintE * bestE + hintN * bestN - bestD, 2);
			result.HintAlong = Math.Round(facade.MinX + hintE * ue + hintN * un - s0, 2);
		}
		if (facing.HasValue) result.FacingError = Math.Round(AngleDifference(wallFacing, facing.Value), 2);
		if (epsg != 0 && GeoProjection.TryToWgs84(epsg, originE, originN, ground, out var lat, out var lon))
		{
			result.Latitude = Math.Round(lat, 8);
			result.Longitude = Math.Round(lon, 8);
		}
		return result;
	}

	static List<Wall> CollectWalls(IReadOnlyList<EnvironmentDataset> datasets, Dictionary<string, HashSet<string>> marked,
		bool hasHint, double hintE, double hintN)
	{
		var walls = new List<Wall>();
		for (int di = 0; di < datasets.Count; ++di)
		{
			var ds = datasets[di];
			var ids = marked.GetValueOrDefault(ds.Hash);
			if (marked.Count > 0 && ids == null) continue;
			var p = ds.Positions;
			for (int oi = 0; oi < ds.Objects.Length; ++oi)
			{
				var item = ds.Objects[oi];
				if (ids != null)
				{
					if (!ids.Contains(item.Id)) continue;
				}
				else
				{
					var near = false;
					for (int v = item.VertexFirst; v < item.VertexFirst + item.VertexCount && !near; ++v)
					{
						var de = p[3 * v] - hintE;
						var dn = p[3 * v + 1] - hintN;
						near = de * de + dn * dn <= SearchRadius * SearchRadius;
					}
					if (!near) continue;
				}

				var last = item.IndexFirst + item.IndexCounts[0];
				for (int i = item.IndexFirst; i + 2 < last; i += 3)
				{
					int a = 3 * ds.Indices[i], b = 3 * ds.Indices[i + 1], c = 3 * ds.Indices[i + 2];
					double e1 = p[b] - p[a], n1 = p[b + 1] - p[a + 1], h1 = p[b + 2] - p[a + 2];
					double e2 = p[c] - p[a], n2 = p[c + 1] - p[a + 1], h2 = p[c + 2] - p[a + 2];
					var ne = n1 * h2 - h1 * n2;
					var nn = h1 * e2 - e1 * h2;
					var nh = e1 * n2 - n1 * e2;
					var horizontal = Math.Sqrt(ne * ne + nn * nn);
					var full = Math.Sqrt(ne * ne + nn * nn + nh * nh);
					if (full < 0.02 || horizontal < 0.95 * full) continue;
					walls.Add(new Wall(di, oi, i,
						(p[a] + p[b] + p[c]) / 3.0, (p[a + 1] + p[b + 1] + p[c + 1]) / 3.0,
						ne / horizontal, nn / horizontal, 0.5 * full));
				}
			}
		}
		return walls;
	}

	static void Plane(List<Wall> walls, List<int> members, out double ne, out double nn, out double d)
	{
		double se = 0, sn = 0, area = 0;
		foreach (var m in members) { se += walls[m].NE * walls[m].Area; sn += walls[m].NN * walls[m].Area; area += walls[m].Area; }
		var length = Math.Sqrt(se * se + sn * sn);
		ne = se / length;
		nn = sn / length;
		d = 0;
		foreach (var m in members) d += (walls[m].CE * ne + walls[m].CN * nn) * walls[m].Area;
		d /= area;
	}

	static List<Run> Runs(IReadOnlyList<EnvironmentDataset> datasets, List<Wall> walls)
	{
		var count = walls.Count;
		var low = new double[count];
		var high = new double[count];
		var reach = new double[count];
		for (int i = 0; i < count; ++i)
		{
			Extent(datasets, walls[i], -walls[i].NN, walls[i].NE, out low[i], out high[i]);
			reach[i] = 0.5 * (high[i] - low[i]);
		}

		var parent = new int[count];
		for (int i = 0; i < count; ++i) parent[i] = i;
		int Find(int x)
		{
			while (parent[x] != x) x = parent[x] = parent[parent[x]];
			return x;
		}

		var cosTolerance = Math.Cos(AngleTolerance * Math.PI / 180.0);
		for (int i = 0; i < count; ++i)
		{
			var wi = walls[i];
			double ue = -wi.NN, un = wi.NE;
			for (int j = i + 1; j < count; ++j)
			{
				var wj = walls[j];
				double de = wj.CE - wi.CE, dn = wj.CN - wi.CN;
				var limit = reach[i] + reach[j] + RunGap + PlaneTolerance;
				if (de * de + dn * dn > limit * limit) continue;
				if (wi.NE * wj.NE + wi.NN * wj.NN < cosTolerance) continue;
				if (Math.Abs(de * wi.NE + dn * wi.NN) > PlaneTolerance) continue;
				Extent(datasets, wj, ue, un, out var a, out var b);
				var centre = wi.CE * ue + wi.CN * un;
				if (a > centre + reach[i] + RunGap || b < centre - reach[i] - RunGap) continue;
				parent[Find(j)] = Find(i);
			}
		}

		var byRoot = new Dictionary<int, Run>();
		var runs = new List<Run>();
		for (int i = 0; i < count; ++i)
		{
			var root = Find(i);
			if (!byRoot.TryGetValue(root, out var run))
			{
				run = new Run();
				byRoot[root] = run;
				runs.Add(run);
			}
			run.Members.Add(i);
		}
		return runs;
	}

	static void Span(IReadOnlyList<EnvironmentDataset> datasets, List<Wall> walls, Run run, double ue, double un)
	{
		run.Start = double.MaxValue;
		run.End = double.MinValue;
		foreach (var m in run.Members)
		{
			Extent(datasets, walls[m], ue, un, out var a, out var b);
			run.Start = Math.Min(run.Start, a);
			run.End = Math.Max(run.End, b);
		}
	}

	static double NearestOffset(IReadOnlyList<EnvironmentDataset> datasets, List<Wall> walls, Run run, double ue, double un,
		double hintE, double hintN, double along)
	{
		var best = double.MaxValue;
		var offset = double.MaxValue;
		foreach (var m in run.Members)
		{
			var w = walls[m];
			Extent(datasets, w, ue, un, out var a, out var b);
			var gap = along < a ? a - along : along > b ? along - b : 0.0;
			if (gap < best)
			{
				best = gap;
				offset = Math.Abs((hintE - w.CE) * w.NE + (hintN - w.CN) * w.NN);
			}
		}
		return offset;
	}

	static void Extent(IReadOnlyList<EnvironmentDataset> datasets, in Wall wall, double ue, double un, out double min, out double max)
	{
		var ds = datasets[wall.Dataset];
		min = double.MaxValue;
		max = double.MinValue;
		for (int k = 0; k < 3; ++k)
		{
			var v = 3 * ds.Indices[wall.First + k];
			var s = ds.Positions[v] * ue + ds.Positions[v + 1] * un;
			min = Math.Min(min, s);
			max = Math.Max(max, s);
		}
	}

	static double Bearing(double e, double n) => (Math.Atan2(e, n) * 180.0 / Math.PI + 360.0) % 360.0;

	static double AngleDifference(double a, double b) => ((a - b) % 360.0 + 540.0) % 360.0 - 180.0;
}
