using System;
using System.Collections.Generic;
using System.IO;

namespace Agro;

public sealed class FacadeShape
{
	public double MinX { get; set; }
	public double MaxX { get; set; }
	public double PlaneZ { get; set; }
	/// <summary>The rest of the model's box, needed only for <see cref="FacadeAlignmentResult.Cutout"/>.</summary>
	public double? MinY { get; set; }
	public double? MaxY { get; set; }
	public double? MinZ { get; set; }
	public double? MaxZ { get; set; }
}

public sealed class FacadeAlignmentBuildings
{
	public string? Hash { get; set; }
	public string[]? Ids { get; set; }
}

public sealed class FacadeAlignmentRequest
{
	public string[]? Hashes { get; set; }
	/// <summary>Terrain layers, for the height of the street at the wall. Optional.</summary>
	public string[]? Terrain { get; set; }
	/// <summary>The part of the terrain that is loaded.</summary>
	public double[]? Extent { get; set; }
	public FacadeShape? Facade { get; set; }
	public double? Latitude { get; set; }
	public double? Longitude { get; set; }
	/// <summary>The position in the buildings' own coordinates, used when there is no latitude and longitude.</summary>
	public double? Easting { get; set; }
	public double? Northing { get; set; }
	public double? Facing { get; set; }
	public FacadeAlignmentBuildings[]? Buildings { get; set; }
	/// <summary>The scene's coordinate system. Buildings in another one are converted.</summary>
	public string? Crs { get; set; }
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
	/// <summary>Lowest point of the wall in the city model.</summary>
	public double GroundHeight { get; set; }
	/// <summary>Terrain in front of the wall, which is used for the height when it is loaded.</summary>
	public double? TerrainHeight { get; set; }
	/// <summary>How far the two and the terrain along the wall disagree, metres. Null without terrain.</summary>
	public double? HeightUncertainty { get; set; }
	/// <summary>Standard error of <see cref="WallFacing"/>, degrees: a real front is not one plane.</summary>
	public double FacingUncertainty { get; set; }
	/// <summary>What that error amounts to for a building 300 m away, metres.</summary>
	public double OffsetAt300 { get; set; }
	/// <summary>Median height of the wall's top above the street over the model's width.</summary>
	public double WallTop { get; set; }
	/// <summary>Length of the piece of wall the model most likely depicts, between building ends and steps in the roof
	/// line. Null when no such piece has about the model's width.</summary>
	public double? TargetWidth { get; set; }
	/// <summary>The model's size would have to change by this factor to fill it.</summary>
	public double? SizeFactor { get; set; }
	/// <summary>The space the model fills, to be taken out of the city model.</summary>
	public LayerCutout? Cutout { get; set; }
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
	/// <summary>A change of the wall's top that marks the end of a house or of a part of it, metres.</summary>
	const double RoofStep = 0.3;
	/// <summary>Largest correction of the model's size. Beyond it the model shows something else.</summary>
	public const double MinSizeFactor = 0.8, MaxSizeFactor = 1.25;
	/// <summary>How far the city model's wall is searched behind and in front of the facade model, metres.</summary>
	const double CutBehind = 0.5, CutInFront = 0.5;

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

	public static FacadeAlignmentResult Align(IReadOnlyList<EnvironmentDataset> datasets, FacadeAlignmentRequest request, GroundModel? terrain = null)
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
		else if (request.Easting is { } easting && request.Northing is { } northing && double.IsFinite(easting + northing))
			(hasHint, hintE, hintN) = (true, easting, northing);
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

		var fromScan = false;
		foreach (var w in bestRun.Members) fromScan |= datasets[walls[w].Dataset].Report?.Reconstruction != null;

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
			if (pass > 0) break;
			Plane(walls, span, out bestE, out bestN, out bestD);
			if (fromScan) AlongSurface(datasets, walls, span, ue, un, s0, width, ref bestE, ref bestN, out bestD);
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

