using System.IO;
using System.Text;

namespace Agro;

/// <summary>
/// Writes an environment dataset as the binary layer the viewport reads.
/// </summary>
/// <remarks>
/// <para>
/// A stream of its own, deliberately not a section of the terrain stream: three soil
/// implementations have to write that one byte for byte alike, and it describes the field, not
/// its surroundings. The reader is <c>readEnvironmentLayer</c> in
/// <c>ThreeFrontend/src/helpers/BinaryReader.ts</c>; <c>tests/environmentFormat.test.ts</c> pins
/// both directions against a fixture written by this class.
/// </para>
/// <para>
/// Layout, little-endian, strings as <see cref="BinaryWriter.Write(string)"/> writes them
/// (7-bit encoded byte length, then UTF-8):
/// </para>
/// <code>
/// u8      version (1, or 2 when the vertices have an appearance)
/// string  hash, u8 category, string name, string crs ("" when unknown)
/// f64     anchor easting, northing, height
/// f64[6]  envelope: min E, N, H, max E, N, H
/// f64     anchor latitude, longitude (NaN when the system is unknown)
/// i32     vertex count, then f32[3] per vertex, in scene axes relative to the anchor
/// i32     index count, then i32 per index
/// i32     object count, then per object:
///           string id, string name
///           i32 vertexFirst, vertexCount, indexFirst
///           i32 wall, roof, ground, other index counts (in that storage order)
///           f32 height, f64 ground height, string roof type, i32 parts
/// u8[4]   per vertex, version 2 only: red, green, blue, flags (1 guessed, 2 coloured)
/// </code>
/// <para>
/// Vertices are floats relative to the ANCHOR, not to any scene's origin, so the blob is the
/// same for every scene and moving the origin moves a model matrix rather than a mesh. Within a
/// city tile that is a few hundred metres, where a float resolves hundredths of a millimetre.
/// </para>
/// </remarks>
public static class EnvironmentLayerSerializer
{
	public const byte Version = 1;
	public const byte VersionWithAppearance = 2;

	public static byte[] Serialize(EnvironmentDataset dataset)
	{
		using var stream = new MemoryStream(64 + dataset.Positions.Length * 4 + dataset.Indices.Length * 4 + dataset.Objects.Length * 64);
		using var writer = new BinaryWriter(stream, Encoding.UTF8);

		writer.Write(dataset.Appearance == null ? Version : VersionWithAppearance);
		writer.Write(dataset.Hash);
		writer.Write((byte)dataset.Category);
		writer.Write(dataset.Name);
		writer.Write(dataset.Crs ?? "");
		writer.Write(dataset.AnchorE);
		writer.Write(dataset.AnchorN);
		writer.Write(dataset.AnchorH);
		for (int i = 0; i < 6; ++i) writer.Write(dataset.Envelope[i]);
		writer.Write(dataset.AnchorLatitude);
		writer.Write(dataset.AnchorLongitude);

		writer.Write(dataset.VertexCount);
		var positions = dataset.Positions;
		for (int i = 0; i < positions.Length; i += 3)
		{
			var p = EnvironmentDataset.ToScene(positions[i] - dataset.AnchorE, positions[i + 1] - dataset.AnchorN, positions[i + 2] - dataset.AnchorH);
			writer.Write(p.X);
			writer.Write(p.Y);
			writer.Write(p.Z);
		}

		writer.Write(dataset.Indices.Length);
		foreach (var index in dataset.Indices) writer.Write(index);

		writer.Write(dataset.Objects.Length);
		foreach (var item in dataset.Objects)
		{
			writer.Write(item.Id);
			writer.Write(item.Name);
			writer.Write(item.VertexFirst);
			writer.Write(item.VertexCount);
			writer.Write(item.IndexFirst);
			for (int k = 0; k < 4; ++k) writer.Write(item.IndexCounts[k]);
			writer.Write(item.Height);
			writer.Write(item.GroundHeight);
			writer.Write(item.RoofType);
			writer.Write(item.Parts);
		}
		if (dataset.Appearance != null) writer.Write(dataset.Appearance);

		writer.Flush();
		return stream.ToArray();
	}
}
