using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Agro;

/// <summary>
/// Decodes positions and triangles of a Draco compressed mesh (bitstream 2.2, EdgeBreaker connectivity), the
/// compression glTF files carry as <c>KHR_draco_mesh_compression</c>.
/// </summary>
/// <remarks>
/// Follows the reference decoder of the Draco project (github.com/google/draco, Apache License 2.0) and covers only what
/// an aligned mesh needs: normals, texture coordinates and colours are neither decoded nor returned. Vertices are the
/// distinct positions of the mesh, so a vertex that lies on a texture seam comes out once.
/// </remarks>
public static class DracoDecoder
{
	const int None = -1;

	/// <summary>Symbols of the EdgeBreaker traversal, as their bit patterns.</summary>
	const uint SymbolC = 0, SymbolS = 1, SymbolL = 3, SymbolR = 5, SymbolE = 7;

	public readonly record struct Result(float[] Positions, int[] Indices);

	/// <exception cref="InvalidDataException">The data is damaged.</exception>
	/// <exception cref="NotSupportedException">The data uses a variant of the format this decoder does not cover.</exception>
	public static Result Decode(ReadOnlyMemory<byte> data)
	{
		try
		{
			return new Decoder(data.ToArray()).Run();
		}
		catch (Exception e) when (e is IndexOutOfRangeException or OverflowException or ArgumentException)
		{
			throw new InvalidDataException("The Draco data is damaged.", e);
		}
	}

	static InvalidDataException Damaged(string what) => new($"The Draco data is damaged: {what}.");
	static NotSupportedException Unsupported(string what) => new($"This Draco variant is not supported: {what}.");

	/// <summary>Little-endian reader over a byte array, with the bit reader the format nests into it.</summary>
	struct Reader(byte[] data, int position)
	{
		public readonly byte[] Data = data;
		public int Position = position;
		int Bit = 0;

		public byte Byte() => Data[Position++];
		public int Int32() { var value = BinaryPrimitives.ReadInt32LittleEndian(Data.AsSpan(Position, 4)); Position += 4; return value; }
		public float Single() { var value = BinaryPrimitives.ReadSingleLittleEndian(Data.AsSpan(Position, 4)); Position += 4; return value; }

		public uint Varint()
		{
			uint value = 0;
			for (var shift = 0; shift < 35; shift += 7)
			{
				var next = Byte();
				value |= (uint)(next & 127) << shift;
				if (next < 128)
					return value;
			}
			throw Damaged("a number is too long");
		}

		/// <summary>A length that has to fit into the rest of the data.</summary>
		public int Length()
		{
			var value = Varint();
			if (value > (uint)(Data.Length - Position))
				throw Damaged("a block is longer than the file");
			return (int)value;
		}

		//not "Position += Length()": that reads the position before the length moves it
		public void Skip(int bytes) => Position += bytes;

		public uint Bits(int count)
		{
			uint value = 0;
			for (var i = 0; i < count; ++i, ++Bit)
				value |= (uint)((Data[Position + (Bit >> 3)] >> (Bit & 7)) & 1) << i;
			return value;
		}

		public void EndBits()
		{
			Position += (Bit + 7) >> 3;
			Bit = 0;
		}
	}

	/// <summary>State of a range decoder; the encoder writes forward, so it reads its block from the end.</summary>
	struct Rans
	{
		readonly byte[] Data;
		readonly int Start;
		readonly uint Base;
		int Offset;
		uint State;

		public Rans(byte[] data, int start, int length, uint lowest)
		{
			if (length < 1)
				throw Damaged("an entropy block is empty");
			Data = data;
			Start = start;
			Base = lowest;
			var last = data[start + length - 1];
			var bytes = (last >> 6) + 1;
			if (bytes > length)
				throw Damaged("an entropy block is too short");
			Offset = start + length - bytes;
			State = 0;
			for (var i = bytes - 1; i >= 0; --i)
				State = (State << 8) | data[Offset + i];
			State = (State & ((1u << (8 * bytes - 2)) - 1)) + lowest;
		}

		/// <summary>One bit, given the probability of a zero in 1/256.</summary>
		public bool Bit(byte zero)
		{
			if (State < Base && Offset > Start)
				State = (State << 8) | Data[--Offset];
			var one = 256u - zero;
			var scaled = (State >> 8) * one;
			var rest = State & 255;
			var bit = rest < one;
			State = bit ? scaled + rest : State - scaled - one;
			return bit;
		}

