using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;

namespace Agro;

/// <summary>What a building surface is, as CityGML's thematic boundary surfaces say it.</summary>
/// <remarks>The order is the order the triangles of a building are stored in, and it is on the
/// wire in the environment layer blob. Append, never reorder.</remarks>
public enum BuildingSurfaceKind : byte
{
	Wall = 0,
	Roof = 1,
	Ground = 2,
	/// <summary>A closure surface, an outer floor or ceiling, or geometry the file did not
	/// classify at all (a solid without thematic surfaces).</summary>
	Other = 3,
}

/// <summary>One planar polygon in the source coordinate system.</summary>
public sealed class GmlPolygon
{
	/// <summary>Flat xyz (easting, northing, height) of the outer ring, then of each hole. Rings
	/// are open: the closing repeat of the first vertex is removed.</summary>
	public double[] Points = [];
	public int OuterCount;
	public int[] HoleCounts = [];
}

/// <summary>One thematic surface: a wall, a roof plane, the ground slab.</summary>
public sealed class GmlSurface
{
	public BuildingSurfaceKind Kind;
	/// <summary>The area the file states for this surface (Vienna's <c>Flaeche</c> attribute), in
	/// square metres, or NaN. Independent of the geometry, which is what makes it a check on the
	/// triangulation.</summary>
	public double DeclaredArea = double.NaN;
	public readonly List<GmlPolygon> Polygons = [];
}

/// <summary>One building with all of its parts.</summary>
public sealed class GmlBuilding
{
	public string Id = "";
	public string Name = "";
	/// <summary>Number of solids: the building itself when it has geometry, plus its parts.</summary>
	public int Parts;
	/// <summary>Tallest <c>measuredHeight</c> among the parts, metres, or NaN.</summary>
	public double MeasuredHeight = double.NaN;
	/// <summary>Roof type of the tallest part, as written in the file.</summary>
	public string RoofType = "";
	public readonly List<GmlSurface> Surfaces = [];
}

/// <summary>The buildings of one CityGML file.</summary>
public sealed class CityGmlModel
{
	/// <summary>The <c>srsName</c> of the file's envelope, or of its first geometry.</summary>
	public string? SrsName;
	/// <summary>The declared envelope (min E, N, H, max E, N, H), or null when the file has none.</summary>
	public double[]? DeclaredEnvelope;
	/// <summary>Polygons left out because fewer than three distinct corners remained. Real files
	/// have them: Vienna tile 105080 carries nine "walls" that are a single vertical line.</summary>
	public int DegeneratePolygons;
	public readonly List<GmlBuilding> Buildings = [];
}

/// <summary>
/// Reads the buildings of a CityGML 1.0 or 2.0 file.
/// </summary>
/// <remarks>
/// <para>
/// A forward-only <see cref="XmlReader"/>, so a city tile is never held as a document: memory is
/// the polygons and nothing else. Elements are matched by local name and the namespace is
/// ignored, which is what makes 1.0 (<c>.../building/1.0</c>) and 2.0 read alike.
/// </para>
/// <para>
/// <b>Every polygon is in the file twice.</b> A building part carries its geometry as a solid
/// (<c>lod2Solid</c>) and again as thematic surfaces (<c>boundedBy</c> with a WallSurface,
/// RoofSurface or GroundSurface). The thematic copy is the one read, because it says what each
/// polygon is; the solid is kept only for a part that has no thematic surfaces at all. Reading
/// both would double every wall, and two coincident walls is precisely the depth tie the facade
/// model already taught this project to avoid.
/// </para>
/// <para>
/// Coordinates stay in <c>double</c> and in the source system. A Gauss-Krueger northing is around
/// 340,000 m, where a <c>float</c> resolves three centimetres.
/// </para>
/// </remarks>
public static class CityGmlReader
{
	sealed class Part
	{
		public readonly List<GmlPolygon> Unclassified = [];
		public int UnclassifiedDegenerate;
		public int ThematicSurfaces;
		public double MeasuredHeight = double.NaN;
		public string RoofType = "";
		public int ElementDepth;
	}

