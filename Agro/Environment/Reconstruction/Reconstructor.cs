using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using AgentsSystem;

namespace Agro;

public sealed class ReconstructionOptions
{
	/// <summary>Min easting, northing, max easting, northing; null for all of the scan, or as much as is possible.</summary>
	public double[]? Extent { get; set; }
	/// <summary>Easting and northing of the point of interest, around which the scan is used in more detail; null for the middle.</summary>
	public double[]? Focus { get; set; }
	/// <summary>The scan's coordinate system where its files do not name it. Overrides what they say.</summary>
	public string? Crs { get; set; }

	/// <exception cref="InvalidDataException">The area is empty or too large, or something is not a number.</exception>
	public void Validate()
	{
		if (Focus != null && (Focus.Length != 2 || !double.IsFinite(Focus[0] + Focus[1]))) throw new InvalidDataException("The point of interest is an easting and a northing.");
		if (!string.IsNullOrWhiteSpace(Crs) && !GeoProjection.TryParseEpsg(Crs, out _)) throw new InvalidDataException($"'{Crs}' is not a coordinate system. Give its EPSG code, for example EPSG:31256.");
		if (Extent == null) return;
		if (Extent.Length != 4 || !(Extent[2] - Extent[0] >= 10 && Extent[3] - Extent[1] >= 10)) throw new InvalidDataException("The area is four numbers: min easting, min northing, max easting, max northing, at least 10 m apart.");
		if (!(Extent[2] - Extent[0] <= ScanArea.MaxSide && Extent[3] - Extent[1] <= ScanArea.MaxSide)) throw new InvalidDataException($"The area is larger than {ScanArea.MaxSide:F0} x {ScanArea.MaxSide:F0} m.");
	}
}

/// <summary>The files of one scan, by what they are for.</summary>
public sealed class ScanFiles
{
	public readonly List<(string Name, string Path)> Clouds = [];
	public readonly Dictionary<string, string> Photos = new(StringComparer.OrdinalIgnoreCase);
	/// <summary>Frame file, coordinate system, and cameras.txt and images.txt as COLMAP writes them.</summary>
	public string? Frame, Prj, Cameras, Images;

	public static ScanFiles Of(IEnumerable<(string Name, string Path)> files)
	{
		var result = new ScanFiles();
		foreach (var (name, path) in files)
			switch (System.IO.Path.GetExtension(name).ToLowerInvariant())
			{
				case ".json": result.Frame = path; break;
				case ".prj": result.Prj = path; break;
				case ".jpg" or ".jpeg" or ".png": result.Photos[System.IO.Path.GetFileName(name)] = path; break;
				case ".txt" when name.EndsWith("cameras.txt", StringComparison.OrdinalIgnoreCase): result.Cameras = path; break;
				case ".txt" when name.EndsWith("images.txt", StringComparison.OrdinalIgnoreCase): result.Images = path; break;
				default: result.Clouds.Add((name, path)); break;
			}
		//the same files in another order are the same scan
		result.Clouds.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
		return result;
	}
}

/// <summary>
/// Turns a scan into buildings, trees and ground.
/// </summary>
/// <remarks>
/// The same files, options and city model give the same bytes, on any number of cores. The stages: thin the cloud, find
/// the ground, group the rest into planes, close them to buildings, take trees from what is left, and colour everything.
/// </remarks>
public static class Reconstructor
{
	/// <summary>The area taken when none is given, metres along each side.</summary>
	const double DefaultSide = 500;

	/// <summary>
	/// Returns the file <see cref="ReconstructionSource"/> reads, and its report. The buildings of <paramref name="city"/>, if
	/// there are any, give a scan without coordinates its place, and shape what the scan does not show.
	/// <paramref name="progress"/> is told the stage and the finished share of the whole. 0 <paramref name="cores"/> are all.
	/// </summary>
	/// <exception cref="InvalidDataException">The files are no scan, or it cannot be placed.</exception>
	public static (byte[] File, ReconstructionReport Report) Run(ScanFiles files, ReconstructionOptions options, IReadOnlyList<EnvironmentDataset> city,
		Action<string, double>? progress = null, CancellationToken stop = default, int cores = 0)
	{
		if (files.Clouds.Count == 0) throw new InvalidDataException("The scan has no point cloud (LAS, LAZ, PLY, or text with x, y and z).");
		var parts = new List<IPointSource>();
		foreach (var (name, path) in files.Clouds) parts.Add(PointFiles.Open(path, name));
		var source = parts.Count == 1 ? parts[0] : new JoinedPointSource(parts, files.Clouds[0].Name);
		var names = new List<string>();
		foreach (var (name, _) in files.Clouds) names.Add(name);
		return Run(source, files, [.. names], options, city, progress, stop, cores);
	}

