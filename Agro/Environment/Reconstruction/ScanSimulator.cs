using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AgentsSystem;

namespace Agro;

/// <summary>Points held in memory, relative to an origin.</summary>
public sealed class MemoryPointSource(string name, double[] origin, string? crs) : IPointSource
{
	public readonly record struct Point(float X, float Y, float Z, byte R, byte G, byte B, byte Class);

	public readonly List<Point[]> Chunks = [];
	public double[] Origin => origin;
	public string Name => name;
	public string? Crs => crs;
	public bool HasColour { get; init; } = true;
	public bool HasClasses { get; init; }

	public long Count
	{
		get
		{
			long count = 0;
			foreach (var chunk in Chunks) count += chunk.Length;
			return count;
		}
	}

	public void Read(Action<PointBlock> sink, CancellationToken stop)
	{
		var block = new PointBlock();
		foreach (var chunk in Chunks)
			foreach (ref readonly var p in chunk.AsSpan())
			{
				var i = block.Count;
				block.X[i] = origin[0] + p.X; block.Y[i] = origin[1] + p.Y; block.Z[i] = origin[2] + p.Z;
				(block.R[i], block.G[i], block.B[i]) = (p.R, p.G, p.B);
				block.Class[i] = HasClasses ? p.Class : (byte)0;
				if (++block.Count < PointBlock.Capacity) continue;
				stop.ThrowIfCancellationRequested();
				sink(block);
				block.Count = 0;
			}
		if (block.Count > 0) sink(block);
	}
}

/// <summary>
/// Scans a known scene, so that a reconstruction can be compared with the truth.
/// </summary>
/// <remarks>
/// Every point is a traced ray, so walls hide what is behind them, streets seen from a car show no roofs, and a flight shows
/// little of a narrow courtyard. Points scatter along the ray, crowns let part of the rays in, and a few points are outliers.
/// </remarks>
public sealed class ScanSimulator
{
	enum Kind { Ground, Building, Tree, Clutter }

	/// <summary>Standard deviation of the measured distance, metres.</summary>
	public double Noise { get; init; } = 0.015;
	public double Outliers { get; init; } = 0.0002;
	/// <summary>Mean depth a ray reaches into a crown, metres.</summary>
	public double CrownDepth { get; init; } = 0.8;

	readonly RayScene Scene = new();
	readonly List<(Kind Kind, byte R, byte G, byte B)> Groups = [];
	readonly double[] Origin;
	readonly double[] Extent;
	readonly float Low, High;
	readonly uint Seed;
	uint Runs;

	public ScanSimulator(IEnumerable<EnvironmentDataset> datasets, double[] extent, IEnumerable<(double E, double N, double Turn)>? cars = null, uint seed = 1)
	{
		Extent = extent;
		Seed = seed;
		Origin = [Math.Floor(extent[0]), Math.Floor(extent[1]), 0];
		var prims = new List<RayPrimitive>();
		var ground = new GroundModel();
		float low = float.MaxValue, high = float.MinValue;
		foreach (var dataset in datasets)
		{
			ground.Add(dataset);
			var kind = dataset.Category switch { ObstacleCategory.Building => Kind.Building, ObstacleCategory.Tree => Kind.Tree, _ => Kind.Ground };
			foreach (var item in dataset.Objects)
			{
				var random = new SurfaceSample.Xoshiro((uint)StableHash(item.Id));
				var tone = 150 + 80 * random.Next();
				var last = item.IndexFirst;
				for (int part = 0; part < 4; ++part)
				{
					var first = last;
					last += item.IndexCounts[part];
					if (first == last) continue;
					Groups.Add(kind switch
					{
						Kind.Building when part == 1 => (kind, 170, 80, 60),
						Kind.Building => (kind, (byte)tone, (byte)(tone * (0.8 + 0.15 * random.Next())), (byte)(tone * 0.7)),
						Kind.Tree => (kind, 60, 110, 40),
						_ => (kind, 120, 120, 125),
					});
					for (int i = first; i < last; i += 3)
					{
						Vector3 a = Local(dataset, i), b = Local(dataset, i + 1), c = Local(dataset, i + 2);
						Add(prims, a, b, c);
						low = Math.Min(low, Math.Min(a.Z, Math.Min(b.Z, c.Z)));
						high = Math.Max(high, Math.Max(a.Z, Math.Max(b.Z, c.Z)));
					}
				}
			}
		}
		if (cars != null)
		{
			Groups.Add((Kind.Clutter, 40, 60, 160));
			foreach (var (e, n, turn) in cars)
			{
				if (ground.Sample(e, n, out var h) == GroundSource.None) continue;
				Vector3 along = new((float)Math.Cos(turn) * 2.2f, (float)Math.Sin(turn) * 2.2f, 0), across = new(-along.Y * 0.4f, along.X * 0.4f, 0), up = new(0, 0, 1.5f);
				Vector3 at = new((float)(e - Origin[0]), (float)(n - Origin[1]), (float)h);
				Box(prims, at - along - across, 2 * along, 2 * across, up);
			}
		}
		Low = low;
		High = high;
		Scene.SetStatic([.. prims], prims.Count);
		Scene.AllocatePlants([], 0);
		Scene.BuildPlants();
	}

	internal static ulong StableHash(string text)
	{
		var hash = 14695981039346656037;
		foreach (var c in text) hash = (hash ^ c) * 1099511628211;
		return hash;
	}

	Vector3 Local(EnvironmentDataset dataset, int index)
	{
		var v = 3 * dataset.Indices[index];
		return new((float)(dataset.Positions[v] - Origin[0]), (float)(dataset.Positions[v + 1] - Origin[1]), (float)dataset.Positions[v + 2]);
	}

