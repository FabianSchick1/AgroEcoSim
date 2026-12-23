using System;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;

namespace Agro;

/// <summary>Reads binary and text STL. A corner is written once per triangle, so equal corners are joined again.
/// The format defines neither a unit nor an up axis.</summary>
public static class StlReader
{
	const int Header = 84, Record = 50;

	static bool IsBinary(ReadOnlySpan<byte> source) =>
		source.Length >= Header && source.Length == Header + (long)Record * BinaryPrimitives.ReadUInt32LittleEndian(source[80..]);

	public static bool Matches(ReadOnlySpan<byte> source, string head) =>
		IsBinary(source) || (head.StartsWith("solid", StringComparison.OrdinalIgnoreCase) && head.Contains("facet", StringComparison.OrdinalIgnoreCase));

	public static MeshModel Read(ReadOnlySpan<byte> source)
	{
		var positions = new List<double>();
		var indices = new List<int>();
		var known = new Dictionary<(double, double, double), int>();

		void Corner(double x, double y, double z)
		{
			if (!double.IsFinite(x + y + z)) throw new InvalidDataException("The STL file contains a corner that is not a number.");
			if (!known.TryGetValue((x, y, z), out var index))
			{
				known[(x, y, z)] = index = positions.Count / 3;
				positions.Add(x); positions.Add(y); positions.Add(z);
			}
			indices.Add(index);
		}

		if (IsBinary(source))
			for (var record = source[Header..]; record.Length >= Record; record = record[Record..])
				for (int corner = 0; corner < 3; ++corner)
				{
					var p = record[(12 + 12 * corner)..];
					Corner(BinaryPrimitives.ReadSingleLittleEndian(p), BinaryPrimitives.ReadSingleLittleEndian(p[4..]), BinaryPrimitives.ReadSingleLittleEndian(p[8..]));
				}
		else
		{
			Span<double> value = stackalloc double[3];
			while (true)
			{
				var at = source.IndexOf("vertex"u8);
				if (at < 0) break;
				source = source[(at + 6)..];
				for (int k = 0; k < 3; ++k)
				{
					source = source.TrimStart(" \t\r\n"u8);
					if (!Utf8Parser.TryParse(source, out value[k], out var used)) throw new InvalidDataException("A corner of the STL file needs three numbers.");
					source = source[used..];
				}
				Corner(value[0], value[1], value[2]);
			}
			if (indices.Count % 3 != 0) throw new InvalidDataException("The STL file ends inside a triangle.");
		}
		return new MeshModel { Parts = [new("mesh", [.. positions], [.. indices])] }.Checked();
	}
}
