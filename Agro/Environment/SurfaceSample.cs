using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>
/// A dataset reduced to evenly spread points on its surface with the direction the surface faces: all that aligning
/// it needs, whatever kind of data it is.
/// </summary>
/// <remarks>
/// This is the boundary between reading a format and aligning it. A new modality takes part by producing one of these -
/// a point cloud would thin its points and estimate their normals - and nothing in the registration changes. It also
/// bounds the memory: a reconstruction of 23 million triangles is kept as a million points.
/// </remarks>
public sealed class SurfaceSample
{
	public const int DefaultCount = 1_000_000;

	/// <summary>Middle of the data in its own coordinates, which <see cref="Points"/> are relative to.</summary>
	public required double[] Pivot { get; init; }
	public required double[] Min { get; init; }
	public required double[] Max { get; init; }
	/// <summary>Flat x, y, z. Floats relative to the pivot: a hundredth of a millimetre at 100 m.</summary>
	public required float[] Points { get; init; }
	/// <summary>Flat unit normals.</summary>
	public required float[] Normals { get; init; }
	/// <summary>Surface area in square units of the file.</summary>
	public required double Area { get; init; }
	public int Count => Points.Length / 3;

	/// <summary>
	/// Spreads points over triangles so that every part of the surface gets its share, however finely it is meshed.
	/// The same triangles always give the same points.
	/// </summary>
	public static SurfaceSample Of(IReadOnlyList<MeshPart> parts, int count = DefaultCount)
	{
		double[] min = [double.MaxValue, double.MaxValue, double.MaxValue], max = [double.MinValue, double.MinValue, double.MinValue];
		var area = 0.0;
		foreach (var part in parts)
			for (int i = 0; i + 2 < part.Indices.Length; i += 3)
			{
				area += 0.5 * Cross(part, i, out _, out _, out _);
				for (int c = 0; c < 3; ++c)
					for (int k = 0; k < 3; ++k)
					{
						var value = part.Positions[3 * part.Indices[i + c] + k];
						if (value < min[k]) min[k] = value;
						if (value > max[k]) max[k] = value;
					}
			}
		double[] pivot = [0.5 * (min[0] + max[0]), 0.5 * (min[1] + max[1]), 0.5 * (min[2] + max[2])];

		var points = new List<float>(3 * count + 3);
		var normals = new List<float>(3 * count + 3);
		var random = new Xoshiro(0x9E3779B9u);
		var step = area / count;
		var next = random.Next() * step;
		var covered = 0.0;
		foreach (var part in parts)
			for (int i = 0; i + 2 < part.Indices.Length; i += 3)
			{
				var doubled = Cross(part, i, out var nx, out var ny, out var nz);
				covered += 0.5 * doubled;
				if (next >= covered || doubled <= 0) continue;
				var p = part.Positions;
				int a = 3 * part.Indices[i], b = 3 * part.Indices[i + 1], c = 3 * part.Indices[i + 2];
				for (; next < covered; next += step)
				{
					double u = random.Next(), v = random.Next();
					if (u + v > 1) (u, v) = (1 - u, 1 - v);
					for (int k = 0; k < 3; ++k)
						points.Add((float)(p[a + k] - pivot[k] + u * (p[b + k] - p[a + k]) + v * (p[c + k] - p[a + k])));
					normals.Add((float)(nx / doubled)); normals.Add((float)(ny / doubled)); normals.Add((float)(nz / doubled));
				}
			}
		return new() { Pivot = pivot, Min = min, Max = max, Points = [.. points], Normals = [.. normals], Area = area };
	}

	static double Cross(MeshPart part, int i, out double x, out double y, out double z)
	{
		var p = part.Positions;
		int a = 3 * part.Indices[i], b = 3 * part.Indices[i + 1], c = 3 * part.Indices[i + 2];
		double x1 = p[b] - p[a], y1 = p[b + 1] - p[a + 1], z1 = p[b + 2] - p[a + 2];
		double x2 = p[c] - p[a], y2 = p[c + 1] - p[a + 1], z2 = p[c + 2] - p[a + 2];
		x = y1 * z2 - z1 * y2;
		y = z1 * x2 - x1 * z2;
		z = x1 * y2 - y1 * x2;
		return Math.Sqrt(x * x + y * y + z * z);
	}

	/// <summary>A small fixed generator, so that a sample does not depend on the runtime's own.</summary>
	internal struct Xoshiro(uint seed)
	{
		uint A = seed, B = seed * 1664525u + 1013904223u, C = seed ^ 0xA5A5A5A5u, D = ~seed;

		public double Next()
		{
			var result = A + D;
			var t = B << 9;
			C ^= A; D ^= B; B ^= C; A ^= D;
			C ^= t;
			D = uint.RotateLeft(D, 11);
			return result / 4294967296.0;
		}
	}
}

/// <summary>A source that can be aligned to the layers already placed.</summary>
public interface ISurfaceSource : IEnvironmentSource
{
	SurfaceSample Surface { get; }
	/// <summary>Metres per unit and up axis, where the format defines them. A hint only: files disagree with their format.</summary>
	double? Unit { get; }
	UpAxis? Up { get; }
}
