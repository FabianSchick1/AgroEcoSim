using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using LASzip.Net;

namespace Agro;

/// <summary>A LAS file of version 1.0 to 1.4, or its compressed form LAZ.</summary>
public sealed class LasPointSource : IPointSource
{
	readonly string Path;
	readonly bool Compressed;
	readonly long DataStart;
	readonly int Format, Stride, ColourAt;
	readonly double[] Scale = new double[3], Offset = new double[3];
	/// <summary>Colours are 16 bit by the standard, but some writers put 8 bit values into them.</summary>
	readonly int ColourShift;

	public string Name { get; }
	public bool HasColour { get; }
	public bool HasClasses { get; private set; }
	public string? Crs { get; }
	public long Count { get; }

	public LasPointSource(string path, string name)
	{
		Path = path;
		Name = name;
		using var stream = File.OpenRead(path);
		var header = new byte[375];
		var length = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
		if (length < 227) throw new InvalidDataException($"{name} ends within its header.");
		int minor = header[25], headerSize = U16(header, 94);
		DataStart = U32(header, 96);
		var records = U32(header, 100);
		Compressed = (header[104] & 0x80) != 0;
		Format = header[104] & 0x3F;
		Stride = U16(header, 105);
		Count = U32(header, 107);
		if (minor >= 4 && headerSize >= 375 && length >= 375 && BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(247)) is > 0 and var large) Count = (long)large;
		for (int k = 0; k < 3; ++k)
		{
			Scale[k] = F64(header, 131 + 8 * k);
			Offset[k] = F64(header, 155 + 8 * k);
			if (!double.IsFinite(Scale[k]) || Scale[k] == 0 || !double.IsFinite(Offset[k])) throw new InvalidDataException($"{name} has no usable scale in its header.");
		}
		int[] sizes = [20, 28, 26, 34, 57, 63, 30, 36, 38, 59, 67];
		if (Format >= sizes.Length || Stride < sizes[Format]) throw new InvalidDataException($"{name} uses point format {Format}, which cannot be read.");
		if (Count == 0) throw new InvalidDataException($"{name} contains no points.");
		if (!Compressed && stream.Length < DataStart + Count * Stride) throw new InvalidDataException($"{name} is shorter than its header says.");
		ColourAt = Format switch { 2 => 20, 3 or 5 => 28, 7 or 8 or 10 => 30, _ => -1 };

		Crs = SystemOf(stream, headerSize, records);
		if (Crs == null && minor >= 4 && length >= 375 && U32(header, 243) is > 0 and var extended)
			Crs = SystemOf(stream, (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(235)), extended, true);

