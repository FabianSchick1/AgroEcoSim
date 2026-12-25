using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentsSystem;

namespace Agro;

/// <summary>What a reconstruction found, and how much of it was seen.</summary>
public sealed class ReconstructionReport
{
	public string[] Files { get; set; } = [];
	public string? Crs { get; set; }
	/// <summary>Min easting, northing, max easting, northing of the part that was reconstructed.</summary>
	public double[] Extent { get; set; } = [];
	public double[] Focus { get; set; } = [];
	public long PointsRead { get; set; }
	public int PointsUsed { get; set; }
	/// <summary>Cells were made this much larger than planned, because the scan was too large.</summary>
	public double CellFactor { get; set; }
	public bool Coloured { get; set; }
	public int Photos { get; set; }

	public int Buildings { get; set; }
	public int BuildingTriangles { get; set; }
	public double? GuessedWalls { get; set; }
	public double? GuessedRoofs { get; set; }
	/// <summary>Parts that stand out from the walls.</summary>
	public int Reliefs { get; set; }
	public int Trees { get; set; }
	public int TreeTriangles { get; set; }
	public int TerrainTriangles { get; set; }
	public double? GuessedGround { get; set; }
	/// <summary>Share of what stands above the ground that is in none of the results: cars, people, poles.</summary>
	public double? LeftOut { get; set; }

	/// <summary>How the scan got its place: "coordinates", or "fitted" to the city model.</summary>
	public string Placed { get; set; } = "";
	/// <summary>Whether the city model was used where the scan shows nothing.</summary>
	public bool UsedCityModel { get; set; }
	/// <summary>Distance between the scan and the city model, metres, where both can be compared.</summary>
	public double? OffCityModel { get; set; }
	public string? Remark { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ReconstructionReport))]
partial class ReconstructionJson : JsonSerializerContext;

/// <summary>
/// A finished reconstruction: buildings, trees and ground in one file, from which each becomes a layer like any other.
/// </summary>
/// <remarks>
/// Runs name this file and never the scan, so the scan can be deleted. Little-endian: the text "AGRECON1"; the report as
/// JSON with its length in front; whole metres of the origin as three f64; the number of layers; and per layer its category
/// (u8), its corners as three i32 in tenths of a millimetre from the origin, four bytes of appearance per corner, its
/// indices, and its objects.
/// </remarks>
public sealed class ReconstructionSource : IEnvironmentSource
{
	static ReadOnlySpan<byte> Magic => "AGRECON1"u8;
	const double Unit = 1e4;

	public string Hash { get; }
	public string Name { get; }
	public ReconstructionReport Report { get; }
	readonly Dictionary<ObstacleCategory, EnvironmentDataset> Layers = [];

	public ObstacleCategory Category => ObstacleCategory.Building;
	public bool UsesExtent => false;
	public bool UsesGround => false;
	public bool UsesKind => true;
	public long Bytes { get; }

	public static bool Matches(ReadOnlySpan<byte> source) => source.StartsWith(Magic);

