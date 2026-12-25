using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using AgentsSystem;

namespace Agro;

/// <summary>Scans an artificial town whose every wall is known, reconstructs it, and compares.</summary>
static class ReconstructionSelfTest
{
	const double Side = 240;
	static readonly double[] Origin = [2500, 339500, 20];
	static readonly double[] Extent = [Origin[0], Origin[1], Origin[0] + Side, Origin[1] + Side];

	static int Failures;

	static void Check(bool passed, string what)
	{
		if (!passed) ++Failures;
		Console.WriteLine($"  {(passed ? "ok    " : "FAILED")} {what}");
	}

	static void Refused(string what, Action attempt)
	{
		try
		{
			attempt();
			Check(false, $"{what}: was accepted");
		}
		catch (InvalidDataException e) { Check(e.Message.Length > 10, $"{what}: {e.Message}"); }
	}

	static double GroundAt(double x, double y) => 0.02 * x + 0.6 * Math.Sin(y / 40);

	/// <summary>Collects solids into a dataset.</summary>
	sealed class Builder(ObstacleCategory category)
	{
		readonly List<double> Positions = [];
		readonly List<int> Indices = [];
		readonly List<EnvironmentObject> Objects = [];
		readonly PolygonTriangulator Triangulator = new();
		readonly List<int>[] Parts = [[], [], [], []];
		EnvironmentObject Item = new();

		public void Begin(string id) => Item = new() { Id = id, Name = id, Parts = 1, VertexFirst = Positions.Count / 3, IndexFirst = Indices.Count };

		public void Face(BuildingSurfaceKind kind, params double[] corners)
		{
			var first = Positions.Count / 3;
			var triangles = new List<int>();
			Triangulator.Triangulate(corners, corners.Length / 3, [], triangles);
			for (int i = 0; i < corners.Length; ++i) Positions.Add(corners[i] + Origin[i % 3]);
			foreach (var i in triangles) Parts[(int)kind].Add(first + i);
		}

		/// <summary>A block on a footprint given counter-clockwise, with a height for every corner of its flat roofs.</summary>
		public void Block(double[] footprint, double low, double high, BuildingSurfaceKind? all = null)
		{
			var n = footprint.Length / 2;
			var top = new double[3 * n];
			var bottom = new double[3 * n];
			for (int i = 0; i < n; ++i)
			{
				int j = (i + 1) % n;
				double ax = footprint[2 * i], ay = footprint[2 * i + 1], bx = footprint[2 * j], by = footprint[2 * j + 1];
				Face(all ?? BuildingSurfaceKind.Wall, ax, ay, low, bx, by, low, bx, by, high, ax, ay, high);
				(top[3 * i], top[3 * i + 1], top[3 * i + 2]) = (ax, ay, high);
				(bottom[3 * i], bottom[3 * i + 1], bottom[3 * i + 2]) = (footprint[2 * (n - 1 - i)], footprint[2 * (n - 1 - i) + 1], low);
			}
			Face(all ?? BuildingSurfaceKind.Roof, top);
			Face(all ?? BuildingSurfaceKind.Ground, bottom);
		}

		/// <summary>A gabled house, its ridge along the first side.</summary>
		public void Gable(double x, double y, double turn, double length, double width, double low, double eaves, double ridge)
		{
			double c = Math.Cos(turn), s = Math.Sin(turn);
			(double X, double Y) At(double u, double v) => (x + u * c - v * s, y + u * s + v * c);
			var (a, b, d, e, m, n) = (At(0, 0), At(length, 0), At(length, width), At(0, width), At(0, width / 2), At(length, width / 2));
			Face(BuildingSurfaceKind.Wall, a.X, a.Y, low, b.X, b.Y, low, b.X, b.Y, eaves, a.X, a.Y, eaves);
			Face(BuildingSurfaceKind.Wall, b.X, b.Y, low, d.X, d.Y, low, d.X, d.Y, eaves, n.X, n.Y, ridge, b.X, b.Y, eaves);
			Face(BuildingSurfaceKind.Wall, d.X, d.Y, low, e.X, e.Y, low, e.X, e.Y, eaves, d.X, d.Y, eaves);
			Face(BuildingSurfaceKind.Wall, e.X, e.Y, low, a.X, a.Y, low, a.X, a.Y, eaves, m.X, m.Y, ridge, e.X, e.Y, eaves);
			Face(BuildingSurfaceKind.Roof, a.X, a.Y, eaves, b.X, b.Y, eaves, n.X, n.Y, ridge, m.X, m.Y, ridge);
			Face(BuildingSurfaceKind.Roof, d.X, d.Y, eaves, e.X, e.Y, eaves, m.X, m.Y, ridge, n.X, n.Y, ridge);
			Face(BuildingSurfaceKind.Ground, a.X, a.Y, low, e.X, e.Y, low, d.X, d.Y, low, b.X, b.Y, low);
		}