	internal static (byte[] File, ReconstructionReport Report) Run(IPointSource source, ScanFiles files, string[] names, ReconstructionOptions options,
		IReadOnlyList<EnvironmentDataset> city, Action<string, double>? progress = null, CancellationToken stop = default, int cores = 0)
	{
		options.Validate();
		using var limit = Work.Limit(cores, stop);
		var report = new ReconstructionReport { Files = names };
		void Tell(string stage, double share)
		{
			stop.ThrowIfCancellationRequested();
			progress?.Invoke(stage, share);
		}

		Tell("Placing", 0);
		var place = Place(source, files, options, city, report, stop);
		var area = Area(options, place, source, stop);
		report.Extent = area.Extent;
		report.Focus = [area.FocusE, area.FocusN];

		var cloud = ThinnedCloud.From(source, place.Transform, area, stop, progress: share => Tell("Reading points", 0.05 + 0.45 * share));
		report.PointsRead = cloud.Read;
		report.PointsUsed = cloud.Count;
		report.CellFactor = Math.Round(cloud.CellFactor, 2);
		if (files.Photos.Count > 0 && (cloud.Colour == null || cloud.Coloured != null))
		{
			if (files.Cameras == null || files.Images == null)
				throw new InvalidDataException("The photos need the positions they were taken from: add cameras.txt and images.txt as COLMAP exports them, or leave the photos out.");
			report.Photos = PhotoColours.Apply(cloud, File.ReadAllText(files.Cameras), File.ReadAllText(files.Images), files.Photos, place.Transform, share => Tell("Reading photos", 0.5 + 0.1 * share));
		}
		report.Coloured = cloud.Colour != null;

		Tell("Finding the ground", 0.6);
		var ground = GroundSurface.Of(cloud, area);
		Tell("Finding surfaces", 0.65);
		var elements = SurfaceElements.Of(cloud, area, ground);
		stop.ThrowIfCancellationRequested();
		var planes = ScanPlanes.Find(elements, out var owner);
		Tell("Building houses", 0.8);
		var shape = city.Count > 0 ? new CityShape(city, ground.Grid, cloud.Origin) : null;
		var foliage = Foliage.Mark(elements, planes, owner, ground, shape);
		IBuildingMethod method = new FlatBuildings(ground, elements, planes, foliage, shape is { Names.Count: > 0 } ? shape : null);
		var (houses, faces) = method.Build();
		stop.ThrowIfCancellationRequested();
		var relief = WallRelief.Of(faces, elements, planes, owner, ground, method.Footprint, foliage, area.FocusE - cloud.Origin[0], area.FocusN - cloud.Origin[1], out var explained);
		faces.AddRange(relief);
		Tell("Building trees and ground", 0.9);
		var evidence = new ScanEvidence(elements);
		var buildings = BuildingLayer.Of(houses, faces, evidence, area, cloud.Origin, place.Crs);
		stop.ThrowIfCancellationRequested();
		var trees = TreeBuilder.Of(elements, owner, planes, ground, method.Footprint, explained, foliage, cloud.Origin, place.Crs, out var leftOut);
		var terrain = TerrainLayer.Of(ground, cloud, cloud.Origin, place.Crs);
		ColourSpread.Fill(buildings);
		ColourSpread.Fill(terrain);

		report.UsedCityModel = shape is { Names.Count: > 0 };
		(report.Buildings, report.BuildingTriangles, report.Reliefs) = (buildings.Objects.Length, buildings.TriangleCount, relief.Count / WallRelief.FacesOfBox);
		(report.Trees, report.TreeTriangles, report.TerrainTriangles) = (trees.Objects.Length, trees.TriangleCount, terrain.TriangleCount);
		report.GuessedWalls = Guessed(buildings, BuildingSurfaceKind.Wall);
		report.GuessedRoofs = Guessed(buildings, BuildingSurfaceKind.Roof);
		report.GuessedGround = Guessed(terrain, BuildingSurfaceKind.Ground);
		report.LeftOut = Math.Round(leftOut, 3);
		if (place.Declared && city.Count > 0)
		{
			Tell("Comparing with the city model", 0.95);
			Compare(buildings, city, place.Crs, report);
		}

		var layers = new List<EnvironmentDataset>();
		foreach (var layer in (ReadOnlySpan<EnvironmentDataset>)[buildings, trees, terrain]) if (layer.Objects.Length > 0) layers.Add(layer);
		var file = ReconstructionSource.Write(report, cloud.Origin, layers);
		Tell("Done", 1);
		return (file, report);
	}