	void Add(List<RayPrimitive> prims, Vector3 a, Vector3 b, Vector3 c) =>
		prims.Add(new() { P = a, U = b - a, V = c - a, Kind = RayPrimitiveKind.Triangle, Group = Groups.Count - 1 });

	void Box(List<RayPrimitive> prims, Vector3 p, Vector3 u, Vector3 v, Vector3 w)
	{
		void Side(Vector3 at, Vector3 s, Vector3 t) { Add(prims, at, at + s, at + s + t); Add(prims, at, at + s + t, at + t); }
		Side(p + w, u, v); Side(p, u, w); Side(p + v, u, w); Side(p, v, w); Side(p + u, v, w);
	}

	public MemoryPointSource NewScan(string name, string? crs) => new(name, Origin, crs);

	/// <summary>From above, as a drone or an aircraft sees it: straight down and at 45 degrees from four sides.</summary>
	public void Overhead(MemoryPointSource into, double spacing)
	{
		double width = Extent[2] - Extent[0], depth = Extent[3] - Extent[1];
		var reach = High - Low + 5;
		(double X, double Y)[] tilts = [(0, 0), (1, 0), (-1, 0), (0, 1), (0, -1)];
		int columns = (int)(width / spacing), rows = (int)(depth / spacing);
		foreach (var (tx, ty) in tilts)
		{
			var direction = Vector3.Normalize(new((float)tx, (float)ty, -1));
			Trace(into, rows, (row, random, emit) =>
			{
				for (int column = 0; column < columns; ++column)
				{
					//aimed at a point on the ground, so that every direction covers the same area
					double x = (column + random.Next()) * spacing, y = (row + random.Next()) * spacing;
					var from = new Vector3((float)(x - tx * reach), (float)(y - ty * reach), Low + reach);
					emit(from, direction, ref random);
				}
			}, float.MaxValue);
		}
	}

	/// <summary>From stations two metres above the ground wherever there is no building.</summary>
	public void Street(MemoryPointSource into, double spacing, int rays, float range = 80)
	{
		var stations = new List<Vector3>();
		for (double y = spacing / 2; y < Extent[3] - Extent[1]; y += spacing)
			for (double x = spacing / 2; x < Extent[2] - Extent[0]; x += spacing)
			{
				var from = new Vector3((float)x, (float)y, High + 10);
				var free = true;
				//crowns above a street do not keep a scanner away
				while (free && Scene.ClosestHit(from, -Vector3.UnitZ, 1e-3f, float.MaxValue, RayScene.MaskStatic, out var hit))
				{
					from.Z -= hit.T;
					if (Groups[hit.Group].Kind == Kind.Ground) { stations.Add(from + new Vector3(0, 0, 2)); break; }
					free = Groups[hit.Group].Kind == Kind.Tree;
				}
			}
		Trace(into, stations.Count, (station, random, emit) =>
		{
			var turn = random.Next();
			for (int i = 0; i < rays; ++i)
			{
				double z = 1 - 2 * (i + random.Next()) / rays, r = Math.Sqrt(Math.Max(0, 1 - z * z)), angle = 2 * Math.PI * (turn + i * 0.6180339887498949);
				emit(stations[station], new((float)(r * Math.Cos(angle)), (float)(r * Math.Sin(angle)), (float)z), ref random);
			}
		}, range);
	}

	delegate void Emit(Vector3 from, Vector3 direction, ref SurfaceSample.Xoshiro random);

	void Trace(MemoryPointSource into, int jobs, Action<int, SurfaceSample.Xoshiro, Emit> job, float range)
	{
		var results = new MemoryPointSource.Point[jobs][];
		var run = ++Runs;
		Work.For(0, jobs, index =>
		{
			var points = new List<MemoryPointSource.Point>();
			job(index, new((uint)ThinnedCloud.Hash(Seed * 1_000_003UL + run * 7919UL + (ulong)index)), Shoot);
			results[index] = [.. points];

			void Shoot(Vector3 from, Vector3 direction, ref SurfaceSample.Xoshiro random)
			{
				var travelled = 0f;
				while (Scene.ClosestHit(from, direction, 1e-3f, range - travelled, RayScene.MaskStatic, out var hit))
				{
					var group = Groups[hit.Group];
					var t = hit.T;
					if (group.Kind == Kind.Tree)
					{
						//somewhere in the crown, or through it
						var depth = (float)(-CrownDepth * Math.Log(1 - random.Next()));
						if (Scene.ClosestHit(from, direction, t + 1e-3f, t + depth, RayScene.MaskStatic, out var exit))
						{
							from += exit.T * direction;
							travelled += exit.T;
							if (Groups[exit.Group].Kind == Kind.Tree) continue;
							(t, group) = (0, Groups[exit.Group]);
						}
						else t += depth;
					}
					t += (float)(Noise * Math.Sqrt(-2 * Math.Log(1 - random.Next())) * Math.Cos(2 * Math.PI * random.Next()));
					if (random.Next() < Outliers) t *= (float)(0.3 + random.Next());
					var p = from + t * direction;
					if (p.X < 0 || p.Y < 0 || p.X > Extent[2] - Origin[0] || p.Y > Extent[3] - Origin[1]) return;
					var shade = (int)(16 * random.Next()) - 8;
					points.Add(new(p.X, p.Y, p.Z, Shade(group.R, shade), Shade(group.G, shade), Shade(group.B, shade),
						group.Kind switch { Kind.Ground => 2, Kind.Building => 6, Kind.Tree => 5, _ => 1 }));
					return;
				}
			}
		});
		into.Chunks.AddRange(results);
	}

	static byte Shade(byte value, int by) => (byte)Math.Clamp(value + by, 0, 255);
}