		public void Tree(double x, double y, double height, double radius)
		{
			var ground = GroundAt(x, y);
			var sphere = TreeCatalogSource.SphereOf(1);
			var first = Positions.Count / 3;
			var vertical = Math.Min(radius, 0.35 * height);
			for (int k = 0; k < 6; ++k)
			{
				double u = x + 0.15 * Math.Cos(k * Math.PI / 3), v = y + 0.15 * Math.Sin(k * Math.PI / 3);
				Positions.AddRange([u + Origin[0], v + Origin[1], ground + Origin[2], u + Origin[0], v + Origin[1], ground + height - vertical + Origin[2]]);
				int b0 = first + 2 * k, b1 = first + 2 * ((k + 1) % 6);
				Parts[3].AddRange([b0, b1, b1 + 1, b0, b1 + 1, b0 + 1]);
			}
			for (int i = 0; i < sphere.Points.Length; i += 3)
				Positions.AddRange([x + radius * sphere.Points[i] + Origin[0], y + radius * sphere.Points[i + 1] + Origin[1], ground + height - vertical + vertical * sphere.Points[i + 2] + Origin[2]]);
			foreach (var i in sphere.Triangles) Parts[3].Add(first + 12 + i);
		}

		public void End(double height, double ground)
		{
			for (int kind = 0; kind < 4; ++kind)
			{
				Indices.AddRange(Parts[kind]);
				Item.IndexCounts[kind] = Parts[kind].Count;
				Parts[kind].Clear();
			}
			Item.VertexCount = Positions.Count / 3 - Item.VertexFirst;
			(Item.Height, Item.GroundHeight) = ((float)height, ground + Origin[2]);
			Objects.Add(Item);
		}

		public EnvironmentDataset Finish() => new("town", "town", category, "EPSG:31256", [.. Positions], [.. Indices], [.. Objects], 0, 0);
	}

	sealed class Town
	{
		public required EnvironmentDataset Buildings, Trees, Terrain;
		/// <summary>Middle of every balcony.</summary>
		public readonly List<(double X, double Y, double Z)> Balconies = [];
		public readonly List<(double X, double Y, double Height)> Stems = [];
	}

