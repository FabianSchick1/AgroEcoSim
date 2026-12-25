using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Agro;

/// <summary>What part of a scan is reconstructed (min easting, northing, max easting, northing), and where it matters most.</summary>
public sealed record ScanArea(double[] Extent, double FocusE, double FocusN)
{
	/// <summary>Points are kept in cells of this many centimetres within the distance, metres, from the focus.</summary>
	public static readonly (double Within, float Cell)[] Levels = [(50, 0.05f), (150, 0.1f), (double.MaxValue, 0.2f)];
	/// <summary>Longest side of the area, metres.</summary>
	public const double MaxSide = 600;

	public int LevelAt(double e, double n)
	{
		var distance = (e - FocusE) * (e - FocusE) + (n - FocusN) * (n - FocusN);
		var level = 0;
		while (level < Levels.Length - 1 && distance > Levels[level].Within * Levels[level].Within) ++level;
		return level;
	}
}

/// <summary>
/// The points of a scan reduced to one per cell, each the mean of what fell into it. Coordinates are easting, northing
/// and height relative to <see cref="Origin"/>.
/// </summary>
public sealed class ThinnedCloud
{
	public const int MaxPoints = 30_000_000;

	public required double[] Origin { get; init; }
	public required float[] X { get; init; }
	public required float[] Y { get; init; }
	public required float[] Z { get; init; }
	/// <summary>Three bytes per point, or null when the scan has no colours.</summary>
	public byte[]? Colour { get; set; }
	/// <summary>Which points have a colour; null when all or none have.</summary>
	public bool[]? Coloured { get; set; }
	public required PointClass[] Class { get; init; }
	/// <summary>How much larger the cells are than planned, because the scan was too dense for them.</summary>
	public required double CellFactor { get; init; }
	public long Read { get; init; }
	public int Count => X.Length;

	struct Cell
	{
		/// <summary>Sums of the offsets from the cell's lower corner.</summary>
		public float X, Y, Z;
		public uint Points, R, G, B, Coloured;
		public ushort Ground, Building, Vegetation;
	}

	/// <summary>Turns a point of the file into easting, northing and height; false for one that cannot be converted.</summary>
	public delegate bool Transform(double x, double y, double z, out double e, out double n, out double h);

	/// <exception cref="InvalidDataException">No point lies inside the area.</exception>
	public static ThinnedCloud From(IPointSource source, Transform transform, ScanArea area, CancellationToken stop, int limit = MaxPoints, Action<double>? progress = null)
	{
		var extent = area.Extent;
		//heights relative to a level far below any ground, so that cell numbers stay positive
		const double Below = 1000;
		double oe = Math.Floor(extent[0]), on = Math.Floor(extent[1]);
		var oh = double.NaN;
		var grid = new CellTable();
		var factor = 1.0;
		long read = 0;

		source.Read(block =>
		{
			for (int i = 0; i < block.Count; ++i)
			{
				++read;
				if (block.Class[i] is 7 or 18) continue;	//noise
				if (!transform(block.X[i], block.Y[i], block.Z[i], out var e, out var n, out var h)) continue;
				if (!(e >= extent[0] && e < extent[2] && n >= extent[1] && n < extent[3]) || !double.IsFinite(h)) continue;
				if (double.IsNaN(oh)) oh = Math.Floor(h);
				if (Math.Abs(h - oh) >= Below) continue;
				var level = area.LevelAt(e, n);
				var size = ScanArea.Levels[level].Cell * factor;
				double x = (e - oe) / size, y = (n - on) / size, z = (h - oh + Below) / size;
				long cx = (long)x, cy = (long)y, cz = (long)z;
				ref var cell = ref grid.At(Key(level, cx, cy, cz));
				++cell.Points;
				cell.X += (float)(x - cx); cell.Y += (float)(y - cy); cell.Z += (float)(z - cz);
				if (source.HasColour)
				{
					++cell.Coloured;
					cell.R += block.R[i]; cell.G += block.G[i]; cell.B += block.B[i];
				}
				switch (block.Class[i])
				{
					case 2 or 11: Vote(ref cell.Ground); break;
					case 6: Vote(ref cell.Building); break;
					case 3 or 4 or 5: Vote(ref cell.Vegetation); break;
				}
				if (grid.Count <= limit) continue;
				grid = Coarser(grid, factor, factor * Math.Sqrt(2));
				factor *= Math.Sqrt(2);
			}
			progress?.Invoke(Math.Min(1, (double)read / Math.Max(1, source.Count)));
		}, stop);
		if (grid.Count == 0) throw new InvalidDataException("No point of the scan lies inside the chosen area.");

		var keys = grid.Keys.AsSpan(0, grid.Count).ToArray();
		var order = new int[keys.Length];
		for (int i = 0; i < order.Length; ++i) order[i] = i;
		Array.Sort(keys, order);
		var result = new ThinnedCloud
		{
			Origin = [oe, on, oh], X = new float[keys.Length], Y = new float[keys.Length], Z = new float[keys.Length],
			Class = new PointClass[keys.Length], Colour = source.HasColour ? new byte[3 * keys.Length] : null, CellFactor = factor, Read = read,
		};
		for (int i = 0; i < keys.Length; ++i)
		{
			ref var cell = ref grid.Cells[order[i]];
			Parts(keys[i], out var level, out var cx, out var cy, out var cz);
			var size = ScanArea.Levels[level].Cell * factor;
			result.X[i] = (float)((cx + cell.X / (double)cell.Points) * size);
			result.Y[i] = (float)((cy + cell.Y / (double)cell.Points) * size);
			result.Z[i] = (float)((cz + cell.Z / (double)cell.Points) * size - Below);
			if (result.Colour != null && cell.Coloured > 0)
			{
				result.Colour[3 * i] = (byte)(cell.R / cell.Coloured);
				result.Colour[3 * i + 1] = (byte)(cell.G / cell.Coloured);
				result.Colour[3 * i + 2] = (byte)(cell.B / cell.Coloured);
			}
			var most = Math.Max(cell.Ground, Math.Max(cell.Building, cell.Vegetation));
			result.Class[i] = 2 * most < cell.Points && most < ushort.MaxValue ? PointClass.Unknown
				: most == cell.Ground ? PointClass.Ground : most == cell.Building ? PointClass.Building : PointClass.Vegetation;
		}
		return result;
	}

