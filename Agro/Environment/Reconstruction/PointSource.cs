using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Agro;

/// <summary>A run of points as a reader hands them on. Readers reuse the block.</summary>
public sealed class PointBlock
{
	public const int Capacity = 1 << 16;
	public readonly double[] X = new double[Capacity], Y = new double[Capacity], Z = new double[Capacity];
	public readonly byte[] R = new byte[Capacity], G = new byte[Capacity], B = new byte[Capacity];
	/// <summary>Classes as the LAS standard numbers them: 2 ground, 3 to 5 vegetation, 6 building, 7 and 18 noise. 0 when unknown.</summary>
	public readonly byte[] Class = new byte[Capacity];
	public int Count;
}

/// <summary>
/// A point cloud on disk, read from front to back as often as needed.
/// </summary>
/// <remarks>
/// This is the seam for other scan formats: a new one has to deliver points in blocks and nothing else. A scan is tens of
/// gigabytes, so no reader may keep it.
/// </remarks>
public interface IPointSource
{
	string Name { get; }
	bool HasColour { get; }
	bool HasClasses { get; }
	/// <summary>The coordinate system the file itself names, or null.</summary>
	string? Crs { get; }
	/// <summary>Points in the file; an estimate where the format does not say.</summary>
	long Count { get; }
	void Read(Action<PointBlock> sink, CancellationToken stop);
}

public static class PointFiles
{
	/// <exception cref="InvalidDataException">The file is not a point cloud this application reads.</exception>
	public static IPointSource Open(string path, string? name = null)
	{
		name ??= Path.GetFileName(path);
		var head = new byte[4096];
		int length;
		using (var stream = File.OpenRead(path)) length = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
		var start = head.AsSpan(0, length);
		if (length == 0) throw new InvalidDataException($"{name} is empty.");
		if (start.StartsWith("LASF"u8)) return new LasPointSource(path, name);
		if (PlyReader.Matches(start)) return new PlyPointSource(path, name);
		if (start.StartsWith("glTF"u8)) throw new InvalidDataException($"{name} is a mesh. Drop it on Reconstructions instead.");
		if (start.StartsWith("ASTM-E57"u8)) throw new InvalidDataException($"{name} is an E57 file, which cannot be read yet. Export the scan as LAS, LAZ or PLY.");
		if (start.IndexOf((byte)0) < 0 && TextPointSource.Matches(Encoding.UTF8.GetString(start))) return new TextPointSource(path, name);
		throw new InvalidDataException($"{name} is not a point cloud this application reads (LAS, LAZ, PLY, or text with x, y and z).");
	}
}

/// <summary>Several files of one scan, one after the other.</summary>
public sealed class JoinedPointSource(IReadOnlyList<IPointSource> parts, string name) : IPointSource
{
	public string Name => name;
	public bool HasColour { get; } = Any(parts, p => p.HasColour);
	public bool HasClasses { get; } = Any(parts, p => p.HasClasses);
	public string? Crs { get; } = SystemOf(parts);
	public long Count { get; } = Sum(parts);

	public void Read(Action<PointBlock> sink, CancellationToken stop)
	{
		foreach (var part in parts) part.Read(sink, stop);
	}

	static bool Any(IReadOnlyList<IPointSource> parts, Predicate<IPointSource> test)
	{
		foreach (var part in parts) if (test(part)) return true;
		return false;
	}

	static long Sum(IReadOnlyList<IPointSource> parts)
	{
		long count = 0;
		foreach (var part in parts) count += part.Count;
		return count;
	}

	/// <exception cref="InvalidDataException">The files are in different coordinate systems.</exception>
	static string? SystemOf(IReadOnlyList<IPointSource> parts)
	{
		string? crs = null;
		foreach (var part in parts)
		{
			if (part.Crs == null) continue;
			if (crs != null && GeoProjection.Differ(crs, part.Crs, out _, out _))
				throw new InvalidDataException("The files of this scan are in different coordinate systems.");
			crs ??= part.Crs;
		}
		return crs;
	}
}

/// <summary>Points spread over the triangles of meshes: what a perfect scan of them would see. For tests.</summary>
public sealed class SurfacePointSource(SurfaceSample sample, string name, string? crs) : IPointSource
{
	public string Name => name;
	public bool HasColour => false;
	public bool HasClasses => false;
	public string? Crs => crs;
	public long Count => sample.Count;

	public void Read(Action<PointBlock> sink, CancellationToken stop)
	{
		var block = new PointBlock();
		for (int i = 0; i < sample.Count; ++i)
		{
			block.X[block.Count] = sample.Pivot[0] + sample.Points[3 * i];
			block.Y[block.Count] = sample.Pivot[1] + sample.Points[3 * i + 1];
			block.Z[block.Count] = sample.Pivot[2] + sample.Points[3 * i + 2];
			if (++block.Count < PointBlock.Capacity) continue;
			stop.ThrowIfCancellationRequested();
			sink(block);
			block.Count = 0;
		}
		if (block.Count > 0) sink(block);
	}
}