		public uint Symbol(uint[] lookup, uint[] probability, uint[] cumulative, int bits)
		{
			while (State < Base && Offset > Start)
				State = (State << 8) | Data[--Offset];
			var rest = State & ((1u << bits) - 1);
			var symbol = lookup[rest];
			State = (State >> bits) * probability[symbol] + rest - cumulative[symbol];
			return symbol;
		}
	}

	struct BitCoder
	{
		const uint LowestState = 4096;
		readonly byte Zero;
		Rans Rans;

		public BitCoder(ref Reader reader)
		{
			Zero = reader.Byte();
			var length = reader.Length();
			Rans = new(reader.Data, reader.Position, length, LowestState);
			reader.Position += length;
		}

		public bool Next() => Rans.Bit(Zero);

		public static void Skip(ref Reader reader)
		{
			reader.Byte();
			reader.Skip(reader.Length());
		}
	}

	struct SymbolCoder
	{
		readonly uint[] Lookup, Probability, Cumulative;
		readonly int Bits;
		Rans Rans;

		public SymbolCoder(ref Reader reader, int symbolBits)
		{
			Bits = Math.Clamp(3 * symbolBits / 2, 12, 20);
			var count = reader.Varint();
			if (count == 0 || count / 64 > reader.Data.Length - reader.Position)
				throw Damaged("a symbol table has an impossible size");

			Probability = new uint[count];
			Cumulative = new uint[count];
			for (var i = 0; i < Probability.Length; ++i)
			{
				var entry = reader.Byte();
				var token = entry & 3;
				if (token == 3)
				{
					i += entry >> 2;	//a run of symbols that do not occur
					if (i >= Probability.Length)
						throw Damaged("a symbol table is too long");
				}
				else
				{
					var probability = (uint)entry >> 2;
					for (var b = 0; b < token; ++b)
						probability |= (uint)reader.Byte() << (8 * (b + 1) - 2);
					Probability[i] = probability;
				}
			}

			Lookup = new uint[1 << Bits];
			uint sum = 0;
			for (var i = 0; i < Probability.Length; ++i)
			{
				Cumulative[i] = sum;
				var end = sum + Probability[i];
				if (end > Lookup.Length)
					throw Damaged("a symbol table does not add up");
				Lookup.AsSpan((int)sum, (int)(end - sum)).Fill((uint)i);
				sum = end;
			}
			if (sum != Lookup.Length)
				throw Damaged("a symbol table does not add up");

			var length = reader.Length();
			Rans = new(reader.Data, reader.Position, length, 4u << Bits);
			reader.Position += length;
		}

		public uint Next() => Rans.Symbol(Lookup, Probability, Cumulative, Bits);
	}

	static uint[] Symbols(ref Reader reader, int count, int components)
	{
		var values = new uint[count];
		if (count == 0)
			return values;

		var scheme = reader.Byte();
		if (scheme == 0)	//every entry carries its own bit length
		{
			var lengths = new SymbolCoder(ref reader, 5);
			for (var i = 0; i < count; i += components)
			{
				var bits = (int)lengths.Next();
				if (bits > 32)
					throw Damaged("a value is too long");
				for (var c = 0; c < components; ++c)
					values[i + c] = reader.Bits(bits);
			}
			reader.EndBits();
		}
		else if (scheme == 1)
		{
			var bits = reader.Byte();
			if (bits is < 1 or > 18)
				throw Damaged("a symbol table has an impossible size");
			var symbols = new SymbolCoder(ref reader, bits);
			for (var i = 0; i < count; ++i)
				values[i] = symbols.Next();
		}
		else
			throw Damaged("unknown symbol coding");
		return values;
	}

	static int Next(int corner) => corner == None ? None : corner % 3 == 2 ? corner - 2 : corner + 1;
	static int Previous(int corner) => corner == None ? None : corner % 3 == 0 ? corner + 2 : corner - 1;

	/// <summary>Where the symbols of the traversal come from; the two connectivity encodings differ only here.</summary>
	interface ISymbolSource
	{
		uint Next();
		void Reached(int corner, int[] vertexOf);
		void Merge(int into, int from);
	}