	static Town Build()
	{
		var random = new SurfaceSample.Xoshiro(7);
		double Between(double a, double b) => a + (b - a) * random.Next();
		var houses = new Builder(ObstacleCategory.Building);
		var town = new List<(double, double, double)>();
		for (int row = 0; row < 5; ++row)
			for (int column = 0; column < 5; ++column)
			{
				double x = 16 + 44 * column + Between(-3, 3), y = 16 + 44 * row + Between(-3, 3), low = GroundAt(x, y) - 1.5, high = low + Between(9, 20), turn = Between(-0.3, 0.3);
				double c = Math.Cos(turn), s = Math.Sin(turn);
				double[] Turned(params double[] p)
				{
					var result = new double[p.Length];
					for (int i = 0; i < p.Length; i += 2) (result[i], result[i + 1]) = (x + p[i] * c - p[i + 1] * s, y + p[i] * s + p[i + 1] * c);
					return result;
				}
				houses.Begin($"House{row}{column}");
				switch ((row + 2 * column) % 4)
				{
					case 0: houses.Gable(x, y, turn, Between(14, 24), Between(9, 13), low, high, high + Between(3, 6)); break;
					case 1: houses.Block(Turned(0, 0, 22, 0, 22, 10, 10, 10, 10, 21, 0, 21), low, high); break;
					case 2:
						houses.Block(Turned(0, 0, 20, 0, 20, 14, 0, 14), low, high);
						for (int k = 0; k < 2; ++k)
						{
							var z = low + 5.5 + 3 * k;
							var p = Turned(6, -1.4, 11, -1.4, 11, 0, 6, 0);
							houses.Block(p, z, z + 1.1, BuildingSurfaceKind.Other);
							town.Add(((p[0] + p[2]) / 2, (p[1] + p[3]) / 2, z + 0.55));
						}
						break;
					default: houses.Block(Turned(0, 0, 17, 0, 17, 17, 0, 17), low, high); break;
				}
				houses.End(high - low, low);
			}
		var trees = new Builder(ObstacleCategory.Tree);
		var stems = new List<(double, double, double)>();
		for (int row = 0; row < 4; ++row)
			for (int k = 0; k < 9; ++k)
			{
				double x = 14 + 25 * k + Between(-3, 3), y = 53 + 44 * row + Between(-1, 1), height = Between(6, 13);
				trees.Begin($"Tree{row}{k}");
				trees.Tree(x, y, height, Between(1.5, 3));
				trees.End(height, GroundAt(x, y));
				stems.Add((x, y, height));
			}
		var terrain = new Builder(ObstacleCategory.Terrain);
		terrain.Begin("Ground");
		for (double y = -20; y < Side + 20; y += 4)
			for (double x = -20; x < Side + 20; x += 20)
				terrain.Face(BuildingSurfaceKind.Ground, x, y, GroundAt(x, y), x + 20, y, GroundAt(x + 20, y), x + 20, y + 4, GroundAt(x + 20, y + 4), x, y + 4, GroundAt(x, y + 4));
		terrain.End(1, 0);
		var result = new Town { Buildings = houses.Finish(), Trees = trees.Finish(), Terrain = terrain.Finish() };
		result.Balconies.AddRange(town);
		result.Stems.AddRange(stems);
		return result;
	}

	public static int Run()
	{
		Failures = 0;
		var watch = Stopwatch.StartNew();
		var folder = Directory.CreateTempSubdirectory("reconstruction-selftest-").FullName;
		try
		{
			var town = Build();
			var simulator = new ScanSimulator([town.Buildings, town.Trees, town.Terrain], Extent);
			var full = simulator.NewScan("town", "EPSG:31256");
			simulator.Overhead(full, 0.25);
			var street = simulator.NewScan("street", "EPSG:31256");
			simulator.Street(street, 20, 40_000);
			full.Chunks.AddRange(street.Chunks);
			Console.WriteLine($"A town of {town.Buildings.Objects.Length} houses and {town.Stems.Count} trees, scanned with {full.Count / 1e6:F1} M points ({watch.Elapsed.TotalSeconds:F1} s)");

			//side by side, because each takes seconds
			var again = Task.Run(() => Reconstruct(full).File);
			var alone = Task.Run(() => Reconstruct(full, cores: 1).File);
			var fromStreet = Task.Run(() => Reconstruct(street));
			var turned = Task.Run(() => Reconstruct(Turned(full), city: [town.Buildings]));
			Formats(simulator, folder);
			var file = Reconstructed(town, full, again, alone, out var report);
			Layers(town, file, report);
			StreetOnly(fromStreet.Result);
			WithoutCoordinates(town, full, turned.Result);
			Photos(folder);
			Refusals(town, full, folder);
		}
		finally { Directory.Delete(folder, true); }
		Console.WriteLine(Failures == 0 ? $"Reconstruction self-test passed ({watch.Elapsed.TotalSeconds:F0} s)." : $"Reconstruction self-test FAILED ({Failures}).");
		return Failures == 0 ? 0 : 1;
	}

