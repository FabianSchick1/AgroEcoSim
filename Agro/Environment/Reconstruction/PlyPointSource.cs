using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Agro;

/// <summary>The vertices of a PLY file, text or binary of either byte order. Faces are ignored.</summary>
public sealed class PlyPointSource : IPointSource
{
	readonly record struct Property(string Name, string Type, int Offset);

	readonly string Path;
	readonly long DataStart;
	/// <summary>Rows of other elements before the vertices, in a text file.</summary>
	readonly long RowsBefore;
	readonly long BytesBefore;
	readonly bool Text, Little;
	readonly List<Property> Vertex = [];
	readonly int Stride;
	readonly int[] Position = [-1, -1, -1], Colour = [-1, -1, -1];
	readonly int ClassAt = -1;

	public string Name { get; }
	public bool HasColour { get; }
	public bool HasClasses => ClassAt >= 0;
	public string? Crs => null;
	public long Count { get; }

	public PlyPointSource(string path, string name)
	{
		Path = path;
		Name = name;
		using var stream = File.OpenRead(path);
		string? element = null;
		long rows = 0;
		var size = 0;
		var found = false;
		while (true)
		{
			var line = ReadLine(stream) ?? throw new InvalidDataException($"The PLY header of {name} does not end.");
			var words = line.Split((char[])[' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
			if (words.Length == 0) continue;
			if (words[0] == "format" && words.Length > 1)
			{
				Text = words[1] == "ascii";
				Little = words[1] == "binary_little_endian";
				if (!Text && !Little && words[1] != "binary_big_endian") throw new InvalidDataException($"The PLY format '{words[1]}' is unknown.");
			}
			else if (words[0] is "element" or "end_header")
			{
				if (element == "vertex") { found = true; Count = rows; Stride = size; }
				else if (element != null && !found) { RowsBefore += rows; BytesBefore += rows * size; }
				if (words[0] == "end_header") break;
				if (words.Length < 3 || !long.TryParse(words[2], NumberStyles.None, CultureInfo.InvariantCulture, out rows))
					throw new InvalidDataException($"The PLY header of {name} cannot be read.");
				element = words[1];
				size = 0;
			}
			else if (words[0] == "property" && element != null && !found)
			{
				if (words[1] == "list")
				{
					if (element == "vertex" || !Text) throw new InvalidDataException($"{name} has lists before the end of its vertices, which cannot be read.");
					continue;
				}
				if (element == "vertex") Vertex.Add(new(words[^1].ToLowerInvariant(), words[1], size));
				size += SizeOf(words[1]);
			}
		}
		DataStart = stream.Position;
		for (int i = 0; i < Vertex.Count; ++i)
			switch (Vertex[i].Name)
			{
				case "x": Position[0] = i; break;
				case "y": Position[1] = i; break;
				case "z": Position[2] = i; break;
				case "red" or "r" or "diffuse_red" or "scalar_red": Colour[0] = i; break;
				case "green" or "g" or "diffuse_green" or "scalar_green": Colour[1] = i; break;
				case "blue" or "b" or "diffuse_blue" or "scalar_blue": Colour[2] = i; break;
				case "classification" or "class" or "scalar_classification": ClassAt = i; break;
			}
		if (Count == 0 || Array.IndexOf(Position, -1) >= 0) throw new InvalidDataException($"{name} has no points with x, y and z.");
		HasColour = Array.IndexOf(Colour, -1) < 0;
	}

	static int SizeOf(string type) => type switch
	{
		"char" or "int8" or "uchar" or "uint8" => 1,
		"short" or "int16" or "ushort" or "uint16" => 2,
		"int" or "int32" or "uint" or "uint32" or "float" or "float32" => 4,
		"double" or "float64" => 8,
		_ => throw new InvalidDataException($"The PLY file uses the unknown type '{type}'."),
	};

	/// <summary>What a colour channel of this type has to be multiplied by for 0 to 255.</summary>
	static double ColourScale(string type) => type switch
	{
		"ushort" or "uint16" => 1 / 257.0,
		"float" or "float32" or "double" or "float64" => 255.0,
		_ => 1.0,
	};

	static string? ReadLine(Stream stream)
	{
		var line = new StringBuilder();
		for (int next; (next = stream.ReadByte()) >= 0; line.Append((char)next))
			if (next == '\n') return line.ToString();
			else if (line.Length > 4096) return null;
		return null;
	}

	public void Read(Action<PointBlock> sink, CancellationToken stop)
	{
		using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
		stream.Position = DataStart;
		var block = new PointBlock();
		var values = new double[Vertex.Count];
		double[] scale = HasColour ? Array.ConvertAll(Colour, c => ColourScale(Vertex[c].Type)) : [1, 1, 1];

		void Add()
		{
			var i = block.Count;
			block.X[i] = values[Position[0]]; block.Y[i] = values[Position[1]]; block.Z[i] = values[Position[2]];
			if (HasColour)
			{
				block.R[i] = Byte(values[Colour[0]] * scale[0]);
				block.G[i] = Byte(values[Colour[1]] * scale[1]);
				block.B[i] = Byte(values[Colour[2]] * scale[2]);
			}
			block.Class[i] = ClassAt >= 0 ? Byte(values[ClassAt]) : (byte)0;
			if (++block.Count < PointBlock.Capacity) return;
			stop.ThrowIfCancellationRequested();
			sink(block);
			block.Count = 0;
		}

		if (Text)
		{
			using var reader = new StreamReader(stream, Encoding.ASCII, false, 1 << 20);
			for (long i = 0; i < RowsBefore; ++i) reader.ReadLine();
			for (long i = 0; i < Count; ++i)
			{
				var line = reader.ReadLine() ?? throw new InvalidDataException($"{Name} ends after {i} of {Count} points.");
				if (TextPointSource.Numbers(line, values) < values.Length) throw new InvalidDataException($"Point {i + 1} of {Name} cannot be read.");
				Add();
			}
		}
		else
		{
			stream.Position += BytesBefore;
			var rows = new byte[Stride * 4096];
			for (long done = 0; done < Count;)
			{
				var count = (int)Math.Min(4096, Count - done);
				var got = stream.ReadAtLeast(rows.AsSpan(0, count * Stride), count * Stride, throwOnEndOfStream: false) / Stride;
				if (got < count) throw new InvalidDataException($"{Name} ends after {done + got} of {Count} points.");
				for (int row = 0; row < count; ++row)
				{
					for (int p = 0; p < values.Length; ++p) values[p] = Value(rows.AsSpan(row * Stride + Vertex[p].Offset), Vertex[p].Type);
					Add();
				}
				done += count;
			}
		}
		if (block.Count > 0) sink(block);
	}

	double Value(ReadOnlySpan<byte> d, string type) => type switch
	{
		"float" or "float32" => Little ? BinaryPrimitives.ReadSingleLittleEndian(d) : BinaryPrimitives.ReadSingleBigEndian(d),
		"double" or "float64" => Little ? BinaryPrimitives.ReadDoubleLittleEndian(d) : BinaryPrimitives.ReadDoubleBigEndian(d),
		"uchar" or "uint8" => d[0],
		"char" or "int8" => (sbyte)d[0],
		"ushort" or "uint16" => Little ? BinaryPrimitives.ReadUInt16LittleEndian(d) : BinaryPrimitives.ReadUInt16BigEndian(d),
		"short" or "int16" => Little ? BinaryPrimitives.ReadInt16LittleEndian(d) : BinaryPrimitives.ReadInt16BigEndian(d),
		"uint" or "uint32" => Little ? BinaryPrimitives.ReadUInt32LittleEndian(d) : BinaryPrimitives.ReadUInt32BigEndian(d),
		_ => Little ? BinaryPrimitives.ReadInt32LittleEndian(d) : BinaryPrimitives.ReadInt32BigEndian(d),
	};

	internal static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