	public static CityGmlModel Read(Stream stream)
	{
		XmlReader? active = null;
		try { return Read(stream, r => active = r); }
		catch (XmlException e)
		{
			throw new InvalidDataException($"The file is not well-formed XML (line {e.LineNumber}): {e.Message}", e);
		}
		catch (InvalidDataException e) when (active is IXmlLineInfo info && info.HasLineInfo())
		{
			throw new InvalidDataException($"{e.Message} (near line {info.LineNumber})", e);
		}
	}

	static CityGmlModel Read(Stream stream, Action<XmlReader> expose)
	{
		var settings = new XmlReaderSettings
		{
			IgnoreComments = true,
			IgnoreProcessingInstructions = true,
			IgnoreWhitespace = true,
			//A city model has no business pulling in a DTD, and resolving one is the classic
			//way an XML upload reaches files or hosts it should not.
			DtdProcessing = DtdProcessing.Prohibit,
			XmlResolver = null,
		};
		using var reader = XmlReader.Create(stream, settings);
		expose(reader);
		var model = new CityGmlModel();

		GmlBuilding? building = null;
		var buildingDepth = -1;
		var parts = new List<Part>();
		GmlSurface? surface = null;
		var surfaceDepth = -1;
		string? attributeName = null;

		//Polygon under construction.
		var polygonDepth = -1;
		var ring = new List<double>();
		var outer = new List<double>();
		var holes = new List<double[]>();
		var ringIsHole = false;
		var inRing = false;

		var envelopeDepth = -1;
		double[]? lower = null, upper = null;

		//ReadElementContentAsString leaves the reader ON the node after the element, so the loop
		//must not advance again after it - `advance` says whether it still has to.
		var advance = true;
		while (advance ? reader.Read() : !reader.EOF)
		{
			advance = true;
			if (reader.NodeType == XmlNodeType.EndElement)
			{
				var depth = reader.Depth;
				if (inRing && polygonDepth >= 0 && (reader.LocalName is "exterior" or "interior"))
				{
					//A ring is complete when its exterior/interior closes: by then every posList,
					//pos or coordinates element inside it has been appended.
					CommitRing(ring, ringIsHole, outer, holes);
					inRing = false;
				}
				else if (depth == polygonDepth)
				{
					var polygon = FinishPolygon(outer, holes);
					//Counted where the polygon would have been USED. The solid repeats every
					//thematic polygon, so counting both copies would report each loss twice.
					if (surface != null)
					{
						if (polygon != null) surface.Polygons.Add(polygon);
						else ++model.DegeneratePolygons;
					}
					else if (parts.Count > 0)
					{
						if (polygon != null) parts[^1].Unclassified.Add(polygon);
						else ++parts[^1].UnclassifiedDegenerate;
					}
					polygonDepth = -1;
				}
				else if (depth == surfaceDepth)
				{
					if (surface!.Polygons.Count > 0 && building != null)
					{
						building.Surfaces.Add(surface);
						if (parts.Count > 0) ++parts[^1].ThematicSurfaces;
					}
					surface = null;
					surfaceDepth = -1;
				}
				else if (parts.Count > 0 && depth == parts[^1].ElementDepth)
				{
					ClosePart(model, building!, parts[^1]);
					parts.RemoveAt(parts.Count - 1);
					if (depth == buildingDepth)
					{
						if (building!.Surfaces.Count > 0) model.Buildings.Add(building);
						building = null;
						buildingDepth = -1;
					}
				}
				else if (depth == envelopeDepth)
				{
					if (lower?.Length >= 3 && upper?.Length >= 3 && model.DeclaredEnvelope == null)
						model.DeclaredEnvelope = [lower[0], lower[1], lower[2], upper[0], upper[1], upper[2]];
					envelopeDepth = -1;
				}
				continue;
			}
			if (reader.NodeType != XmlNodeType.Element) continue;

			var name = reader.LocalName;
			var empty = reader.IsEmptyElement;
			switch (name)
			{
				case "Envelope":
					//Only the file's own envelope, which precedes every building.
					if (building == null && model.DeclaredEnvelope == null && !empty)
					{
						envelopeDepth = reader.Depth;
						model.SrsName ??= reader.GetAttribute("srsName");
					}
					break;
				case "lowerCorner":
					if (envelopeDepth >= 0) { lower = ParseNumbers(reader.ReadElementContentAsString()); advance = false; }
					break;
				case "upperCorner":
					if (envelopeDepth >= 0) { upper = ParseNumbers(reader.ReadElementContentAsString()); advance = false; }
					break;

				case "Building":
					if (building == null && !empty)
					{
						building = new GmlBuilding { Id = GmlId(reader) };
						buildingDepth = reader.Depth;
						parts.Add(new Part { ElementDepth = reader.Depth });
					}
					break;
				case "BuildingPart":
					if (building != null && !empty)
						parts.Add(new Part { ElementDepth = reader.Depth });
					break;

				case "name":
					//gml:name directly under the Building; parts and surfaces may carry their own.
					if (building != null && reader.Depth == buildingDepth + 1 && building.Name.Length == 0)
					{
						building.Name = reader.ReadElementContentAsString().Trim();
						advance = false;
					}
					break;
				case "measuredHeight":
					if (parts.Count > 0 && surface == null)
					{
						parts[^1].MeasuredHeight = ParseNumber(reader.ReadElementContentAsString());
						advance = false;
					}
					break;
				case "roofType":
					if (parts.Count > 0 && surface == null)
					{
						parts[^1].RoofType = reader.ReadElementContentAsString().Trim();
						advance = false;
					}
					break;

				case "stringAttribute":
				case "doubleAttribute":
				case "intAttribute":
				case "measureAttribute":
					attributeName = reader.GetAttribute("name");
					break;
				case "value":
					if (attributeName != null)
					{
						var text = reader.ReadElementContentAsString();
						advance = false;
						//Vienna states each surface's area; other producers use the English word.
						if (surface != null && (attributeName == "Flaeche" || attributeName == "Area" || attributeName == "area"))
							surface.DeclaredArea = ParseNumber(text);
						attributeName = null;
					}
					break;

				case "WallSurface": BeginSurface(BuildingSurfaceKind.Wall); break;
				case "RoofSurface": BeginSurface(BuildingSurfaceKind.Roof); break;
				case "GroundSurface": BeginSurface(BuildingSurfaceKind.Ground); break;
				case "ClosureSurface":
				case "OuterCeilingSurface":
				case "OuterFloorSurface":
					BeginSurface(BuildingSurfaceKind.Other); break;

				case "Polygon":
					if (building != null && polygonDepth < 0 && !empty)
					{
						polygonDepth = reader.Depth;
						model.SrsName ??= reader.GetAttribute("srsName");
						outer.Clear();
						holes.Clear();
					}
					break;
				case "exterior":
					if (polygonDepth >= 0) { ringIsHole = false; inRing = true; ring.Clear(); }
					break;
				case "interior":
					if (polygonDepth >= 0) { ringIsHole = true; inRing = true; ring.Clear(); }
					break;
				case "posList":
				case "pos":
				case "coordinates":
					if (polygonDepth >= 0 && inRing)
					{
						//A ring is one posList, or a run of pos elements, or the deprecated
						//comma-separated coordinates; all three append to the ring.
						AppendNumbers(reader.ReadElementContentAsString(), ring);
						advance = false;
					}
					break;
				case "LinearRing":
					break;
				case "MultiSurface":
				case "Solid":
				case "CompositeSurface":
					model.SrsName ??= reader.GetAttribute("srsName");
					break;
			}
		}

		return model;

		void BeginSurface(BuildingSurfaceKind kind)
		{
			if (building == null || surface != null || reader.IsEmptyElement) return;
			surface = new GmlSurface { Kind = kind };
			surfaceDepth = reader.Depth;
		}
	}