	static (byte[] File, ReconstructionReport Report) Reconstruct(IPointSource scan, ReconstructionOptions? options = null, IReadOnlyList<EnvironmentDataset>? city = null, int cores = 0) =>
		Reconstructor.Run(scan, new(), [scan.Name], options ?? new() { Extent = Extent }, city ?? [], cores: cores);

	static void Formats(ScanSimulator simulator, string folder)
	{
		Console.WriteLine("Every format gives the same points");
		var scan = simulator.NewScan("small", "EPSG:31256");
		simulator.Overhead(scan, 1.5);
		foreach (var extension in new[] { "las", "laz", "ply", "xyz" })
		{
			var path = Path.Combine(folder, "scan." + extension);
			PointWriters.Write(scan, path);
			var source = PointFiles.Open(path);
			long count = 0, colours = 0;
			var worst = 0.0;
			using var truth = Points(scan).GetEnumerator();
			source.Read(block =>
			{
				for (int i = 0; i < block.Count; ++i)
				{
					if (!truth.MoveNext()) { ++count; continue; }
					var p = truth.Current;
					worst = Math.Max(worst, Math.Max(Math.Abs(block.X[i] - scan.Origin[0] - p.X), Math.Max(Math.Abs(block.Y[i] - scan.Origin[1] - p.Y), Math.Abs(block.Z[i] - scan.Origin[2] - p.Z))));
					if (block.R[i] == p.R && block.G[i] == p.G && block.B[i] == p.B) ++colours;
					++count;
				}
			}, default);
			Check(count == scan.Count && colours == count && worst < 0.0011, $"{extension}: {count} of {scan.Count} points, at most {worst * 1000:F2} mm off, {colours} with the right colour, {source.Crs ?? "no coordinate system"}");
		}
	}

	static IEnumerable<MemoryPointSource.Point> Points(MemoryPointSource scan)
	{
		foreach (var chunk in scan.Chunks)
			foreach (var point in chunk) yield return point;
	}

	static byte[] Reconstructed(Town town, MemoryPointSource scan, Task<byte[]> again, Task<byte[]> alone, out ReconstructionReport report)
	{
		Console.WriteLine("The town, seen from above and from the street");
		var watch = Stopwatch.StartNew();
		(var file, report) = Reconstruct(scan);
		Console.WriteLine($"  {report.Buildings} houses with {report.BuildingTriangles} triangles, {report.Reliefs} reliefs, {report.Trees} trees, {report.TerrainTriangles} triangles of ground ({watch.Elapsed.TotalSeconds:F1} s)");
		Check(file.AsSpan().SequenceEqual(again.Result), "the same scan gives the same file");
		Check(file.AsSpan().SequenceEqual(alone.Result), "also on one core");
		Check(report.Buildings == town.Buildings.Objects.Length, $"{report.Buildings} of {town.Buildings.Objects.Length} houses");
		Check(report.GuessedWalls < 0.1 && report.GuessedRoofs < 0.02, $"guessed: {report.GuessedWalls:P0} of the walls, {report.GuessedRoofs:P0} of the roofs");
		return file;
	}