		var facingUncertainty = FacingError(datasets, walls, span, ue, un, s0, width, fromScan);
		var (wallTop, target) = Target(datasets, walls, bestRun, ue, un, s0, width);
		var (street, streetSpread) = Street(terrain, ue, un, bestE, bestN, bestD, s0, width);
		var height = street ?? ground;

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
				OriginH = Math.Round(height, 3),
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
			TerrainHeight = street.HasValue ? Math.Round(street.Value, 3) : null,
			HeightUncertainty = street.HasValue ? Math.Round(Math.Max(streetSpread, Math.Abs(street.Value - ground)), 2) : null,
			FacingUncertainty = Math.Round(facingUncertainty, 2),
			OffsetAt300 = Math.Round(300.0 * Math.Sin(facingUncertainty * Math.PI / 180.0), 2),
			WallTop = Math.Round(wallTop - height, 2),
			TargetWidth = target.HasValue ? Math.Round(target.Value, 2) : null,
			SizeFactor = target.HasValue ? Math.Round(target.Value / width, 4) : null,
		};
		if (facade.MinY < facade.MaxY && facade.MinZ < facade.MaxZ)
		{
			double back = Math.Min(facade.MinZ.Value, facade.PlaneZ - CutBehind), front = facade.MaxZ.Value + CutInFront;
			double x = 0.5 * (facade.MinX + facade.MaxX), z = 0.5 * (back + front);
			result.Cutout = new LayerCutout
			{
				E = Math.Round(originE + ue * x + bestE * z, 3), N = Math.Round(originN + un * x + bestN * z, 3), Bearing = Math.Round(wallFacing, 3),
				Width = Math.Round(width, 3), Depth = Math.Round(front - back, 3),
				Bottom = Math.Round(height + facade.MinY.Value, 3), Top = Math.Round(height + facade.MaxY.Value, 3),
			};
		}
		if (hasHint)
		{
			result.HintDistance = Math.Round(hintE * bestE + hintN * bestN - bestD, 2);
			result.HintAlong = Math.Round(facade.MinX + hintE * ue + hintN * un - s0, 2);
		}
		if (facing.HasValue) result.FacingError = Math.Round(AngleDifference(wallFacing, facing.Value), 2);
		if (epsg != 0 && GeoProjection.TryToWgs84(epsg, originE, originN, height, out var lat, out var lon))
		{
			result.Latitude = Math.Round(lat, 8);
			result.Longitude = Math.Round(lon, 8);
		}
		return result;
	}

	/// <summary>
	/// How far the wall's direction can be trusted, degrees: what leaving out a fifth of the wall at a time changes, and
	/// how far the direction the surfaces face differs from the line they stand on. On a scan the wall was fitted to that
	/// line, so only the first counts, for the line.
	/// </summary>
	static double FacingError(IReadOnlyList<EnvironmentDataset> datasets, List<Wall> walls, List<int> span, double ue, double un, double start, double width, bool fromScan)
	{
		const int Parts = 5;
		//sums per part: weighted normal, and the moments of a line through the offsets
		var sums = new double[Parts + 1, 7];
		foreach (var w in span)
		{
			var wall = walls[w];
			Extent(datasets, wall, ue, un, out var a, out var b);
			double low = Math.Max(a, start), high = Math.Min(b, start + width);
			if (high <= low || b <= a) continue;
			var area = wall.Area * (high - low) / (b - a);
			double centre = 0.5 * (low + high) - start, off = wall.CE * un - wall.CN * ue;
			var turn = Math.Atan2(wall.NE * ue + wall.NN * un, wall.NE * un - wall.NN * ue);
			//the triangle's centroid stands for its offset, at its own place along the wall
			var at = wall.CE * ue + wall.CN * un - start;
			var part = Math.Clamp((int)(Parts * centre / width), 0, Parts - 1);
			double[] values = [area, area * turn, area * at, area * off, area * at * at, area * at * off, 0];
			for (int k = 0; k < values.Length; ++k) { sums[part, k] += values[k]; sums[Parts, k] += values[k]; }
		}
		double total = sums[Parts, 0];
		if (!(total > 0)) return 0;
		var mean = fromScan ? Turn(-1) : sums[Parts, 1] / total;

		//offsets that grow along the wall mean it is turned the other way than its normals say
		double Turn(int without)
		{
			double Sum(int k) => sums[Parts, k] - (without < 0 ? 0 : sums[without, k]);
			double area = Sum(0), spread = Sum(4) / area - Math.Pow(Sum(2) / area, 2);
			return Math.Atan(spread > 0.01 ? (Sum(5) / area - Sum(2) * Sum(3) / (area * area)) / spread : 0.0);
		}

		double variance = 0;
		int used = 0;
		for (int i = 0; i < Parts; ++i)
		{
			var rest = total - sums[i, 0];
			if (sums[i, 0] <= 0 || rest <= 0) continue;
			var change = (fromScan ? Turn(i) : (sums[Parts, 1] - sums[i, 1]) / rest) - mean;
			variance += change * change;
			++used;
		}
		if (used > 1) variance *= (used - 1.0) / used;

		var differs = fromScan ? 0 : Turn(-1) + mean;
		return Math.Sqrt(variance + differs * differs) * 180.0 / Math.PI;
	}

	/// <summary>
	/// The height of the wall's top over the model's width, and the length of the piece of wall the model most likely
	/// shows: pieces end where the building ends or the roof line steps.
	/// </summary>
	static (double Top, double? Width) Target(IReadOnlyList<EnvironmentDataset> datasets, List<Wall> walls, Run run, double ue, double un, double start, double width)
	{
		const double Step = 0.1;
		var tops = new double[(int)Math.Ceiling((run.End - run.Start) / Step) + 1];
		Array.Fill(tops, double.MinValue);
		foreach (var w in run.Members)
		{
			var ds = datasets[walls[w].Dataset];
			var top = double.MinValue;
			for (int k = 0; k < 3; ++k) top = Math.Max(top, ds.Positions[3 * ds.Indices[walls[w].First + k] + 2]);
			Extent(datasets, walls[w], ue, un, out var a, out var b);
			for (int i = Math.Max(0, (int)Math.Ceiling((a - run.Start) / Step)); i < tops.Length && run.Start + i * Step <= b; ++i)
				tops[i] = Math.Max(tops[i], top);
		}

		var breaks = new List<double> { run.Start };
		var under = new List<double>();
		for (int i = 0; i < tops.Length; ++i)
		{
			var at = run.Start + i * Step;
			if (i > 0 && Math.Abs(tops[i] - tops[i - 1]) > RoofStep) breaks.Add(at - 0.5 * Step);
			if (at >= start && at <= start + width && tops[i] > double.MinValue) under.Add(tops[i]);
		}
		breaks.Add(run.End);
		under.Sort();

		double? best = null;
		var off = double.MaxValue;
		foreach (var a in breaks)
			foreach (var b in breaks)
			{
				if (b - a < MinSizeFactor * width || b - a > MaxSizeFactor * width) continue;
				var distance = Math.Abs(a - start) + Math.Abs(b - start - width);
				if (distance < off) { off = distance; best = b - a; }
			}
		return (under.Count > 0 ? under[under.Count / 2] : 0.0, off <= (MaxSizeFactor - 1.0) * width ? best : null);
	}

	/// <summary>Median height of the terrain just in front of the wall, and half of what it varies along it.</summary>
	static (double? Height, double Spread) Street(GroundModel? terrain, double ue, double un, double ne, double nn, double d, double start, double width)
	{
		if (terrain is not { HasTerrain: true }) return (null, 0);
		const double InFront = 0.5;
		var heights = new List<double>();
		for (double s = start; s <= start + width; s += 0.5)
			if (terrain.TryTerrain(ue * s + ne * (d + InFront), un * s + nn * (d + InFront), out var h)) heights.Add(h);
		//only a terrain that covers most of the wall says something about it
		if (heights.Count < width) return (null, 0);
		heights.Sort();
		return (heights[heights.Count / 2], 0.5 * (heights[(int)(0.9 * (heights.Count - 1))] - heights[(int)(0.1 * (heights.Count - 1))]));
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

	/// <summary>
	/// Turns the plane into the line the surfaces stand on, over the model's width: <paramref name="width"/> metres from
	/// <paramref name="start"/> on, along the direction (<paramref name="re"/>, <paramref name="rn"/>).
	/// </summary>
	/// <remarks>
	/// A front steps in and out by centimetres. A city model draws every step, and its walls face the way the front does. A
	/// scan joins the steps to longer walls, whose own directions follow the steps they happen to cover: on FAV11 0.6
	/// degrees off, where the line through them is within 0.03 on simulated scans and 0.23 on a real one.
	/// </remarks>
	static void AlongSurface(IReadOnlyList<EnvironmentDataset> datasets, List<Wall> walls, List<int> span, double re, double rn, double start, double width, ref double ne, ref double nn, out double d)
	{
		double ue = -nn, un = ne;
		//offsets are taken from the middle of the first wall, or the squares would lose their digits
		double e0 = walls[span[0]].CE, n0 = walls[span[0]].CN;
		double area = 0, x = 0, y = 0, xx = 0, xy = 0;
		foreach (var w in span)
		{
			var wall = walls[w];
			var ds = datasets[wall.Dataset];
			var middle = wall.CE * re + wall.CN * rn;
			if (middle < start || middle > start + width) continue;
			double sx = 0, sy = 0, sxx = 0, sxy = 0;
			for (int k = 0; k < 3; ++k)
			{
				var v = 3 * ds.Indices[wall.First + k];
				double de = ds.Positions[v] - e0, dn = ds.Positions[v + 1] - n0;
				double along = de * ue + dn * un, off = de * ne + dn * nn;
				sx += along; sy += off; sxx += along * along; sxy += along * off;
			}
			area += wall.Area;
			x += wall.Area * sx / 3; y += wall.Area * sy / 3;
			xx += wall.Area * (sxx + sx * sx) / 12; xy += wall.Area * (sxy + sx * sy) / 12;
		}
		var spread = xx / area - x / area * (x / area);
		//a wall of a metre says nothing about its direction
		if (spread > 1)
		{
			var turn = Math.Atan((xy / area - x / area * (y / area)) / spread);
			double cos = Math.Cos(turn), sin = Math.Sin(turn);
			(ne, nn) = (cos * ne - sin * ue, cos * nn - sin * un);
		}
		d = area > 0 ? (e0 + (x * ue + y * un) / area) * ne + (n0 + (x * un - y * ue) / area) * nn : e0 * ne + n0 * nn;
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
		//only walls that come near each other are compared
		var cells = new Dictionary<(int, int), List<int>>();
		for (int j = 0; j < count; ++j)
		{
			double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
			var ds = datasets[walls[j].Dataset];
			for (int k = 0; k < 3; ++k)
			{
				var v = 3 * ds.Indices[walls[j].First + k];
				minE = Math.Min(minE, ds.Positions[v]); maxE = Math.Max(maxE, ds.Positions[v]);
				minN = Math.Min(minN, ds.Positions[v + 1]); maxN = Math.Max(maxN, ds.Positions[v + 1]);
			}
			//half the largest distance at which two walls are joined; within the angle tolerance long ones drift apart
			var margin = 0.5 * (RunGap + PlaneTolerance) + 0.14 * reach[j];
			for (int ce = CellOf(minE - margin); ce <= CellOf(maxE + margin); ++ce)
				for (int cn = CellOf(minN - margin); cn <= CellOf(maxN + margin); ++cn)
				{
					if (!cells.TryGetValue((ce, cn), out var others)) cells[(ce, cn)] = others = [];
					foreach (var i in others)
						if (Find(i) != Find(j) && Joined(i, j)) parent[Find(j)] = Find(i);
					others.Add(j);
				}
		}

		static int CellOf(double x) => (int)Math.Floor(x / 5.0);

		bool Joined(int i, int j)
		{
			Wall wi = walls[i], wj = walls[j];
			double ue = -wi.NN, un = wi.NE;
			double de = wj.CE - wi.CE, dn = wj.CN - wi.CN;
			var limit = reach[i] + reach[j] + RunGap + PlaneTolerance;
			if (de * de + dn * dn > limit * limit) return false;
			if (wi.NE * wj.NE + wi.NN * wj.NN < cosTolerance) return false;
			if (Math.Abs(de * wi.NE + dn * wi.NN) > PlaneTolerance) return false;
			Extent(datasets, wj, ue, un, out var a, out var b);
			var centre = wi.CE * ue + wi.CN * un;
			return a <= centre + reach[i] + RunGap && b >= centre - reach[i] - RunGap;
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