	public ReconstructionSource(byte[] source, string hash, string name)
	{
		(Hash, Name) = (hash, name);
		try
		{
			using var reader = new BinaryReader(new MemoryStream(source, writable: false), Encoding.UTF8);
			reader.BaseStream.Position = Magic.Length;
			Report = JsonSerializer.Deserialize(reader.ReadBytes(reader.ReadInt32()), ReconstructionJson.Default.ReconstructionReport)!;
			double[] origin = [reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()];
			for (int layer = reader.ReadInt32(); layer > 0; --layer)
			{
				var category = (ObstacleCategory)reader.ReadByte();
				var positions = new double[Count(reader, 12) * 3];
				for (int i = 0; i < positions.Length; ++i) positions[i] = Math.Round(origin[i % 3] + reader.ReadInt32() / Unit, 4);
				var appearance = reader.ReadBytes(positions.Length / 3 * 4);
				var indices = new int[Count(reader, 4)];
				for (int i = 0; i < indices.Length; ++i)
				{
					indices[i] = reader.ReadInt32();
					if ((uint)indices[i] >= positions.Length / 3) throw new InvalidDataException("a corner that does not exist");
				}
				var objects = new EnvironmentObject[Count(reader, 40)];
				for (int i = 0; i < objects.Length; ++i)
				{
					var item = objects[i] = new() { Id = reader.ReadString(), Parts = 1 };
					item.Name = item.Id;
					(item.VertexFirst, item.VertexCount, item.IndexFirst) = (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
					for (int k = 0; k < 4; ++k) item.IndexCounts[k] = reader.ReadInt32();
					(item.Height, item.GroundHeight) = (reader.ReadSingle(), reader.ReadDouble());
				}
				Bytes += 28L * (positions.Length / 3) + 4L * indices.Length;
				Layers[category] = new(hash, name, category, Report.Crs, positions, indices, objects, 0, 0)
				{
					Appearance = appearance,
					Report = new() { Objects = objects.Length, Triangles = indices.Length / 3, Reconstruction = Report },
				};
			}
		}
		catch (Exception e) when (e is not OutOfMemoryException)
		{
			throw new InvalidDataException($"The reconstruction is damaged ({e.Message}).", e);
		}
	}

	static int Count(BinaryReader reader, int size)
	{
		var count = reader.ReadInt32();
		if (count < 0 || (long)count * size > reader.BaseStream.Length - reader.BaseStream.Position) throw new EndOfStreamException("it ends early");
		return count;
	}

	public bool Holds(ObstacleCategory category) => Layers.ContainsKey(category);

	/// <exception cref="InvalidDataException">The reconstruction has no layer of this kind.</exception>
	public EnvironmentDataset Build(EnvironmentBuildOptions options)
	{
		var category = options.Category ?? Category;
		return Layers.TryGetValue(category, out var layer) ? layer
			: throw new InvalidDataException($"The reconstruction {Name} has no {EnvironmentFormats.KindOf(category)}.");
	}

	/// <summary>The report as readable JSON.</summary>
	public static string Describe(ReconstructionReport report) => JsonSerializer.Serialize(report, new ReconstructionJson(new(ReconstructionJson.Default.Options) { WriteIndented = true }).ReconstructionReport);

	public static byte[] Write(ReconstructionReport report, double[] origin, IReadOnlyList<EnvironmentDataset> layers)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8);
		writer.Write(Magic);
		var text = JsonSerializer.SerializeToUtf8Bytes(report, ReconstructionJson.Default.ReconstructionReport);
		writer.Write(text.Length);
		writer.Write(text);
		double[] corner = [Math.Floor(origin[0]), Math.Floor(origin[1]), Math.Floor(origin[2])];
		foreach (var value in corner) writer.Write(value);
		writer.Write(layers.Count);
		foreach (var layer in layers)
		{
			writer.Write((byte)layer.Category);
			writer.Write(layer.VertexCount);
			for (int i = 0; i < layer.Positions.Length; ++i) writer.Write((int)Math.Round((layer.Positions[i] - corner[i % 3]) * Unit));
			writer.Write(layer.Appearance ?? new byte[4 * layer.VertexCount]);
			writer.Write(layer.Indices.Length);
			foreach (var index in layer.Indices) writer.Write(index);
			writer.Write(layer.Objects.Length);
			foreach (var item in layer.Objects)
			{
				writer.Write(item.Id);
				writer.Write(item.VertexFirst);
				writer.Write(item.VertexCount);
				writer.Write(item.IndexFirst);
				for (int k = 0; k < 4; ++k) writer.Write(item.IndexCounts[k]);
				writer.Write(item.Height);
				writer.Write(item.GroundHeight);
			}
		}
		writer.Flush();
		return stream.ToArray();
	}
}