	sealed record Spot(ThinnedCloud.Transform Transform, string? Crs, bool Declared);

	/// <summary>Finds out how the scan's coordinates become eastings, northings and heights.</summary>
	static Spot Place(IPointSource source, ScanFiles files, ReconstructionOptions options, IReadOnlyList<EnvironmentDataset> city, ReconstructionReport report, CancellationToken stop)
	{
		var frame = files.Frame == null ? null : FrameDocument.Read(File.ReadAllText(files.Frame));
		var named = string.IsNullOrWhiteSpace(options.Crs) ? null : options.Crs;
		var own = named ?? frame?.Crs ?? source.Crs ?? (files.Prj == null ? null : FrameDocument.CrsOfPrj(File.ReadAllText(files.Prj)));
		string? cityCrs = null;
		foreach (var dataset in city) cityCrs ??= dataset.Crs;
		ThinnedCloud.Transform toMap = frame != null
			? (double x, double y, double z, out double e, out double n, out double h) => { frame.Apply(x, y, z, out e, out n, out h); return double.IsFinite(e + n + h); }
			: (double x, double y, double z, out double e, out double n, out double h) => { (e, n, h) = (x, y, z); return double.IsFinite(e + n + h); };

		if (own == null && city.Count > 0)
		{
			//coordinates in the city's own system, from a program that does not write its name
			var (low, high) = Bounds(source, toMap, stop);
			double[] around = [double.MaxValue, double.MaxValue, double.MinValue, double.MinValue];
			foreach (var dataset in city)
				for (int k = 0; k < 2; ++k)
				{
					around[k] = Math.Min(around[k], dataset.Envelope[k]);
					around[2 + k] = Math.Max(around[2 + k], dataset.Envelope[3 + k]);
				}
			double x = (low[0] + high[0]) / 2, y = (low[1] + high[1]) / 2;
			//far from zero, or it could as well be the origin of a local system
			if (x > around[0] && x < around[2] && y > around[1] && y < around[3] && Math.Abs(x) + Math.Abs(y) > 1500) own = cityCrs;
			if (own == null) return Fit(source, city, cityCrs, low, high, report, stop);
		}
		if (own == null)
			throw new InvalidDataException("The scan does not say in which coordinate system it is. Choose the system, or load the city model of its surroundings, on which it can be placed.");

		var crs = own;
		if (GeoProjection.TryParseEpsg(own, out var from) && cityCrs != null && GeoProjection.TryParseEpsg(cityCrs, out var to) && from != to)
		{
			if (!GeoProjection.IsKnown(from) || !GeoProjection.IsKnown(to))
				throw new InvalidDataException($"The scan is in {own} and the city model in {cityCrs}, and there is no conversion between them. Export the scan in {cityCrs}.");
			var before = toMap;
			toMap = (double x, double y, double z, out double e, out double n, out double h) =>
			{
				if (!before(x, y, z, out var e0, out var n0, out h)) { e = n = 0; return false; }
				return GeoProjection.TryConvert(from, to, e0, n0, h, out e, out n);
			};
			crs = cityCrs;
		}
		else if (from is 4326 or 4979 or 4258)
			throw new InvalidDataException("The scan is in degrees of latitude and longitude. Export it in a system in metres, for example EPSG:31256.");
		report.Placed = "coordinates";
		report.Crs = crs;
		return new(toMap, crs, true);
	}