	struct PlainSymbols(Reader reader) : ISymbolSource
	{
		Reader Reader = reader;

		public uint Next() => Reader.Bits(1) == 0 ? SymbolC : 1 | (Reader.Bits(2) << 1);
		public readonly void Reached(int corner, int[] vertexOf) { }
		public readonly void Merge(int into, int from) { }
	}

	/// <summary>Symbols sorted by the valence of the vertex the traversal turns around.</summary>
	struct ValenceSymbols(uint[][] contexts, int vertices) : ISymbolSource
	{
		const int MinValence = 2, MaxValence = 7;
		public const int Contexts = MaxValence - MinValence + 1;
		static readonly uint[] Pattern = [SymbolC, SymbolS, SymbolL, SymbolR, SymbolE];

		readonly int[] Left = Array.ConvertAll(contexts, x => x.Length);
		readonly int[] Valence = new int[vertices];
		int Context = None;
		uint Last = SymbolE;

		public uint Next() => Last = Context == None ? SymbolE : Pattern[contexts[Context][--Left[Context]]];

		public void Reached(int corner, int[] vertexOf)
		{
			var (tip, next, previous) = (vertexOf[corner], vertexOf[DracoDecoder.Next(corner)], vertexOf[Previous(corner)]);
			var (addTip, addNext, addPrevious) = Last switch
			{
				SymbolR => (1, 1, 2),
				SymbolL => (1, 2, 1),
				SymbolE => (2, 2, 2),
				_ => (0, 1, 1)
			};
			Valence[tip] += addTip;
			Valence[next] += addNext;
			Valence[previous] += addPrevious;
			Context = Math.Clamp(Valence[next], MinValence, MaxValence) - MinValence;
		}

		public readonly void Merge(int into, int from) => Valence[into] += Valence[from];
	}

	readonly record struct TopologySplit(int Source, int Split, bool Right);

	sealed class Decoder(byte[] data)
	{
		const int MaxParallelograms = 4;

		Reader Reader = new(data, 0);

		int Faces;
		/// <summary>The corner across the edge a corner faces, or none on a border.</summary>
		int[] Opposite = [];
		int[] VertexOf = [];
		/// <summary>The left-most corner around each vertex; a border vertex starts at its border there.</summary>
		int[] CornerOf = [];

		/// <summary>Corner at which the traversal first met each value, and the value of each vertex.</summary>
		int[] ValueCorner = [];
		int[] ValueOf = [];
		int Values;

		public Result Run()
		{
			if (!data.AsSpan(0, 5).SequenceEqual("DRACO"u8))
				throw Damaged("it does not start with a Draco header");
			Reader.Position = 5;
			var (major, minor, type, method) = (Reader.Byte(), Reader.Byte(), Reader.Byte(), Reader.Byte());
			var flags = Reader.Byte() | Reader.Byte() << 8;
			if (major != 2 || minor != 2)
				throw Unsupported($"bitstream version {major}.{minor}");
			if (type != 1)
				throw Unsupported("a point cloud");
			if (method != 1)
				throw Unsupported("sequential connectivity");
			if ((flags & 0x8000) != 0)
				SkipMetadata();

			Connectivity();
			var positions = Positions();

			var indices = new int[3 * Faces];
			for (var c = 0; c < indices.Length; ++c)
				indices[c] = ValueOf[VertexOf[c]];
			return new(positions, indices);
		}

		void SkipMetadata()
		{
			for (var attributes = Reader.Varint(); attributes > 0; --attributes)
			{
				Reader.Varint();
				SkipMetadataBlock();
			}
			SkipMetadataBlock();
		}

		void SkipMetadataBlock()
		{
			//nested blocks follow their parent depth first, each with its name in front
			SkipEntries();
			for (long open = Reader.Varint(); open > 0; --open)
			{
				Reader.Skip(Reader.Byte());
				SkipEntries();
				open += Reader.Varint();
			}
		}

		void SkipEntries()
		{
			for (var entries = Reader.Varint(); entries > 0; --entries)
			{
				Reader.Skip(Reader.Byte());
				Reader.Skip(Reader.Length());
			}
		}