	static void Vote(ref ushort votes) { if (votes < ushort.MaxValue) ++votes; }

	static ulong Key(int level, long x, long y, long z) => (ulong)level << 62 | (ulong)y << 42 | (ulong)x << 22 | (ulong)z;

	static void Parts(ulong key, out int level, out long x, out long y, out long z)
	{
		level = (int)(key >> 62);
		y = (long)(key >> 42 & 0xFFFFF);
		x = (long)(key >> 22 & 0xFFFFF);
		z = (long)(key & 0x3FFFFF);
	}

	static CellTable Coarser(CellTable old, double from, double to)
	{
		var result = new CellTable();
		for (int i = 0; i < old.Count; ++i)
		{
			ref var c = ref old.Cells[i];
			Parts(old.Keys[i], out var level, out var cx, out var cy, out var cz);
			var ratio = from / to;
			double x = (cx + c.X / (double)c.Points) * ratio, y = (cy + c.Y / (double)c.Points) * ratio, z = (cz + c.Z / (double)c.Points) * ratio;
			long nx = (long)x, ny = (long)y, nz = (long)z;
			ref var cell = ref result.At(Key(level, nx, ny, nz));
			cell.X += (float)((x - nx) * c.Points); cell.Y += (float)((y - ny) * c.Points); cell.Z += (float)((z - nz) * c.Points);
			cell.Points += c.Points; cell.Coloured += c.Coloured;
			cell.R += c.R; cell.G += c.G; cell.B += c.B;
			cell.Ground = (ushort)Math.Min(ushort.MaxValue, cell.Ground + c.Ground);
			cell.Building = (ushort)Math.Min(ushort.MaxValue, cell.Building + c.Building);
			cell.Vegetation = (ushort)Math.Min(ushort.MaxValue, cell.Vegetation + c.Vegetation);
		}
		return result;
	}

	/// <summary>A hash table from cell number to cell, in the order the cells were first met.</summary>
	sealed class CellTable
	{
		public ulong[] Keys = new ulong[1 << 16];
		public Cell[] Cells = new Cell[1 << 16];
		public int Count;
		int[] Slots = new int[1 << 17];

		public ref Cell At(ulong key)
		{
			var mask = Slots.Length - 1;
			var slot = (int)(Hash(key) & (ulong)mask);
			for (int index; (index = Slots[slot]) != 0; slot = slot + 1 & mask)
				if (Keys[index - 1] == key) return ref Cells[index - 1];
			if (Count == Keys.Length)
			{
				var size = Math.Max(Count + 1, (int)Math.Min(2L * Count, Array.MaxLength));
				Array.Resize(ref Keys, size);
				Array.Resize(ref Cells, size);
			}
			Keys[Count] = key;
			Slots[slot] = ++Count;
			if (2L * Count > Slots.Length)
			{
				Slots = new int[2 * Slots.Length];
				mask = Slots.Length - 1;
				for (int i = 0; i < Count; ++i)
				{
					slot = (int)(Hash(Keys[i]) & (ulong)mask);
					while (Slots[slot] != 0) slot = slot + 1 & mask;
					Slots[slot] = i + 1;
				}
			}
			return ref Cells[Count - 1];
		}
	}

	internal static ulong Hash(ulong key)
	{
		key *= 0x9E3779B97F4A7C15;
		return key ^ key >> 32;
	}
}

public enum PointClass : byte { Unknown, Ground, Building, Vegetation, Dropped }