	/// <summary>The box that holds all but the odd stray point.</summary>
	static (double[] Low, double[] High) Bounds(IPointSource source, ThinnedCloud.Transform transform, CancellationToken stop)
	{
		var step = Math.Max(1, source.Count / 1_000_000);
		List<double>[] values = [[], [], []];
		long next = 0;
		source.Read(block =>
		{
			long i = next;
			for (; i < block.Count; i += step)
			{
				if (!transform(block.X[i], block.Y[i], block.Z[i], out var e, out var n, out var h)) continue;
				values[0].Add(e);
				values[1].Add(n);
				values[2].Add(h);
			}
			next = i - block.Count;
		}, stop);
		if (values[0].Count == 0) throw new InvalidDataException("The scan has no points.");
		double[] low = new double[3], high = new double[3];
		for (int k = 0; k < 3; ++k)
		{
			values[k].Sort();
			low[k] = values[k][values[k].Count / 500];
			high[k] = values[k][values[k].Count - 1 - values[k].Count / 500];
		}
		return (low, high);
	}

	static ScanArea Area(ReconstructionOptions options, Spot place, IPointSource source, CancellationToken stop)
	{
		var extent = options.Extent;
		if (extent == null)
		{
			var (low, high) = Bounds(source, place.Transform, stop);
			extent = new double[4];
			for (int k = 0; k < 2; ++k)
			{
				double from = Math.Floor(low[k]) - 1, to = Math.Ceiling(high[k]) + 1;
				if (to - from > ScanArea.MaxSide)
				{
					var middle = Math.Clamp(options.Focus?[k] ?? (from + to) / 2, from + DefaultSide / 2, to - DefaultSide / 2);
					(from, to) = (Math.Round(middle - DefaultSide / 2), Math.Round(middle + DefaultSide / 2));
				}
				(extent[k], extent[2 + k]) = (from, to);
			}
		}
		return new(extent, options.Focus?[0] ?? (extent[0] + extent[2]) / 2, options.Focus?[1] ?? (extent[1] + extent[3]) / 2);
	}

	/// <summary>
	/// Places a scan without coordinates on the city model: a rough reconstruction of it is aligned as any other mesh.
	/// </summary>
	static Spot Fit(IPointSource source, IReadOnlyList<EnvironmentDataset> city, string? crs, double[] low, double[] high, ReconstructionReport report, CancellationToken stop)
	{
		//Scans are upright in metres as a rule. Another unit shows in the size, another axis in the flat side.
		double sx = high[0] - low[0], sy = high[1] - low[1], sz = high[2] - low[2];
		var turned = sy < 0.4 * sz && sy < 0.4 * sx;
		var size = turned ? Math.Max(sx, sz) : Math.Max(sx, sy);
		var unit = 0.0;
		foreach (var candidate in (ReadOnlySpan<double>)[1, 0.3048, 0.01, 0.001])
			if (size * candidate is > 15 and < 5000) { unit = candidate; break; }
		if (unit == 0) throw new InvalidDataException("The scan has no coordinates, and its size fits no unit. Export it in metres.");
		double[] middle = [(low[0] + high[0]) / 2, (low[1] + high[1]) / 2, (low[2] + high[2]) / 2];
		ThinnedCloud.Transform upright = (double x, double y, double z, out double e, out double n, out double h) =>
		{
			(x, y, z) = ((x - middle[0]) * unit, (y - middle[1]) * unit, (z - middle[2]) * unit);
			(e, n, h) = turned ? (x, -z, y) : (x, y, z);
			return double.IsFinite(e + n + h);
		};
		double halfX = Math.Min(sx * unit / 2 + 1, ScanArea.MaxSide / 2), halfY = Math.Min((turned ? sz : sy) * unit / 2 + 1, ScanArea.MaxSide / 2);
		var area = new ScanArea([-halfX, -halfY, halfX, halfY], 0, 0);
		var cloud = ThinnedCloud.From(source, upright, area, stop, limit: 6_000_000);
		var ground = GroundSurface.Of(cloud, area);
		var elements = SurfaceElements.Of(cloud, area, ground);
		var planes = ScanPlanes.Find(elements, out var owner);
		var foliage = Foliage.Mark(elements, planes, owner, ground, null);
		var (houses, faces) = new FlatBuildings(ground, elements, planes, foliage, null).Build();
		var surface = SurfaceOf(BuildingLayer.Of(houses, faces, new(elements), area, cloud.Origin, null))
			?? throw new InvalidDataException("The scan has no coordinates, and shows no buildings by which it could be placed.");
		var reference = new AlignmentReference(crs);
		foreach (var dataset in city) reference.Add(dataset);
		stop.ThrowIfCancellationRequested();
		var found = LayerRegistration.Align(new Upright(surface), null, reference);
		if (found.State != LayerAlignment.Fitted || found.Placement is not { } placement)
			throw new InvalidDataException($"The scan has no coordinates and could not be placed on the city model. {found.Message}");
		report.Placed = "fitted";
		report.Crs = crs;
		report.OffCityModel = found.Residual is { } residual ? Math.Round(residual, 3) : null;
		return new((double x, double y, double z, out double e, out double n, out double h) =>
		{
			if (!upright(x, y, z, out var u, out var v, out var w)) { e = n = h = 0; return false; }
			placement.Apply(u, v, w, out e, out n, out h);
			return true;
		}, crs, false);
	}

