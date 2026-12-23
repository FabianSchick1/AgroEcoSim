using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agro;

/// <summary>The axis of a file that points up. Map data is z-up, glTF is y-up by definition, other meshes do not say.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<UpAxis>))]
public enum UpAxis : byte { Z, Y }

/// <summary>
/// Reads the small JSON file that says where a mesh belongs on the map.
/// </summary>
/// <remarks>
/// <para>Two spellings are read, both with the coordinate system under <c>crs</c>:</para>
/// <list type="bullet">
/// <item><c>matrix</c>, or any name ending in <c>matrix_row_major</c>: a 4x4 matrix from the mesh to easting, northing
/// and height, as rows or as sixteen numbers. The city reconstructions come with
/// <c>gltf_to_epsg31256_matrix_row_major</c>.</item>
/// <item><c>offset</c> (easting, northing, height of the mesh's origin), with <c>unit</c> (a name or metres per unit,
/// default metres) and <c>up</c> (<c>"z"</c> or <c>"y"</c>, default z), for a mesh that is already oriented to the
/// map.</item>
/// </list>
/// </remarks>
public static class FrameDocument
{
	/// <summary>Metres per unit, by the names people write.</summary>
	static readonly Dictionary<string, double> Units = new(StringComparer.OrdinalIgnoreCase)
	{
		["m"] = 1.0, ["metre"] = 1.0, ["meter"] = 1.0, ["metres"] = 1.0, ["meters"] = 1.0,
		["cm"] = 0.01, ["centimetre"] = 0.01, ["centimeter"] = 0.01, ["mm"] = 0.001, ["millimetre"] = 0.001, ["millimeter"] = 0.001,
		["km"] = 1000.0, ["in"] = 0.0254, ["inch"] = 0.0254, ["ft"] = 0.3048, ["foot"] = 0.3048, ["feet"] = 0.3048,
	};

	/// <exception cref="InvalidDataException">The document does not say where the mesh belongs.</exception>
	public static LayerPlacement Read(string text)
	{
		try
		{
			using var document = JsonDocument.Parse(text, new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
				throw new InvalidDataException("The frame file is not a JSON object.");
			var crs = root.TryGetProperty("crs", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
			if (string.IsNullOrWhiteSpace(crs))
				throw new InvalidDataException("The frame file does not name its coordinate system under \"crs\".");

			foreach (var property in root.EnumerateObject())
				if (property.NameEquals("matrix") || property.Name.EndsWith("matrix_row_major", StringComparison.OrdinalIgnoreCase))
					return LayerPlacement.FromMatrix(Numbers(property.Value, 16), crs);

			if (!root.TryGetProperty("offset", out var offset))
				throw new InvalidDataException("The frame file holds neither a \"matrix\" nor an \"offset\".");
			var o = Numbers(offset, 3);
			var s = Unit(root);
			return LayerPlacement.FromMatrix(Up(root) == UpAxis.Z
				? [s, 0, 0, o[0], 0, s, 0, o[1], 0, 0, s, o[2], 0, 0, 0, 1]
				: [s, 0, 0, o[0], 0, 0, -s, o[1], 0, s, 0, o[2], 0, 0, 0, 1], crs);
		}
		catch (JsonException e)
		{
			throw new InvalidDataException($"The frame file is not valid JSON: {e.Message}", e);
		}
	}

	static double[] Numbers(JsonElement element, int count)
	{
		var result = new List<double>(count);
		Collect(element);
		if (result.Count != count)
			throw new InvalidDataException($"The frame file gives {result.Count} numbers where {count} are needed.");
		return [.. result];

		void Collect(JsonElement e)
		{
			if (e.ValueKind == JsonValueKind.Array)
				foreach (var item in e.EnumerateArray()) Collect(item);
			else if (e.ValueKind == JsonValueKind.Number)
				result.Add(e.GetDouble());
			else
				throw new InvalidDataException("The frame file holds something else than numbers in its matrix or offset.");
		}
	}

	static double Unit(JsonElement root)
	{
		if (!root.TryGetProperty("unit", out var unit)) return 1.0;
		if (unit.ValueKind == JsonValueKind.Number && unit.GetDouble() is > 0 and var metres) return metres;
		if (unit.ValueKind == JsonValueKind.String && Units.TryGetValue(unit.GetString()!.Trim(), out var known)) return known;
		throw new InvalidDataException("The frame file names a unit this application does not know.");
	}

	static UpAxis Up(JsonElement root)
	{
		if (!root.TryGetProperty("up", out var up)) return UpAxis.Z;
		return up.ValueKind == JsonValueKind.String ? up.GetString()!.Trim().ToLowerInvariant() switch
		{
			"z" or "+z" => UpAxis.Z,
			"y" or "+y" => UpAxis.Y,
			_ => throw new InvalidDataException("The frame file's \"up\" is neither \"z\" nor \"y\"."),
		} : throw new InvalidDataException("The frame file's \"up\" is neither \"z\" nor \"y\".");
	}

	/// <summary>
	/// The coordinate system a Shapefile's <c>.prj</c> names, as <c>EPSG:n</c>, or null when it is not a known one.
	/// </summary>
	/// <remarks>An ESRI <c>.prj</c> usually carries a name and no code, hence the names.</remarks>
	public static string? CrsOfPrj(string wkt)
	{
		var codes = Regex.Matches(wkt, "(?:AUTHORITY|ID)\\s*\\[\\s*\"EPSG\"\\s*,\\s*\"?(\\d+)");
		//the outermost system closes last
		if (codes.Count > 0 && int.TryParse(codes[^1].Groups[1].Value, out var epsg) && GeoProjection.IsKnown(epsg))
			return $"EPSG:{epsg}";
		var name = Regex.Match(wkt, "PROJ(?:CS|CRS)\\s*\\[\\s*\"([^\"]*)\"").Groups[1].Value;
		return GeoProjection.TryParseName(name, out epsg) ? $"EPSG:{epsg}" : null;
	}
}