		//the first points tell how the optional parts are used
		bool large16 = false, coloured = false;
		Scan((block, reds) =>
		{
			for (int i = 0; i < block.Count; ++i) if (block.Class[i] > 1) HasClasses = true;
			large16 |= reds > 255;
			coloured |= reds > 0;
		}, 200_000, 0, default);
		ColourShift = large16 ? 8 : 0;
		//the format has room for colours, but not every scanner fills it
		HasColour = ColourAt > 0 && coloured;
	}

	static ushort U16(byte[] d, int at) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(at));
	static uint U32(byte[] d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at));
	static double F64(byte[] d, int at) => BinaryPrimitives.ReadDoubleLittleEndian(d.AsSpan(at));

	/// <summary>The coordinate system out of the variable length records: well-known text, or a GeoTIFF key.</summary>
	static string? SystemOf(Stream stream, long at, uint records, bool extended = false)
	{
		var size = extended ? 60 : 54;
		var head = new byte[size];
		string? crs = null;
		for (uint i = 0; i < records && at + size <= stream.Length; ++i)
		{
			stream.Position = at;
			stream.ReadExactly(head);
			var length = extended ? (long)BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(20)) : U16(head, 20);
			var id = U16(head, 18);
			var isProjection = Encoding.ASCII.GetString(head, 2, 16).TrimEnd('\0') == "LASF_Projection";
			if (isProjection && id is 2112 or 34735 && length is > 0 and < 1 << 20 && at + size + length <= stream.Length)
			{
				var body = new byte[length];
				stream.ReadExactly(body);
				if (id == 2112) crs = FrameDocument.CrsOfPrj(Encoding.UTF8.GetString(body)) ?? crs;
				else
					for (int key = 8; key + 8 <= body.Length; key += 8)
						//3072 is the projected system, stored in the entry itself
						if (U16(body, key) == 3072 && U16(body, key + 2) == 0 && U16(body, key + 6) is > 0 and < 32767 and var epsg) crs ??= $"EPSG:{epsg}";
			}
			at += size + length;
		}
		return crs;
	}

	public void Read(Action<PointBlock> sink, CancellationToken stop) => Scan((block, _) => sink(block), long.MaxValue, ColourShift, stop);

	/// <summary>The sink receives each block and the largest colour value met so far.</summary>
	void Scan(Action<PointBlock, int> sink, long limit, int shift, CancellationToken stop)
	{
		var block = new PointBlock();
		var largest = 0;
		var count = Math.Min(Count, limit);

		void Add(int x, int y, int z, int r, int g, int b, byte type)
		{
			var i = block.Count;
			block.X[i] = x * Scale[0] + Offset[0]; block.Y[i] = y * Scale[1] + Offset[1]; block.Z[i] = z * Scale[2] + Offset[2];
			largest = Math.Max(largest, Math.Max(r, Math.Max(g, b)));
			block.R[i] = (byte)(r >> shift); block.G[i] = (byte)(g >> shift); block.B[i] = (byte)(b >> shift);
			block.Class[i] = type;
			if (++block.Count < PointBlock.Capacity) return;
			stop.ThrowIfCancellationRequested();
			sink(block, largest);
			block.Count = 0;
		}

		if (Compressed)
		{
			var reader = laszip.create();
			if (reader.open_reader(Path, out _) != 0) throw new InvalidDataException($"{Name} cannot be decompressed: {reader.get_error()}");
			try
			{
				var p = reader.get_point_pointer();
				for (long i = 0; i < count; ++i)
				{
					if (reader.read_point() != 0) throw new InvalidDataException($"{Name} cannot be decompressed after {i} of {Count} points: {reader.get_error()}");
					Add(p.X, p.Y, p.Z, p.rgb[0], p.rgb[1], p.rgb[2], Format >= 6 ? p.extended_classification : p.classification);
				}
			}
			catch (Exception e) when (e is IndexOutOfRangeException or EndOfStreamException or ArgumentException)
			{
				throw new InvalidDataException($"{Name} is damaged.", e);
			}
			finally { reader.close_reader(); }
		}
		else
		{
			using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
			stream.Position = DataStart;
			var rows = new byte[Stride * 4096];
			for (long done = 0; done < count;)
			{
				var n = (int)Math.Min(4096, count - done);
				stream.ReadExactly(rows, 0, n * Stride);
				for (int row = 0; row < n; ++row)
				{
					var d = rows.AsSpan(row * Stride, Stride);
					int r = 0, g = 0, b = 0;
					if (ColourAt > 0)
					{
						r = BinaryPrimitives.ReadUInt16LittleEndian(d[ColourAt..]);
						g = BinaryPrimitives.ReadUInt16LittleEndian(d[(ColourAt + 2)..]);
						b = BinaryPrimitives.ReadUInt16LittleEndian(d[(ColourAt + 4)..]);
					}
					Add(BinaryPrimitives.ReadInt32LittleEndian(d), BinaryPrimitives.ReadInt32LittleEndian(d[4..]), BinaryPrimitives.ReadInt32LittleEndian(d[8..]),
						r, g, b, Format >= 6 ? d[16] : (byte)(d[15] & 31));
				}
				done += n;
			}
		}
		if (block.Count > 0) sink(block, largest);
	}
}