	static string GmlId(XmlReader reader)
	{
		//gml:id, whatever prefix the file binds the GML namespace to.
		if (reader.HasAttributes)
		{
			for (int i = 0; i < reader.AttributeCount; ++i)
			{
				reader.MoveToAttribute(i);
				if (reader.LocalName == "id")
				{
					var value = reader.Value;
					reader.MoveToElement();
					return value;
				}
			}
			reader.MoveToElement();
		}
		return "";
	}

	/// <summary>Folds a finished part into its building.</summary>
	static void ClosePart(CityGmlModel model, GmlBuilding building, Part part)
	{
		var hasGeometry = part.ThematicSurfaces > 0 || part.Unclassified.Count > 0;
		if (!hasGeometry) return;
		++building.Parts;

		//Only when the part classified nothing: otherwise these are the same polygons again.
		if (part.ThematicSurfaces == 0)
		{
			model.DegeneratePolygons += part.UnclassifiedDegenerate;
			var surface = new GmlSurface { Kind = BuildingSurfaceKind.Other };
			surface.Polygons.AddRange(part.Unclassified);
			building.Surfaces.Add(surface);
		}

		if (!double.IsNaN(part.MeasuredHeight) && !(part.MeasuredHeight <= building.MeasuredHeight))
		{
			building.MeasuredHeight = part.MeasuredHeight;
			building.RoofType = part.RoofType;
		}
		else if (building.RoofType.Length == 0)
			building.RoofType = part.RoofType;
	}