		#region Connectivity
		void Connectivity()
		{
			var traversal = Reader.Byte();
			var vertices = Reader.Varint();
			var faces = Reader.Varint();
			var attributes = Reader.Byte();
			var symbols = Reader.Varint();
			var splitSymbols = Reader.Varint();
			if (faces > int.MaxValue / 3 || vertices > 3 * faces || symbols > faces || faces > symbols + symbols / 3 || splitSymbols > symbols)
				throw Damaged("the counts contradict each other");

			Faces = (int)faces;
			var maxVertices = (int)(vertices + splitSymbols);
			Opposite = new int[3 * Faces];
			VertexOf = new int[3 * Faces];
			CornerOf = new int[maxVertices];
			Array.Fill(Opposite, None);
			Array.Fill(VertexOf, None);
			Array.Fill(CornerOf, None);

			var splits = TopologySplits();
			if (traversal == 0)
			{
				var length = Reader.Length();
				var source = new PlainSymbols(new Reader(data, Reader.Position));
				Reader.Position += length;
				var starts = new BitCoder(ref Reader);
				SkipSeams(attributes);
				Traverse(ref source, ref starts, (int)symbols, splits);
			}
			else if (traversal == 2)
			{
				var starts = new BitCoder(ref Reader);
				SkipSeams(attributes);
				var contexts = new uint[ValenceSymbols.Contexts][];
				for (var i = 0; i < contexts.Length; ++i)
				{
					var count = Reader.Varint();
					if (count > faces)
						throw Damaged("the counts contradict each other");
					contexts[i] = Symbols(ref Reader, (int)count, 1);
				}
				var source = new ValenceSymbols(contexts, maxVertices);
				Traverse(ref source, ref starts, (int)symbols, splits);
			}
			else
				throw Unsupported($"connectivity encoding {traversal}");
		}

		/// <summary>Seams of the other attributes split points, never positions.</summary>
		void SkipSeams(int attributes)
		{
			for (var i = 0; i < attributes; ++i)
				BitCoder.Skip(ref Reader);
		}

		Stack<TopologySplit> TopologySplits()
		{
			var count = Reader.Varint();
			if (count > Faces)
				throw Damaged("the counts contradict each other");

			var pairs = new (int Source, int Split)[count];
			var source = 0;
			for (var i = 0; i < pairs.Length; ++i)
			{
				source = checked(source + (int)Reader.Varint());
				pairs[i] = (source, checked(source - (int)Reader.Varint()));
			}

			//the traversal runs backwards, so the last split is met first
			var splits = new Stack<TopologySplit>(pairs.Length);
			foreach (var (from, to) in pairs)
				splits.Push(new(from, to, Reader.Bits(1) == 1));
			Reader.EndBits();
			return splits;
		}

		void Join(int a, int b)
		{
			if (a == b || Opposite[a] != None || Opposite[b] != None)
				throw Damaged("an edge has more than two faces");
			Opposite[a] = b;
			Opposite[b] = a;
		}

