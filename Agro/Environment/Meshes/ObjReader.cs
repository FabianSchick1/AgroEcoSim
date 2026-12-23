using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Agro;

/// <summary>Reads vertices, faces and object names of a Wavefront OBJ. Materials, normals and texture coordinates
/// are not needed to place a mesh and are skipped. The format defines neither a unit nor an up axis.</summary>
public static class ObjReader
{
	public static bool Matches(string head)
	{
		foreach (var line in head.Split('\n', 4096))
			if (line.StartsWith("v ", StringComparison.Ordinal) && line.Split((char[])[' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries).Length >= 4)
				return true;
		return false;
	}

	public static MeshModel Read(ReadOnlySpan<byte> source)
	{
		var builder = new MeshPartBuilder();
		var polygon = new List<int>();
		var lineNumber = 0;
		while (!source.IsEmpty)
		{
			++lineNumber;
			var end = source.IndexOf((byte)'\n');
			var line = end < 0 ? source : source[..end];
			source = end < 0 ? [] : source[(end + 1)..];

			var keyword = Token(ref line);
			if (keyword.SequenceEqual("v"u8))
				for (int k = 0; k < 3; ++k)
				{
					var token = Token(ref line);
					if (!Utf8Parser.TryParse(token, out double value, out var used) || used != token.Length || !double.IsFinite(value))
						throw new InvalidDataException($"Line {lineNumber}: a vertex needs three numbers.");
					builder.Positions.Add(value);
				}
			else if (keyword.SequenceEqual("f"u8))
			{
				polygon.Clear();
				for (var token = Token(ref line); !token.IsEmpty; token = Token(ref line))
				{
					//"position/texture/normal"; a negative number counts back from the last vertex
					if (!Utf8Parser.TryParse(token, out int index, out _) || index == 0)
						throw new InvalidDataException($"Line {lineNumber}: a face corner is not a number.");
					polygon.Add(index > 0 ? index - 1 : builder.VertexCount + index);
				}
				builder.Add([.. polygon]);
			}
			else if (keyword.SequenceEqual("o"u8) || keyword.SequenceEqual("g"u8))
			{
				var name = Encoding.UTF8.GetString(line).Trim();
				if (name.Length > 0) builder.Begin(name);
			}
		}
		return builder.Build();
	}

	static ReadOnlySpan<byte> Token(ref ReadOnlySpan<byte> line)
	{
		line = line.TrimStart(" \t\r"u8);
		var end = line.IndexOfAny(" \t\r"u8);
		var token = end < 0 ? line : line[..end];
		line = end < 0 ? [] : line[end..];
		return token;
	}
}
