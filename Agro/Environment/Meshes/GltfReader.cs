using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Agro;

/// <summary>
/// Reads the triangles of a glTF 2.0 scene, as GLB or as a <c>.gltf</c> whose buffers are embedded, with or without
/// Draco compression. Metres and y-up by definition of the format.
/// </summary>
public static class GltfReader
{
	const uint Magic = 0x46546C67, JsonChunk = 0x4E4F534A, BinaryChunk = 0x004E4942;
	const int MaxDepth = 64;

	public static bool Matches(ReadOnlySpan<byte> source, string head) =>
		(source.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(source) == Magic)
		|| (head.AsSpan().TrimStart().StartsWith("{") && (head.Contains("\"asset\"", StringComparison.Ordinal) || head.Contains("\"bufferViews\"", StringComparison.Ordinal)));

	readonly record struct Job(string Name, JsonElement Primitive, double[] Transform);

	public static MeshModel Read(byte[] source)
	{
		var json = source.AsMemory();
		ReadOnlyMemory<byte> binary = default;
		if (BinaryPrimitives.ReadUInt32LittleEndian(source) == Magic)
		{
			if (BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan(4)) != 2) throw new InvalidDataException("Only glTF 2.0 is supported.");
			json = default;
			for (long at = 12; at + 8 <= source.Length;)
			{
				var length = BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan((int)at));
				var type = BinaryPrimitives.ReadUInt32LittleEndian(source.AsSpan((int)at + 4));
				if (at + 8 + length > source.Length) throw new InvalidDataException("The GLB file ends early.");
				var chunk = source.AsMemory((int)at + 8, (int)length);
				if (type == JsonChunk && json.IsEmpty) json = chunk;
				else if (type == BinaryChunk && binary.IsEmpty) binary = chunk;
				at += 8 + length;
			}
		}

		if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
		try
		{
			using var document = JsonDocument.Parse(json);
			return new Scene(document.RootElement, binary).Read();
		}
		catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException or ArgumentException)
		{
			throw new InvalidDataException($"The glTF file is damaged: {e.Message}", e);
		}
	}

	sealed class Scene(JsonElement root, ReadOnlyMemory<byte> binary)
	{
		readonly ReadOnlyMemory<byte>[] Buffers = LoadBuffers(root, binary);

		public MeshModel Read()
		{
			var jobs = new List<Job>();
			double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
			foreach (var node in Roots()) Visit(node, identity, 0, jobs);

			var parts = new MeshPart?[jobs.Count];
			try
			{
				Parallel.For(0, parts.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) },
					i => parts[i] = Decode(jobs[i]));
			}
			catch (AggregateException e) when (e.InnerException != null)
			{
				throw e.InnerException is InvalidDataException or NotSupportedException
					? new InvalidDataException(e.InnerException.Message, e.InnerException) : new InvalidDataException($"The glTF file is damaged: {e.InnerException.Message}", e);
			}
			return new MeshModel { Parts = Array.FindAll(parts, p => p != null)!, Unit = 1.0, Up = UpAxis.Y }.Checked();
		}

		static ReadOnlyMemory<byte>[] LoadBuffers(JsonElement root, ReadOnlyMemory<byte> binary)
		{
			if (!root.TryGetProperty("buffers", out var list)) return [];
			var result = new ReadOnlyMemory<byte>[list.GetArrayLength()];
			for (int i = 0; i < result.Length; ++i)
			{
				if (!list[i].TryGetProperty("uri", out var uri)) { result[i] = binary; continue; }
				var text = uri.GetString()!;
				var comma = text.IndexOf(";base64,", StringComparison.Ordinal);
				if (!text.StartsWith("data:", StringComparison.Ordinal) || comma < 0)
					throw new InvalidDataException("The glTF file keeps its geometry in a second file. Export it as a single .glb instead.");
				result[i] = Convert.FromBase64String(text[(comma + 8)..]);
			}
			return result;
		}

		IEnumerable<int> Roots()
		{
			if (root.TryGetProperty("scenes", out var scenes) && scenes.GetArrayLength() > 0)
			{
				var scene = scenes[root.TryGetProperty("scene", out var active) ? active.GetInt32() : 0];
				if (scene.TryGetProperty("nodes", out var nodes))
					foreach (var node in nodes.EnumerateArray()) yield return node.GetInt32();
				yield break;
			}
			if (!root.TryGetProperty("nodes", out var all)) yield break;
			var isChild = new bool[all.GetArrayLength()];
			foreach (var node in all.EnumerateArray())
				if (node.TryGetProperty("children", out var children))
					foreach (var child in children.EnumerateArray()) isChild[child.GetInt32()] = true;
			for (int i = 0; i < isChild.Length; ++i)
				if (!isChild[i]) yield return i;
		}

		void Visit(int index, double[] parent, int depth, List<Job> jobs)
		{
			if (depth > MaxDepth) throw new InvalidDataException("The nodes of the glTF file are nested too deeply.");
			var node = root.GetProperty("nodes")[index];
			var world = Multiply(parent, Local(node));
			if (node.TryGetProperty("mesh", out var meshIndex))
			{
				var mesh = root.GetProperty("meshes")[meshIndex.GetInt32()];
				var name = NameOf(node) ?? NameOf(mesh) ?? $"mesh{meshIndex.GetInt32()}";
				foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
					jobs.Add(new(name, primitive, world));
			}
			if (node.TryGetProperty("children", out var children))
				foreach (var child in children.EnumerateArray()) Visit(child.GetInt32(), world, depth + 1, jobs);
		}

		static string? NameOf(JsonElement e) => e.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } text ? text : null;

		/// <summary>Row-major 3x4.</summary>
		static double[] Local(JsonElement node)
		{
			if (node.TryGetProperty("matrix", out var matrix))
			{
				var m = Numbers(matrix);	//column-major
				return [m[0], m[4], m[8], m[12], m[1], m[5], m[9], m[13], m[2], m[6], m[10], m[14]];
			}
			var t = node.TryGetProperty("translation", out var translation) ? Numbers(translation) : [0, 0, 0];
			var q = node.TryGetProperty("rotation", out var rotation) ? Numbers(rotation) : [0, 0, 0, 1];
			var s = node.TryGetProperty("scale", out var scale) ? Numbers(scale) : [1, 1, 1];
			double x = q[0], y = q[1], z = q[2], w = q[3];
			return [
				(1 - 2 * (y * y + z * z)) * s[0], 2 * (x * y - z * w) * s[1], 2 * (x * z + y * w) * s[2], t[0],
				2 * (x * y + z * w) * s[0], (1 - 2 * (x * x + z * z)) * s[1], 2 * (y * z - x * w) * s[2], t[1],
				2 * (x * z - y * w) * s[0], 2 * (y * z + x * w) * s[1], (1 - 2 * (x * x + y * y)) * s[2], t[2]];
		}

		static double[] Numbers(JsonElement array)
		{
			var result = new double[array.GetArrayLength()];
			for (int i = 0; i < result.Length; ++i) result[i] = array[i].GetDouble();
			return result;
		}

		static double[] Multiply(double[] a, double[] b)
		{
			var r = new double[12];
			for (int i = 0; i < 3; ++i)
				for (int j = 0; j < 4; ++j)
					r[4 * i + j] = a[4 * i] * b[j] + a[4 * i + 1] * b[4 + j] + a[4 * i + 2] * b[8 + j] + (j == 3 ? a[4 * i + 3] : 0);
			return r;
		}

		MeshPart? Decode(Job job)
		{
			var primitive = job.Primitive;
			var mode = primitive.TryGetProperty("mode", out var m) ? m.GetInt32() : 4;
			if (mode is < 4 or > 6) return null;	//points and lines have no surface

			double[] positions;
			int[] indices;
			if (primitive.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("KHR_draco_mesh_compression", out var draco))
			{
				var decoded = DracoDecoder.Decode(View(draco.GetProperty("bufferView").GetInt32(), out _));
				positions = Array.ConvertAll(decoded.Positions, v => (double)v);
				indices = decoded.Indices;
			}
			else
			{
				positions = Positions(primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32());
				indices = primitive.TryGetProperty("indices", out var accessor) ? Indices(accessor.GetInt32()) : Sequence(positions.Length / 3);
			}
			if (mode != 4) indices = Unroll(indices, fan: mode == 6);

			var t = job.Transform;
			for (int i = 0; i < positions.Length; i += 3)
			{
				double x = positions[i], y = positions[i + 1], z = positions[i + 2];
				positions[i] = t[0] * x + t[1] * y + t[2] * z + t[3];
				positions[i + 1] = t[4] * x + t[5] * y + t[6] * z + t[7];
				positions[i + 2] = t[8] * x + t[9] * y + t[10] * z + t[11];
			}
			//a node that mirrors its mesh turns the triangles inside out
			if (Matrix3.Determinant([t[0], t[1], t[2], t[4], t[5], t[6], t[8], t[9], t[10]]) < 0)
				for (int i = 0; i + 2 < indices.Length; i += 3) (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
			return new(job.Name, positions, indices);
		}

		static int[] Sequence(int count)
		{
			var result = new int[count - count % 3];
			for (int i = 0; i < result.Length; ++i) result[i] = i;
			return result;
		}

		static int[] Unroll(int[] corners, bool fan)
		{
			var result = new List<int>(3 * corners.Length);
			for (int i = 0; i + 2 < corners.Length; ++i)
			{
				var (a, b, c) = fan ? (corners[0], corners[i + 1], corners[i + 2])
					: (i & 1) == 0 ? (corners[i], corners[i + 1], corners[i + 2]) : (corners[i + 1], corners[i], corners[i + 2]);
				if (a == b || b == c || a == c) continue;
				result.Add(a); result.Add(b); result.Add(c);
			}
			return [.. result];
		}

		ReadOnlyMemory<byte> View(int index, out int stride)
		{
			var view = root.GetProperty("bufferViews")[index];
			if (view.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("EXT_meshopt_compression", out _))
				throw new InvalidDataException("The glTF file is compressed with meshopt, which is not supported. Export it uncompressed or with Draco.");
			var offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
			stride = view.TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0;
			return Buffers[view.GetProperty("buffer").GetInt32()].Slice(offset, view.GetProperty("byteLength").GetInt32());
		}

		ReadOnlyMemory<byte> Accessor(int index, out int count, out int type, out int stride, out JsonElement accessor)
		{
			accessor = root.GetProperty("accessors")[index];
			if (accessor.TryGetProperty("sparse", out _)) throw new InvalidDataException("The glTF file uses sparse accessors, which are not supported.");
			count = accessor.GetProperty("count").GetInt32();
			type = accessor.GetProperty("componentType").GetInt32();
			var data = View(accessor.GetProperty("bufferView").GetInt32(), out stride);
			return data[(accessor.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0)..];
		}

		static int SizeOf(int type) => type switch { 5120 or 5121 => 1, 5122 or 5123 => 2, 5125 or 5126 => 4, _ => throw new InvalidDataException("The glTF file uses an unknown number type.") };

		double[] Positions(int index)
		{
			var data = Accessor(index, out var count, out var type, out var stride, out var accessor).Span;
			var size = SizeOf(type);
			if (stride == 0) stride = 3 * size;
			var normalized = accessor.TryGetProperty("normalized", out var n) && n.GetBoolean();
			var result = new double[3 * count];
			for (int i = 0; i < count; ++i)
				for (int k = 0; k < 3; ++k)
				{
					var at = data[(i * stride + k * size)..];
					result[3 * i + k] = type switch
					{
						5126 => BinaryPrimitives.ReadSingleLittleEndian(at),
						5120 => normalized ? Math.Max((sbyte)at[0] / 127.0, -1) : (sbyte)at[0],
						5121 => normalized ? at[0] / 255.0 : at[0],
						5122 => normalized ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(at) / 32767.0, -1) : BinaryPrimitives.ReadInt16LittleEndian(at),
						5123 => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(at) / 65535.0 : BinaryPrimitives.ReadUInt16LittleEndian(at),
						_ => throw new InvalidDataException("The positions of the glTF file have an unknown number type."),
					};
				}
			return result;
		}

		int[] Indices(int index)
		{
			var data = Accessor(index, out var count, out var type, out var stride, out _).Span;
			var size = SizeOf(type);
			if (stride == 0) stride = size;
			var result = new int[count];
			for (int i = 0; i < count; ++i)
			{
				var at = data[(i * stride)..];
				result[i] = size switch { 1 => at[0], 2 => BinaryPrimitives.ReadUInt16LittleEndian(at), _ => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(at)) };
			}
			return result;
		}
	}
}
