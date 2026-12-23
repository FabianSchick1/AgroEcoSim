using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Agro;

/// <summary>Reads the triangles of a PLY file, text or binary of either byte order. Properties other than position and
/// face corners are skipped. The format defines neither a unit nor an up axis.</summary>
public static class PlyReader
{
	enum Encoding3 { Text, Little, Big }

	readonly record struct Property(string Name, char Type, char CountType)
	{
		public bool IsList => CountType != 0;
	}

	sealed record Element(string Name, long Count, List<Property> Properties);

	public static bool Matches(ReadOnlySpan<byte> source) => source.StartsWith("ply\n"u8) || source.StartsWith("ply\r"u8);

	/// <summary>One letter per type: lower case signed, upper case unsigned, f and d floating point.</summary>
	static char TypeOf(string name) => name switch
	{
		"char" or "int8" => 'b', "uchar" or "uint8" => 'B',
		"short" or "int16" => 's', "ushort" or "uint16" => 'S',
		"int" or "int32" => 'i', "uint" or "uint32" => 'I',
		"float" or "float32" => 'f', "double" or "float64" => 'd',
		_ => throw new InvalidDataException($"The PLY file uses the unknown type '{name}'."),
	};

	ref struct Values(ReadOnlySpan<byte> data, Encoding3 encoding)
	{
		ReadOnlySpan<byte> Data = data;

		public double Next(char type)
		{
			if (encoding == Encoding3.Text)
			{
				Data = Data.TrimStart(" \t\r\n"u8);
				if (!Utf8Parser.TryParse(Data, out double value, out var used)) throw new InvalidDataException("The PLY file ends early or holds something that is not a number.");
				Data = Data[used..];
				return value;
			}
			var size = type switch { 'b' or 'B' => 1, 's' or 'S' => 2, 'd' => 8, _ => 4 };
			if (Data.Length < size) throw new InvalidDataException("The PLY file ends early.");
			var d = Data;
			Data = Data[size..];
			var little = encoding == Encoding3.Little;
			return type switch
			{
				'b' => (sbyte)d[0],
				'B' => d[0],
				's' => little ? BinaryPrimitives.ReadInt16LittleEndian(d) : BinaryPrimitives.ReadInt16BigEndian(d),
				'S' => little ? BinaryPrimitives.ReadUInt16LittleEndian(d) : BinaryPrimitives.ReadUInt16BigEndian(d),
				'i' => little ? BinaryPrimitives.ReadInt32LittleEndian(d) : BinaryPrimitives.ReadInt32BigEndian(d),
				'I' => little ? BinaryPrimitives.ReadUInt32LittleEndian(d) : BinaryPrimitives.ReadUInt32BigEndian(d),
				'f' => little ? BinaryPrimitives.ReadSingleLittleEndian(d) : BinaryPrimitives.ReadSingleBigEndian(d),
				_ => little ? BinaryPrimitives.ReadDoubleLittleEndian(d) : BinaryPrimitives.ReadDoubleBigEndian(d),
			};
		}
	}

	public static MeshModel Read(ReadOnlySpan<byte> source)
	{
		var elements = Header(ref source, out var encoding);
		var values = new Values(source, encoding);
		var builder = new MeshPartBuilder();
		var polygon = new List<int>();
		foreach (var element in elements)
		{
			var properties = element.Properties;
			var isVertex = element.Name == "vertex";
			var isFace = element.Name == "face";
			Span<double> point = [double.NaN, double.NaN, double.NaN];
			for (long row = 0; row < element.Count; ++row)
			{
				foreach (var property in properties)
				{
					if (property.IsList)
					{
						var count = (int)values.Next(property.CountType);
						var corners = isFace && property.Name is "vertex_indices" or "vertex_index";
						polygon.Clear();
						for (int i = 0; i < count; ++i)
						{
							var value = values.Next(property.Type);
							if (corners) polygon.Add((int)value);
						}
						if (corners) builder.Add([.. polygon]);
						continue;
					}
					var number = values.Next(property.Type);
					if (isVertex && property.Name is "x" or "y" or "z") point[property.Name[0] - 'x'] = number;
				}
				if (!isVertex) continue;
				if (!double.IsFinite(point[0] + point[1] + point[2])) throw new InvalidDataException("The PLY file has a vertex without a position.");
				foreach (var coordinate in point) builder.Positions.Add(coordinate);
			}
		}
		return builder.Build();
	}

	static List<Element> Header(ref ReadOnlySpan<byte> source, out Encoding3 encoding)
	{
		encoding = Encoding3.Text;
		var elements = new List<Element>();
		while (true)
		{
			var end = source.IndexOf((byte)'\n');
			if (end < 0) throw new InvalidDataException("The PLY header does not end.");
			var words = Encoding.ASCII.GetString(source[..end]).Split((char[])[' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
			source = source[(end + 1)..];
			if (words.Length == 0) continue;
			switch (words[0])
			{
				case "end_header": return elements;
				case "format" when words.Length > 1:
					encoding = words[1] switch
					{
						"ascii" => Encoding3.Text,
						"binary_little_endian" => Encoding3.Little,
						"binary_big_endian" => Encoding3.Big,
						_ => throw new InvalidDataException($"The PLY format '{words[1]}' is unknown."),
					};
					break;
				case "element" when words.Length > 2 && long.TryParse(words[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count):
					elements.Add(new(words[1], count, []));
					break;
				case "property" when elements.Count > 0 && words.Length > 4 && words[1] == "list":
					elements[^1].Properties.Add(new(words[4], TypeOf(words[3]), TypeOf(words[2])));
					break;
				case "property" when elements.Count > 0 && words.Length > 2:
					elements[^1].Properties.Add(new(words[2], TypeOf(words[1]), '\0'));
					break;
			}
		}
	}
}