	static void Layers(Town town, byte[] file, ReconstructionReport report)
	{
		var source = new ReconstructionSource(file, "hash", "scan");
		var buildings = source.Build(new() { Category = ObstacleCategory.Building });
		Check(Closed(buildings, out var houses), $"{houses} houses are closed, with their faces outward");

		var (walls, roofs) = Distances(town.Buildings, buildings);
		Check(Quantile(walls, 0.5) < 0.03 && Quantile(walls, 0.95) < 0.1, $"walls: median {Quantile(walls, 0.5) * 100:F1} cm, 95 % within {Quantile(walls, 0.95) * 100:F1} cm");
		Check(Quantile(roofs, 0.5) < 0.03 && Quantile(roofs, 0.95) < 0.1, $"roofs: median {Quantile(roofs, 0.5) * 100:F1} cm, 95 % within {Quantile(roofs, 0.95) * 100:F1} cm");

		var found = 0;
		foreach (var (x, y, z) in town.Balconies)
		{
			var near = false;
			foreach (var item in buildings.Objects)
				for (int i = item.IndexFirst + item.IndexCounts[0] + item.IndexCounts[1] + item.IndexCounts[2]; i < item.IndexFirst + item.IndexCount && !near; ++i)
				{
					var v = 3 * buildings.Indices[i];
					double dx = buildings.Positions[v] - Origin[0] - x, dy = buildings.Positions[v + 1] - Origin[1] - y, dz = buildings.Positions[v + 2] - Origin[2] - z;
					near = Math.Abs(dz) < 0.9 && dx * dx + dy * dy < 9;
				}
			if (near) ++found;
		}
		Check(found >= 0.9 * town.Balconies.Count && report.Reliefs < 3 * town.Balconies.Count, $"{found} of {town.Balconies.Count} balconies, {report.Reliefs} reliefs in all");

		var trees = source.Build(new() { Category = ObstacleCategory.Tree });
		var hits = 0;
		foreach (var (x, y, height) in town.Stems)
			foreach (var item in trees.Objects)
			{
				double tx = 0, ty = 0, top = 0;
				for (int k = 0; k < 12; k += 2) (tx, ty) = (tx + trees.Positions[3 * (item.VertexFirst + k)] / 6, ty + trees.Positions[3 * (item.VertexFirst + k) + 1] / 6);
				for (int k = 12; k < item.VertexCount; ++k) top = Math.Max(top, trees.Positions[3 * (item.VertexFirst + k) + 2] - item.GroundHeight);
				if (Math.Abs(tx - Origin[0] - x) + Math.Abs(ty - Origin[1] - y) > 0.7 || Math.Abs(top - height) > 0.5) continue;
				++hits;
				break;
			}
		Check(hits >= 0.9 * town.Stems.Count && trees.Objects.Length <= 1.1 * town.Stems.Count, $"{hits} of {town.Stems.Count} trees within 0.5 m, {trees.Objects.Length} in all");

		var ground = source.Build(new() { Category = ObstacleCategory.Terrain });
		var heights = new List<double>();
		for (int v = 0; v < ground.VertexCount; ++v)
			if ((ground.Appearance![4 * v + 3] & EnvironmentDataset.Guessed) == 0)
				heights.Add(Math.Abs(ground.Positions[3 * v + 2] - Origin[2] - GroundAt(ground.Positions[3 * v] - Origin[0], ground.Positions[3 * v + 1] - Origin[1])));
		Check(Quantile(heights, 0.5) < 0.02 && Quantile(heights, 0.99) < 0.1, $"ground: median {Quantile(heights, 0.5) * 100:F1} cm, 99 % within {Quantile(heights, 0.99) * 100:F1} cm");
		Check(Upward(ground), "the ground faces up");

		var item0 = buildings.Objects[0];
		var cut = new LayerCutout { E = buildings.Positions[3 * item0.VertexFirst], N = buildings.Positions[3 * item0.VertexFirst + 1], Width = 4, Depth = 4, Bottom = 0, Top = 100 }.Apply(buildings);
		Check(cut != buildings && cut.Appearance!.Length == 4 * cut.VertexCount, "a cut-out keeps the colours");
		var blob = EnvironmentLayerSerializer.Serialize(buildings);
		Check(blob[0] == EnvironmentLayerSerializer.VersionWithAppearance && EnvironmentLayerSerializer.Serialize(town.Buildings)[0] == EnvironmentLayerSerializer.Version, "only layers with colours use the new layer version");
		Refused("asked for its roads", () => source.Build(new() { Category = ObstacleCategory.Road }));
		Refused("a damaged result", () => new ReconstructionSource(file[..(file.Length / 2)], "hash", "scan"));
	}

	static void StreetOnly((byte[] File, ReconstructionReport Report) street)
	{
		Console.WriteLine("Only from the street");
		var (file, report) = street;
		var buildings = new ReconstructionSource(file, "hash", "street").Build(new());
		Check(Closed(buildings, out var houses) && houses > 0, $"{houses} houses are closed");
		Check(report.GuessedRoofs > 0.8, $"{report.GuessedRoofs:P0} of the roofs are marked as guessed");
	}