		/// <summary>Rebuilds the faces by undoing the encoder's walk, one symbol per face.</summary>
		void Traverse<T>(ref T source, ref BitCoder starts, int symbols, Stack<TopologySplit> splits) where T : struct, ISymbolSource
		{
			var active = new Stack<int>();
			var splitCorners = new Dictionary<int, int>();
			var vertices = 0;
			var corner = 0;

			for (var id = 0; id < symbols; ++id, corner += 3)
			{
				var symbol = source.Next();
				switch (symbol)
				{
					case SymbolC:	//closes the fan around a vertex between two open edges
					{
						var a = active.Pop();
						var x = VertexOf[Next(a)];
						var b = Next(CornerOf[x]);
						Join(a, corner + 1);
						Join(b, corner + 2);
						var previous = VertexOf[Previous(a)];
						VertexOf[corner] = x;
						VertexOf[corner + 1] = VertexOf[Next(b)];
						VertexOf[corner + 2] = previous;
						CornerOf[previous] = corner + 2;
						break;
					}
					case SymbolR:
					case SymbolL:	//one new vertex on the open edge
					{
						var a = active.Pop();
						var (tip, left, right) = symbol == SymbolR ? (corner + 2, corner + 1, corner) : (corner + 1, corner, corner + 2);
						Join(tip, a);
						VertexOf[tip] = vertices;
						CornerOf[vertices++] = tip;
						var vertex = VertexOf[Previous(a)];
						VertexOf[right] = vertex;
						CornerOf[vertex] = right;
						VertexOf[left] = VertexOf[Next(a)];
						break;
					}
					case SymbolS:	//joins two open edges and merges the vertex between them
					{
						var b = active.Pop();
						if (splitCorners.Remove(id, out var split))
							active.Push(split);
						var a = active.Pop();
						Join(a, corner + 2);
						Join(b, corner + 1);
						var kept = VertexOf[Previous(a)];
						VertexOf[corner] = kept;
						VertexOf[corner + 1] = VertexOf[Next(a)];
						var previous = VertexOf[Previous(b)];
						VertexOf[corner + 2] = previous;
						CornerOf[previous] = corner + 2;

						var n = Next(b);
						var merged = VertexOf[n];
						source.Merge(kept, merged);
						CornerOf[kept] = CornerOf[merged];
						for (var first = n; n != None;)
						{
							VertexOf[n] = kept;
							n = Next(Opposite[Next(n)]);
							if (n == first)
								throw Damaged("a split closes on itself");
						}
						CornerOf[merged] = None;
						break;
					}
					case SymbolE:	//a face of its own
						for (var c = corner; c < corner + 3; ++c)
						{
							VertexOf[c] = vertices;
							CornerOf[vertices++] = c;
						}
						break;
					default:
						throw Damaged("unknown traversal symbol");
				}
				active.Push(corner);
				source.Reached(corner, VertexOf);

				if (symbol is SymbolC or SymbolS)
					continue;
				var encoderId = symbols - id - 1;
				while (splits.TryPeek(out var event_) && event_.Source >= encoderId)
				{
					if (event_.Source != encoderId || event_.Split < 0)
						throw Damaged("a split is out of order");
					splits.Pop();
					splitCorners[symbols - event_.Split - 1] = event_.Right ? Next(corner) : Previous(corner);
				}
			}

			//what is left open is either a border or the face the encoder started from
			while (active.TryPop(out var a))
				if (starts.Next())
				{
					var n = VertexOf[Next(a)];
					var b = Next(CornerOf[n]);
					var x = VertexOf[Next(b)];
					var c = Next(CornerOf[x]);
					var p = VertexOf[Next(c)];
					Join(corner, a);
					Join(corner + 1, b);
					Join(corner + 2, c);
					VertexOf[corner] = x;
					VertexOf[corner + 1] = p;
					VertexOf[corner + 2] = n;
					corner += 3;
				}

			if (corner != 3 * Faces)
				throw Damaged("faces are missing");
		}
		#endregion

		#region Positions
		readonly record struct Attribute(int Type, int DataType, int Components, int Coding);

		float[] Positions()
		{
			var decoders = Reader.Byte();
			if (decoders == 0)
				throw Damaged("it has no positions");
			var traversal = 0;
			for (var i = 0; i < decoders; ++i)
			{
				var target = (sbyte)Reader.Byte();
				var element = Reader.Byte();
				var order = Reader.Byte();
				if (i > 0)
					continue;
				if (target >= 0 || element != 0)
					throw Unsupported("positions are not stored first");
				traversal = order;
			}

			Attribute position = default;
			for (var i = 0; i < decoders; ++i)
			{
				var attributes = new Attribute[Reader.Varint()];
				for (var a = 0; a < attributes.Length; ++a)
				{
					attributes[a] = new(Reader.Byte(), Reader.Byte(), Reader.Byte(), 0);
					Reader.Byte();		//normalised
					Reader.Varint();	//id
				}
				for (var a = 0; a < attributes.Length; ++a)
					attributes[a] = attributes[a] with { Coding = Reader.Byte() };
				if (i > 0)
					continue;
				if (attributes.Length != 1)
					throw Unsupported("positions share a block with other attributes; export without that, or with a lower speed setting");
				position = attributes[0];
			}
			const int positionType = 0, floatType = 9, quantized = 2;
			if (position is not { Type: positionType, DataType: floatType, Components: 3, Coding: quantized })
				throw Unsupported("positions are not quantized floats");

			Order(traversal);
			return Dequantize(Predicted(3));
		}

