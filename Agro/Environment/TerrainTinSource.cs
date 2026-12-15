using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AgentsSystem;

namespace Agro;

public sealed class TerrainTinSource : IEnvironmentSource
{
	public const double CellSize = 100.0;

	public string Hash { get; }
	public string Name { get; }
	public ObstacleCategory Category => ObstacleCategory.Terrain;
	public bool UsesExtent => true;
	public bool UsesGround => false;
	public long Bytes => Positions.LongLength * sizeof(double) + Triangles.LongLength * sizeof(int);
	public readonly double[] Positions;
	public readonly int[] Triangles;
	public readonly double[] Envelope;

	TerrainTinSource(string hash, string name, double[] positions, int[] triangles)
	{
		Hash = hash;
		Name = name;
		Positions = positions;
		Triangles = triangles;
		Envelope = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];
		for (int i = 0; i < positions.Length; i += 3)
			for (int k = 0; k < 3; ++k)
			{
				Envelope[k] = Math.Min(Envelope[k], positions[i + k]);
				Envelope[3 + k] = Math.Max(Envelope[3 + k], positions[i + k]);
			}
	}

	public static TerrainTinSource Read(byte[] source, string hash, string name)
	{
		var positions = new List<double>();
		var triangles = new List<int>();
		var weld = new Dictionary<(long, long, long), int>();
		var corner = new double[12];
		var inFace = false;
		var hasFourth = false;
		var span = source.AsSpan();
		var pos = 0;
		var lineNumber = 0;

		int Vertex(int k)
		{
			double e = corner[3 * k], n = corner[3 * k + 1], h = corner[3 * k + 2];
			var key = ((long)Math.Round(e * 1000.0), (long)Math.Round(n * 1000.0), (long)Math.Round(h * 1000.0));
			if (!weld.TryGetValue(key, out var index))
			{
				index = positions.Count / 3;
				weld.Add(key, index);
				positions.Add(e); positions.Add(n); positions.Add(h);
			}
			return index;
		}

		void Emit()
		{
			int a = Vertex(0), b = Vertex(1), c = Vertex(2), d = hasFourth ? Vertex(3) : c;
			if (a != b && b != c && a != c) { triangles.Add(a); triangles.Add(b); triangles.Add(c); }
			if (hasFourth && d != c && d != a && c != a) { triangles.Add(a); triangles.Add(c); triangles.Add(d); }
		}

		while (pos < span.Length)
		{
			var codeLine = NextLine(span, ref pos);
			var valueLine = NextLine(span, ref pos);
			lineNumber += 2;
			if (!Utf8Parser.TryParse(codeLine, out int code, out _))
				throw new InvalidDataException($"Line {lineNumber - 1} of the DXF is not a group code.");
			if (code == 0)
			{
				if (inFace) Emit();
				inFace = valueLine.SequenceEqual("3DFACE"u8);
				if (inFace) { Array.Clear(corner); hasFourth = false; }
				continue;
			}
			if (!inFace || code < 10 || code > 33) continue;
			var axis = code / 10 - 1;
			var k = code % 10;
			if (k > 3) continue;
			if (!Utf8Parser.TryParse(valueLine, out double value, out _))
				throw new InvalidDataException($"Line {lineNumber} of the DXF is not a number.");
			corner[3 * k + axis] = value;
			if (k == 3) hasFourth = true;
		}
		if (inFace) Emit();

		if (triangles.Count == 0)
			throw new InvalidDataException("The DXF holds no 3DFACE entities. Expected a triangulated terrain model (TIN).");
		return new TerrainTinSource(hash, name, [.. positions], [.. triangles]);
	}

	static ReadOnlySpan<byte> NextLine(ReadOnlySpan<byte> span, ref int pos)
	{
		var rest = span[pos..];
		var end = rest.IndexOf((byte)'\n');
		var line = end < 0 ? rest : rest[..end];
		pos += end < 0 ? rest.Length : end + 1;
		return line.Trim(" \t\r"u8);
	}

	public EnvironmentDataset Build(EnvironmentBuildOptions options)
	{
		var extent = options.Extent;
		var p = Positions;
		var cells = new SortedDictionary<(long N, long E), List<int>>();
		for (int t = 0; t < Triangles.Length; t += 3)
		{
			int a = 3 * Triangles[t], b = 3 * Triangles[t + 1], c = 3 * Triangles[t + 2];
			var e = (p[a] + p[b] + p[c]) / 3.0;
			var n = (p[a + 1] + p[b + 1] + p[c + 1]) / 3.0;
			if (!EnvironmentFormats.Inside(extent, e, n)) continue;
			var key = ((long)Math.Floor(n / CellSize), (long)Math.Floor(e / CellSize));
			if (!cells.TryGetValue(key, out var list)) cells[key] = list = [];
			list.Add(t);
		}
		if (cells.Count == 0)
			throw new InvalidDataException(
				$"The terrain (E {Envelope[0]:F0}-{Envelope[3]:F0}, N {Envelope[1]:F0}-{Envelope[4]:F0}) does not reach the loaded buildings" +
				(extent != null ? $" (E {extent[0]:F0}-{extent[2]:F0}, N {extent[1]:F0}-{extent[3]:F0})" : "") +
				". Wrong sheet, or a different coordinate system?");

		var positions = new List<double>();
		var indices = new List<int>();
		var objects = new List<EnvironmentObject>(cells.Count);
		var local = new Dictionary<int, int>();
		foreach (var ((cn, ce), list) in cells)
		{
			local.Clear();
			var item = new EnvironmentObject { VertexFirst = positions.Count / 3, IndexFirst = indices.Count, Parts = 1 };
			double low = double.MaxValue, high = double.MinValue;
			foreach (var t in list)
				for (int k = 0; k < 3; ++k)
				{
					var v = Triangles[t + k];
					if (!local.TryGetValue(v, out var index))
					{
						index = positions.Count / 3;
						local.Add(v, index);
						positions.Add(p[3 * v]); positions.Add(p[3 * v + 1]); positions.Add(p[3 * v + 2]);
						low = Math.Min(low, p[3 * v + 2]);
						high = Math.Max(high, p[3 * v + 2]);
					}
					indices.Add(index);
				}
			item.VertexCount = positions.Count / 3 - item.VertexFirst;
			item.IndexCounts[2] = indices.Count - item.IndexFirst;
			item.GroundHeight = low;
			item.Height = (float)(high - low);
			item.Id = string.Create(CultureInfo.InvariantCulture, $"E{ce * (long)CellSize}_N{cn * (long)CellSize}");
			item.Name = item.Id;
			objects.Add(item);
		}

		return new EnvironmentDataset(Hash, Name, ObstacleCategory.Terrain, options.Crs, [.. positions], [.. indices], [.. objects], 0, 0)
		{
			Report = new EnvironmentReport { Objects = objects.Count, Triangles = indices.Count / 3 },
		};
	}
}