	static void CommitRing(List<double> ring, bool isHole, List<double> outer, List<double[]> holes)
	{
		Clean(ring);
		if (ring.Count >= 9)
		{
			if (isHole) holes.Add([.. ring]);
			else if (outer.Count == 0) outer.AddRange(ring);
		}
		ring.Clear();
	}

	/// <summary>Drops the closing repeat and any vertex that repeats its predecessor.</summary>
	static void Clean(List<double> ring)
	{
		//A whole number of xyz triples, or the ring is not what it claims.
		var count = ring.Count / 3;
		var write = 0;
		for (int i = 0; i < count; ++i)
		{
			double x = ring[3 * i], y = ring[3 * i + 1], z = ring[3 * i + 2];
			if (write > 0 && Same(ring, write - 1, x, y, z)) continue;
			ring[3 * write] = x; ring[3 * write + 1] = y; ring[3 * write + 2] = z;
			++write;
		}
		if (write > 1 && Same(ring, write - 1, ring[0], ring[1], ring[2])) --write;
		ring.RemoveRange(3 * write, ring.Count - 3 * write);

		static bool Same(List<double> ring, int i, double x, double y, double z)
			//A tenth of a millimetre. The files are written to the centimetre.
			=> Math.Abs(ring[3 * i] - x) < 1e-4 && Math.Abs(ring[3 * i + 1] - y) < 1e-4 && Math.Abs(ring[3 * i + 2] - z) < 1e-4;
	}

	static GmlPolygon? FinishPolygon(List<double> outer, List<double[]> holes)
	{
		if (outer.Count < 9) return null;
		var total = outer.Count;
		foreach (var hole in holes) total += hole.Length;
		var points = new double[total];
		outer.CopyTo(points);
		var at = outer.Count;
		var holeCounts = new int[holes.Count];
		for (int h = 0; h < holes.Count; ++h)
		{
			holes[h].CopyTo(points, at);
			at += holes[h].Length;
			holeCounts[h] = holes[h].Length / 3;
		}
		return new GmlPolygon { Points = points, OuterCount = outer.Count / 3, HoleCounts = holeCounts };
	}

	static double ParseNumber(string text)
		=> double.TryParse(text.AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : double.NaN;

	static double[] ParseNumbers(string text)
	{
		var list = new List<double>(3);
		AppendNumbers(text, list);
		return [.. list];
	}

	/// <summary>Appends every number in a whitespace or comma separated list.</summary>
	static void AppendNumbers(string text, List<double> target)
	{
		var span = text.AsSpan();
		var i = 0;
		while (i < span.Length)
		{
			while (i < span.Length && (char.IsWhiteSpace(span[i]) || span[i] == ',')) ++i;
			var start = i;
			while (i < span.Length && !char.IsWhiteSpace(span[i]) && span[i] != ',') ++i;
			if (i > start)
			{
				if (!double.TryParse(span[start..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
					throw new InvalidDataException($"'{span[start..i].ToString()}' is not a coordinate.");
				target.Add(value);
			}
		}
	}
}
