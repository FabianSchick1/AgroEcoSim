using System;
using System.Globalization;
using System.IO;
using System.Text;
using LASzip.Net;

namespace Agro;

/// <summary>Writes scans in the formats the readers accept, for tests and for keeping a simulated scan.</summary>
public static class PointWriters
{
	/// <summary>The extension says what is written: las, laz, ply, or xyz for text.</summary>
	public static void Write(MemoryPointSource scan, string path)
	{
		switch (Path.GetExtension(path).ToLowerInvariant())
		{
			case ".las" or ".laz": Las(scan, path); break;
			case ".ply": Ply(scan, path); break;
			case ".xyz" or ".txt": Text(scan, path); break;
			default: throw new ArgumentException($"{Path.GetExtension(path)} is not a point cloud format this application writes.");
		}
	}

	static void Las(MemoryPointSource scan, string path)
	{
		var writer = laszip.create();
		var header = writer.get_header_pointer();
		(header.version_major, header.version_minor, header.header_size, header.offset_to_point_data) = (1, 4, 375, 375);
		(header.point_data_format, header.point_data_record_length) = (7, 36);
		header.extended_number_of_point_records = (ulong)scan.Count;
		header.x_scale_factor = header.y_scale_factor = header.z_scale_factor = 0.001;
		(header.x_offset, header.y_offset, header.z_offset) = (scan.Origin[0], scan.Origin[1], scan.Origin[2]);
		if (GeoProjection.TryParseEpsg(scan.Crs, out var epsg))
			writer.set_geokeys(1, [new() { key_id = 3072, tiff_tag_location = 0, count = 1, value_offset = (ushort)epsg }]);
		Check(writer.open_writer(path, Path.GetExtension(path).Equals(".laz", StringComparison.OrdinalIgnoreCase)));
		var point = writer.get_point_pointer();
		foreach (var chunk in scan.Chunks)
			foreach (var p in chunk)
			{
				(point.X, point.Y, point.Z) = ((int)Math.Round(p.X * 1000.0), (int)Math.Round(p.Y * 1000.0), (int)Math.Round(p.Z * 1000.0));
				(point.rgb[0], point.rgb[1], point.rgb[2]) = ((ushort)(p.R * 257), (ushort)(p.G * 257), (ushort)(p.B * 257));
				point.extended_classification = scan.HasClasses ? p.Class : (byte)0;
				point.extended_return_number = point.extended_number_of_returns = 1;
				Check(writer.write_point());
			}
		Check(writer.close_writer());

		void Check(int result) { if (result != 0) throw new IOException(writer.get_error()); }
	}

	static void Ply(MemoryPointSource scan, string path)
	{
		using var stream = new BufferedStream(File.Create(path), 1 << 20);
		using var writer = new BinaryWriter(stream);
		writer.Write(Encoding.ASCII.GetBytes($"ply\nformat binary_little_endian 1.0\nelement vertex {scan.Count}\n" +
			"property double x\nproperty double y\nproperty double z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n"));
		foreach (var chunk in scan.Chunks)
			foreach (var p in chunk)
			{
				writer.Write(scan.Origin[0] + p.X); writer.Write(scan.Origin[1] + p.Y); writer.Write(scan.Origin[2] + p.Z);
				writer.Write(p.R); writer.Write(p.G); writer.Write(p.B);
			}
	}

	static void Text(MemoryPointSource scan, string path)
	{
		using var writer = new StreamWriter(path, false, new UTF8Encoding(false), 1 << 20);
		foreach (var chunk in scan.Chunks)
			foreach (var p in chunk)
				writer.Write(string.Create(CultureInfo.InvariantCulture,
					$"{scan.Origin[0] + p.X:F3} {scan.Origin[1] + p.Y:F3} {scan.Origin[2] + p.Z:F3} {p.R} {p.G} {p.B}\n"));
	}
}