		/// <summary>Visits the vertices in the order their values were written.</summary>
		void Order(int traversal)
		{
			ValueOf = new int[CornerOf.Length];
			Array.Fill(ValueOf, None);
			ValueCorner = new int[CornerOf.Length];
			var visited = new bool[Faces];
			if (traversal == 0)
				DepthFirst(visited);
			else if (traversal == 1)
				MostPredicted(visited);
			else
				throw Damaged("unknown traversal order");
		}

		void Visit(int corner)
		{
			ref var value = ref ValueOf[VertexOf[corner]];
			if (value != None)
				return;
			ValueCorner[Values] = corner;
			value = Values++;
		}

		void DepthFirst(bool[] visited)
		{
			var stack = new Stack<int>();
			for (var face = 0; face < Faces; ++face)
			{
				if (visited[face])
					continue;
				stack.Push(3 * face);
				Visit(3 * face + 1);
				Visit(3 * face + 2);
				while (stack.TryPop(out var corner))
				{
					while (corner != None && !visited[corner / 3])
					{
						visited[corner / 3] = true;
						var vertex = VertexOf[corner];
						var right = Opposite[Next(corner)];
						if (ValueOf[vertex] == None)
						{
							Visit(corner);
							if (Opposite[Next(CornerOf[vertex])] != None)	//an inner vertex: its right face is still open
							{
								corner = right;
								if (visited[corner / 3])
									throw Damaged("the traversal order is broken");
								continue;
							}
						}
						var left = Opposite[Previous(corner)];
						var goRight = right != None && !visited[right / 3];
						var goLeft = left != None && !visited[left / 3];
						if (goRight && goLeft)
							stack.Push(left);
						corner = goRight ? right : goLeft ? left : None;
					}
				}
			}
		}

		/// <summary>Prefers vertices whose position more than one neighbour can predict.</summary>
		void MostPredicted(bool[] visited)
		{
			var degree = new int[CornerOf.Length];
			var stacks = new Stack<int>[] { new(), new(), new() };
			var best = 0;

			int Priority(int corner)
			{
				var vertex = VertexOf[corner];
				return ValueOf[vertex] != None ? 0 : ++degree[vertex] > 1 ? 1 : 2;
			}

			void Defer(int corner, int priority)
			{
				stacks[priority].Push(corner);
				best = Math.Min(best, priority);
			}

			for (var face = 0; face < Faces; ++face)
			{
				stacks[0].Push(3 * face);
				best = 0;
				Visit(3 * face + 1);
				Visit(3 * face + 2);
				Visit(3 * face);
				while (true)
				{
					while (best < stacks.Length && stacks[best].Count == 0)
						++best;
					if (best == stacks.Length)
						break;
					var corner = stacks[best].Pop();
					if (visited[corner / 3])
						continue;
					while (corner != None)
					{
						visited[corner / 3] = true;
						Visit(corner);
						var right = Opposite[Next(corner)];
						var left = Opposite[Previous(corner)];
						var goRight = right != None && !visited[right / 3];
						corner = None;
						if (left != None && !visited[left / 3])
						{
							var priority = Priority(left);
							if (!goRight && priority <= best)
							{
								corner = left;
								continue;
							}
							Defer(left, priority);
						}
						if (goRight)
						{
							var priority = Priority(right);
							if (priority <= best)
								corner = right;
							else
								Defer(right, priority);
						}
					}
				}
			}
		}