	/// <summary>The scan as a program without coordinates writes it: turned, and around its own origin.</summary>
	static MemoryPointSource Turned(MemoryPointSource scan)
	{
		var turned = new MemoryPointSource("turned", [0, 0, 0], null);
		double c = Math.Cos(0.7), s = Math.Sin(0.7);
		foreach (var chunk in scan.Chunks)
			turned.Chunks.Add(Array.ConvertAll(chunk, p => p with { X = (float)(c * (p.X - 100) - s * (p.Y - 100)), Y = (float)(s * (p.X - 100) + c * (p.Y - 100)), Z = p.Z - 30 }));
		return turned;
	}

	static void WithoutCoordinates(Town town, MemoryPointSource scan, (byte[] File, ReconstructionReport Report) turned)
	{
		Console.WriteLine("Without coordinates, on the city model");
		var (file, report) = turned;
		var layer = new ReconstructionSource(file, "hash", "turned").Build(new());
		var (walls, _) = Distances(town.Buildings, layer);
		Check(report.Placed == "fitted" && Quantile(walls, 0.5) < 0.15, $"placed on the city model, walls {Quantile(walls, 0.5) * 100:F1} cm off");
		var named = 0;
		foreach (var item in layer.Objects) if (item.Id.StartsWith("House", StringComparison.Ordinal)) ++named;
		Check(named >= 0.9 * town.Buildings.Objects.Length, $"{named} houses keep the city model's id");
		Refused("without a city model", () => Reconstruct(Turned(scan)));
	}

	/// <summary>A flat yard whose western half is red and eastern half is blue, on one photo from above.</summary>
	static void Photos(string folder)
	{
		Console.WriteLine("Colours from photos");
		var random = new SurfaceSample.Xoshiro(3);
		var points = new MemoryPointSource.Point[400_000];
		for (int i = 0; i < points.Length; ++i) points[i] = new((float)(40 * random.Next()), (float)(40 * random.Next()), (float)(0.01 * random.Next()), 0, 0, 0, 0);
		var yard = new MemoryPointSource("yard", Origin, "EPSG:31256") { HasColour = false, Chunks = { points } };
		//30 m above the middle, looking down with north up: 400 pixels show 40 m
		File.WriteAllText(Path.Combine(folder, "cameras.txt"), "# cameras\n1 PINHOLE 400 400 300 300 200 200\n");
		var centre = (X: Origin[0] + 20, Y: Origin[1] + 20, Z: Origin[2] + 30);
		File.WriteAllText(Path.Combine(folder, "images.txt"), string.Create(CultureInfo.InvariantCulture, $"# images\n1 0 1 0 0 {-centre.X} {centre.Y} {centre.Z} 1 yard.png\n\n"));
		File.WriteAllBytes(Path.Combine(folder, "yard.png"), Bitmap(400, 400, (x, _) => x < 200 ? (200, 10, 10) : (10, 10, 200)));
		var files = new ScanFiles { Cameras = Path.Combine(folder, "cameras.txt"), Images = Path.Combine(folder, "images.txt") };
		files.Photos["yard.png"] = Path.Combine(folder, "yard.png");
		var (file, report) = Reconstructor.Run(yard, files, ["yard"], new(), []);
		var ground = new ReconstructionSource(file, "hash", "yard").Build(new() { Category = ObstacleCategory.Terrain });
		int right = 0, wrong = 0;
		for (int v = 0; v < ground.VertexCount; ++v)
		{
			var a = ground.Appearance!.AsSpan(4 * v, 4);
			var x = ground.Positions[3 * v] - Origin[0];
			if ((a[3] & EnvironmentDataset.Coloured) == 0 || Math.Abs(x - 20) < 1.5) continue;
			if (x < 20 ? a[0] > 150 && a[2] < 60 : a[2] > 150 && a[0] < 60) ++right;
			else ++wrong;
		}
		Check(report.Photos == 1 && right > 20 && wrong == 0, $"{right} corners of the ground have the photo's colour, {wrong} another");
		files.Cameras = null;
		Refused("photos without positions", () => Reconstructor.Run(yard, files, ["yard"], new(), []));
	}