	/// <summary>The walls and roofs that were seen.</summary>
	static SurfaceSample? SurfaceOf(EnvironmentDataset buildings)
	{
		var seen = new List<int>();
		foreach (var item in buildings.Objects)
			for (int i = item.IndexFirst; i < item.IndexFirst + item.IndexCounts[0] + item.IndexCounts[1]; i += 3)
			{
				int a = buildings.Indices[i], b = buildings.Indices[i + 1], c = buildings.Indices[i + 2];
				if (((buildings.Appearance![4 * a + 3] | buildings.Appearance[4 * b + 3] | buildings.Appearance[4 * c + 3]) & EnvironmentDataset.Guessed) == 0) seen.AddRange([a, b, c]);
			}
		return seen.Count == 0 ? null : SurfaceSample.Of([new("scan", buildings.Positions, [.. seen])]);
	}

	/// <summary>How well a scan that has coordinates agrees with the city model. It stays where it is: it was surveyed, too.</summary>
	static void Compare(EnvironmentDataset buildings, IReadOnlyList<EnvironmentDataset> city, string? crs, ReconstructionReport report)
	{
		if (SurfaceOf(buildings) is not { } surface) return;
		var reference = new AlignmentReference(crs);
		foreach (var dataset in city) reference.Add(dataset);
		var found = LayerRegistration.Align(new Upright(surface), new() { Crs = crs }, reference);
		report.OffCityModel = found.Deviation is { } deviation ? Math.Round(deviation, 3) : null;
		if (found.State == LayerAlignment.Refined)
			report.Remark = string.Create(CultureInfo.InvariantCulture, $"The scan and the city model are {found.Deviation:F1} m apart. The scan stays where its coordinates put it.");
		else if (found.State == LayerAlignment.Unchecked)
			report.Remark = "The city model does not confirm the scan's coordinates.";
	}

	static double? Guessed(EnvironmentDataset layer, BuildingSurfaceKind kind)
	{
		double guessed = 0, all = 0;
		var p = layer.Positions;
		foreach (var item in layer.Objects)
		{
			var first = item.IndexFirst;
			for (int k = 0; k < (int)kind; ++k) first += item.IndexCounts[k];
			for (int i = first; i < first + item.IndexCounts[(int)kind]; i += 3)
			{
				int a = layer.Indices[i], b = layer.Indices[i + 1], c = layer.Indices[i + 2];
				double ux = p[3 * b] - p[3 * a], uy = p[3 * b + 1] - p[3 * a + 1], uz = p[3 * b + 2] - p[3 * a + 2];
				double vx = p[3 * c] - p[3 * a], vy = p[3 * c + 1] - p[3 * a + 1], vz = p[3 * c + 2] - p[3 * a + 2];
				double x = uy * vz - uz * vy, y = uz * vx - ux * vz, z = ux * vy - uy * vx, area = Math.Sqrt(x * x + y * y + z * z);
				var marks = (layer.Appearance![4 * a + 3] & 1) + (layer.Appearance[4 * b + 3] & 1) + (layer.Appearance[4 * c + 3] & 1);
				all += area;
				guessed += area * marks / 3;
			}
		}
		return all > 0 ? Math.Round(guessed / all, 3) : null;
	}

	/// <summary>A surface in metres with z up, as the registration takes it.</summary>
	sealed class Upright(SurfaceSample surface) : ISurfaceSource
	{
		public SurfaceSample Surface => surface;
		public double? Unit => 1;
		public UpAxis? Up => UpAxis.Z;
		public string Hash => "";
		public string Name => "scan";
		public ObstacleCategory Category => ObstacleCategory.Reconstruction;
		public bool UsesExtent => false;
		public bool UsesGround => false;
		public long Bytes => 0;
		public EnvironmentDataset Build(EnvironmentBuildOptions options) => throw new NotSupportedException();
	}
}