		/// <summary>The quantized values: each is a prediction from earlier ones plus the stored correction.</summary>
		int[] Predicted(int components)
		{
			var prediction = (sbyte)Reader.Byte();
			if (prediction is not (-2 or 0 or 1 or 4))
				throw Unsupported($"position prediction {prediction}");
			if (prediction != -2 && Reader.Byte() != 1)
				throw Unsupported("position corrections are not wrapped");

			var values = new int[Values * components];
			var compressed = Reader.Byte();
			if (compressed > 0)
			{
				var symbols = Symbols(ref Reader, values.Length, components);
				for (var i = 0; i < values.Length; ++i)
					values[i] = Signed(symbols[i]);
			}
			else
			{
				var bytes = Reader.Byte();
				if (bytes is < 1 or > 4)
					throw Damaged("a value has an impossible size");
				for (var i = 0; i < values.Length; ++i)
				{
					uint value = 0;
					for (var b = 0; b < bytes; ++b)
						value |= (uint)Reader.Byte() << (8 * b);
					values[i] = Signed(value);
				}
			}
			if (prediction == -2)
				return values;

			//edges the encoder marked as creases do not take part in the prediction
			var creases = new bool[MaxParallelograms][];
			if (prediction == 4)
				for (var i = 0; i < creases.Length; ++i)
				{
					var count = Reader.Varint();
					if (count > 3 * Faces)
						throw Damaged("the counts contradict each other");
					creases[i] = new bool[count];
					if (count == 0)
						continue;
					var coder = new BitCoder(ref Reader);
					for (var j = 0; j < creases[i].Length; ++j)
						creases[i][j] = coder.Next();
				}

			var min = Reader.Int32();
			var max = Reader.Int32();
			var span = (long)max - min + 1;
			if (span < 1 || span > int.MaxValue)
				throw Damaged("the value range is empty");

			var used = new int[MaxParallelograms];
			Span<long> sum = stackalloc long[components];
			Span<int> candidates = stackalloc int[MaxParallelograms];
			for (var entry = 0; entry < Values; ++entry)
			{
				var target = entry * components;
				var count = 0;
				if (entry > 0 && prediction == 1)
				{
					if (Predicts(Opposite[ValueCorner[entry]], entry))
						candidates[count++] = Opposite[ValueCorner[entry]];
				}
				else if (entry > 0 && prediction == 4)
				{
					var found = Parallelograms(entry, candidates);
					for (var i = 0; i < found; ++i)
						if (!creases[found - 1][used[found - 1]++])
							candidates[count++] = candidates[i];
				}

				if (count > 0)
				{
					sum.Clear();
					for (var i = 0; i < count; ++i)
					{
						var (tip, next, previous) = Face(candidates[i]);
						for (var c = 0; c < components; ++c)
							sum[c] += (long)values[next * components + c] + values[previous * components + c] - values[tip * components + c];
					}
					for (var c = 0; c < components; ++c)
						sum[c] /= count;
				}
				else
					for (var c = 0; c < components; ++c)
						sum[c] = entry > 0 ? values[target - components + c] : 0;

				for (var c = 0; c < components; ++c)
				{
					var value = Math.Clamp(sum[c], min, max) + values[target + c];
					values[target + c] = checked((int)(value > max ? value - span : value < min ? value + span : value));
				}
			}
			return values;
		}

		static int Signed(uint symbol) => (symbol & 1) == 0 ? (int)(symbol >> 1) : -(int)(symbol >> 1) - 1;

		(int Tip, int Next, int Previous) Face(int corner)
			=> (ValueOf[VertexOf[corner]], ValueOf[VertexOf[Next(corner)]], ValueOf[VertexOf[Previous(corner)]]);

		bool Predicts(int corner, int entry)
		{
			if (corner == None)
				return false;
			var (tip, next, previous) = Face(corner);
			return tip < entry && next < entry && previous < entry;
		}

		/// <summary>Neighbouring faces around the vertex whose values are all known, leftwards first, then rightwards.</summary>
		int Parallelograms(int entry, Span<int> found)
		{
			var count = 0;
			var start = ValueCorner[entry];
			var corner = start;
			while (corner != None)
			{
				if (Predicts(Opposite[corner], entry))
				{
					found[count++] = Opposite[corner];
					if (count == MaxParallelograms)
						return count;
				}
				corner = Next(Opposite[Next(corner)]);
				if (corner == start)
					return count;
			}
			for (corner = Previous(Opposite[Previous(start)]); corner != None && corner != start; corner = Previous(Opposite[Previous(corner)]))
				if (Predicts(Opposite[corner], entry))
				{
					found[count++] = Opposite[corner];
					if (count == MaxParallelograms)
						return count;
				}
			return count;
		}

		float[] Dequantize(int[] values)
		{
			ReadOnlySpan<float> min = [Reader.Single(), Reader.Single(), Reader.Single()];
			var range = Reader.Single();
			var bits = Reader.Byte();
			if (bits is < 1 or > 30 || !float.IsFinite(range))
				throw Damaged("the quantization is invalid");
			var step = range / ((1 << bits) - 1);
			var result = new float[values.Length];
			for (var i = 0; i < values.Length; ++i)
				result[i] = values[i] * step + min[i % 3];
			return result;
		}
		#endregion
	}
}