	/// <summary>An uncompressed picture, which the photo reader takes under any name.</summary>
	static byte[] Bitmap(int width, int height, Func<int, int, (int R, int G, int B)> colour)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		var row = (3 * width + 3) / 4 * 4;
		writer.Write("BM"u8);
		writer.Write(54 + row * height);
		writer.Write(0);
		writer.Write(54);
		writer.Write(40);
		writer.Write(width);
		writer.Write(height);
		writer.Write((short)1);
		writer.Write((short)24);
		for (int i = 0; i < 6; ++i) writer.Write(0);
		for (int y = height - 1; y >= 0; --y)
			for (int x = 0; x < row; ++x)
			{
				if (x >= 3 * width) { writer.Write((byte)0); continue; }
				var (r, g, b) = colour(x / 3, y);
				writer.Write((byte)(x % 3 == 0 ? b : x % 3 == 1 ? g : r));
			}
		writer.Flush();
		return stream.ToArray();
	}

	static void Refusals(Town town, MemoryPointSource scan, string folder)
	{
		Console.WriteLine("What cannot work is refused");
		string Write(string name, byte[] content)
		{
			var path = Path.Combine(folder, name);
			File.WriteAllBytes(path, content);
			return path;
		}
		static (byte[], ReconstructionReport) Open(string path) => Reconstructor.Run(ScanFiles.Of([(Path.GetFileName(path), path)]), new(), []);
		Refused("an empty file", () => Open(Write("empty.las", [])));
		var las = File.ReadAllBytes(Path.Combine(folder, "scan.las"));
		Refused("a truncated LAS file", () => Open(Write("short.las", las[..(las.Length / 2)])));
		var laz = File.ReadAllBytes(Path.Combine(folder, "scan.laz"));
		Refused("a truncated LAZ file", () => Open(Write("short.laz", laz[..(laz.Length / 2)])));
		Refused("a picture", () => Open(Write("picture.las", Bitmap(8, 8, (_, _) => (1, 2, 3)))));
		Refused("text without numbers", () => Open(Write("notes.xyz", Encoding.UTF8.GetBytes("Notes about the scan\nmade on a rainy day\n"))));
		Refused("only photos", () => Reconstructor.Run(ScanFiles.Of([("a.jpg", "a.jpg")]), new(), []));
		Refused("another area", () => Reconstruct(scan, new() { Extent = [9000, 9000, 9100, 9100] }));
		Refused("an area that is too large", () => Reconstruct(scan, new() { Extent = [2000, 339000, 4000, 341000] }));
		Refused("an unknown system", () => Reconstruct(scan, new() { Extent = Extent, Crs = "somewhere" }));
		var degrees = new MemoryPointSource("degrees", [16.3, 48.2, 170], "EPSG:4326") { Chunks = { Array.ConvertAll(scan.Chunks[0], p => p with { X = p.X * 1e-5f, Y = p.Y * 1e-5f }) } };
		Refused("degrees", () => Reconstruct(degrees, new()));
	}

	/// <summary>Whether every edge of a house's walls, roof and floor has a face on both sides that runs along it the other way.</summary>
	static bool Closed(EnvironmentDataset layer, out int houses)
	{
		houses = layer.Objects.Length;
		var closed = true;
		var sides = new Dictionary<((double, double, double), (double, double, double)), int>();
		(double, double, double) At(int v) => (layer.Positions[3 * v], layer.Positions[3 * v + 1], layer.Positions[3 * v + 2]);
		foreach (var item in layer.Objects)
		{
			sides.Clear();
			var volume = 0.0;
			for (int i = item.IndexFirst; i < item.IndexFirst + item.IndexCounts[0] + item.IndexCounts[1] + item.IndexCounts[2]; i += 3)
			{
				var p = (At(layer.Indices[i]), At(layer.Indices[i + 1]), At(layer.Indices[i + 2]));
				foreach (var (a, b) in (ReadOnlySpan<((double, double, double), (double, double, double))>)[(p.Item1, p.Item2), (p.Item2, p.Item3), (p.Item3, p.Item1)])
				{
					sides[(a, b)] = sides.GetValueOrDefault((a, b)) + 1;
					sides[(b, a)] = sides.GetValueOrDefault((b, a)) - 1;
				}
				Vector3 Near((double X, double Y, double Z) q) => new((float)(q.X - Origin[0]), (float)(q.Y - Origin[1]), (float)(q.Z - Origin[2]));
				volume += Vector3.Dot(Near(p.Item1), Vector3.Cross(Near(p.Item2), Near(p.Item3)));
			}
			foreach (var count in sides.Values) closed &= count == 0;
			closed &= volume > 0;
		}
		return closed;
	}

	static bool Upward(EnvironmentDataset layer)
	{
		var p = layer.Positions;
		for (int i = 0; i < layer.Indices.Length; i += 3)
		{
			int a = 3 * layer.Indices[i], b = 3 * layer.Indices[i + 1], c = 3 * layer.Indices[i + 2];
			if ((p[b] - p[a]) * (p[c + 1] - p[a + 1]) - (p[b + 1] - p[a + 1]) * (p[c] - p[a]) <= 0) return false;
		}
		return true;
	}

	/// <summary>How far the reconstruction is from points spread over the true walls and roofs, along their normals; 1 m where there is nothing.</summary>
	static (List<double> Walls, List<double> Roofs) Distances(EnvironmentDataset truth, EnvironmentDataset layer)
	{
		var prims = new RayPrimitive[layer.TriangleCount];
		Vector3 At(int i) => new((float)(layer.Positions[3 * layer.Indices[i]] - Origin[0]), (float)(layer.Positions[3 * layer.Indices[i] + 1] - Origin[1]), (float)(layer.Positions[3 * layer.Indices[i] + 2] - Origin[2]));
		for (int t = 0; t < prims.Length; ++t) prims[t] = new() { P = At(3 * t), U = At(3 * t + 1) - At(3 * t), V = At(3 * t + 2) - At(3 * t), Kind = RayPrimitiveKind.Triangle };
		var scene = new RayScene();
		scene.SetStatic(prims, prims.Length);
		scene.AllocatePlants([], 0);
		scene.BuildPlants();
		List<double> walls = [], roofs = [];
		for (int kind = 0; kind < 2; ++kind)
		{
			var indices = new List<int>();
			foreach (var item in truth.Objects)
			{
				var first = item.IndexFirst + (kind == 0 ? 0 : item.IndexCounts[0]);
				for (int i = first; i < first + item.IndexCounts[kind]; ++i) indices.Add(truth.Indices[i]);
			}
			var sample = SurfaceSample.Of([new("truth", truth.Positions, [.. indices])], 40_000);
			for (int i = 0; i < sample.Count; ++i)
			{
				Vector3 p = new((float)(sample.Points[3 * i] + sample.Pivot[0] - Origin[0]), (float)(sample.Points[3 * i + 1] + sample.Pivot[1] - Origin[1]), (float)(sample.Points[3 * i + 2] + sample.Pivot[2] - Origin[2]));
				Vector3 n = new(sample.Normals[3 * i], sample.Normals[3 * i + 1], sample.Normals[3 * i + 2]);
				//what is below the ground cannot be seen
				if (p.Z < GroundAt(p.X, p.Y) + 0.3) continue;
				var distance = 1f;
				if (scene.ClosestHit(p + 1.1f * n, -n, 0, 2.2f, RayScene.MaskStatic, out var hit)) distance = Math.Min(distance, Math.Abs(hit.T - 1.1f));
				if (scene.ClosestHit(p + 0.1f * n, -n, 0, 1.1f, RayScene.MaskStatic, out hit)) distance = Math.Min(distance, Math.Abs(hit.T - 0.1f));
				(kind == 0 ? walls : roofs).Add(distance);
			}
		}
		return (walls, roofs);
	}

	static double Quantile(List<double> values, double share)
	{
		if (values.Count == 0) return double.NaN;
		values.Sort();
		return values[(int)(share * (values.Count - 1))];
	}
}
