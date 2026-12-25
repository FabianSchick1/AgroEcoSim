using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Agro;

/// <summary>
/// One point per line: x, y, z and optionally colour and class, separated by blanks, commas or semicolons.
/// </summary>
/// <remarks>A header line names the columns. Without one, six columns are x y z r g b, and seven or more x y z intensity r g b,
/// which is what PTS files hold.</remarks>
public sealed class TextPointSource : IPointSource
{
	readonly string Path;
	readonly int Skip;
	readonly int[] Position = [0, 1, 2];
	readonly int[]? Colour;
	readonly double ColourScale = 1;
	readonly int ClassAt = -1;

	public string Name { get; }
	public bool HasColour => Colour != null;
	public bool HasClasses => ClassAt >= 0;
	public string? Crs => null;
	public long Count { get; }

	static readonly char[] Separators = [' ', '\t', ',', ';'];

	public static bool Matches(string head)
	{
		var values = new double[16];
		foreach (var line in head.Split('\n', 6)[..^1])
			if (Numbers(line, values) >= 3) return true;
		return false;
	}

	public TextPointSource(string path, string name)
	{
		Path = path;
		Name = name;
		using var reader = new StreamReader(path);
		var values = new double[32];
		string[]? names = null;
		var columns = 0;
		long bytes = 0;
		var lines = 0;
		double largest = 0;
		var normals = true;
		while (lines < 1000 && reader.ReadLine() is { } line)
		{
			var count = Numbers(line, values);
			if (columns == 0 && count < 3)
			{
				//a name per column, or the number of points of a PTS file
				var words = line.TrimStart('#', '/', ' ').Split(Separators, StringSplitOptions.RemoveEmptyEntries);
				if (words.Length >= 3) names = Array.ConvertAll(words, w => w.Trim('"').ToLowerInvariant());
				++Skip;
				continue;
			}
			if (columns == 0) columns = count;
			++lines;
			bytes += line.Length + 1;
			for (int i = 3; i < Math.Min(count, 7); ++i)
			{
				largest = Math.Max(largest, values[i]);
				normals &= Math.Abs(values[i]) <= 1;
			}
		}
		if (columns < 3) throw new InvalidDataException($"{name} has no lines with x, y and z.");
		Count = Math.Max(lines, (long)(new FileInfo(path).Length / Math.Max(1.0, (double)bytes / lines)));
		if (names != null && names.Length >= 3 && Column(names, "x", "e", "easting", "rechtswert") is >= 0 and var x)
		{
			int y = Column(names, "y", "n", "northing", "hochwert"), z = Column(names, "z", "h", "height", "hoehe", "höhe");
			if (y < 0 || z < 0) throw new InvalidDataException($"The first line of {name} does not name x, y and z.");
			Position = [x, y, z];
			int[] rgb = [Column(names, "r", "red", "rot"), Column(names, "g", "green", "grün", "gruen"), Column(names, "b", "blue", "blau")];
			if (Array.IndexOf(rgb, -1) < 0) Colour = rgb;
			ClassAt = Column(names, "classification", "class", "klasse");
		}
		else if (columns == 6 && !(normals && largest <= 1)) Colour = [3, 4, 5];
		else if (columns >= 7) Colour = [4, 5, 6];
		if (Colour != null && largest > 255) ColourScale = 1 / 257.0;
		else if (Colour != null && normals) ColourScale = 255;
	}

	static int Column(string[] names, params string[] wanted)
	{
		foreach (var name in wanted)
			if (Array.IndexOf(names, name) is >= 0 and var at) return at;
		return -1;
	}

	/// <summary>Numbers at the start of a line; returns how many there are.</summary>
	internal static int Numbers(ReadOnlySpan<char> line, double[] values)
	{
		var count = 0;
		while (count < values.Length)
		{
			line = line.TrimStart(" \t,;\r");
			var end = line.IndexOfAny(" \t,;\r");
			var word = end < 0 ? line : line[..end];
			if (word.IsEmpty || !double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out values[count])) break;
			++count;
			if (end < 0) break;
			line = line[end..];
		}
		return count;
	}

	public void Read(Action<PointBlock> sink, CancellationToken stop)
	{
		using var reader = new StreamReader(Path, Encoding.UTF8, true, 1 << 20);
		var needed = Math.Max(ClassAt, Math.Max(Position[0], Math.Max(Position[1], Position[2])));
		foreach (var c in Colour ?? []) needed = Math.Max(needed, c);
		var values = new double[needed + 1];
		var block = new PointBlock();
		long number = 0;
		while (reader.ReadLine() is { } line)
		{
			if (++number <= Skip || string.IsNullOrWhiteSpace(line)) continue;
			var count = Numbers(line, values);
			if (count == 1) continue;	//the next scan of a PTS file begins with its number of points
			if (count < values.Length) throw new InvalidDataException($"Line {number} of {Name} cannot be read.");
			var i = block.Count;
			block.X[i] = values[Position[0]]; block.Y[i] = values[Position[1]]; block.Z[i] = values[Position[2]];
			if (Colour != null)
			{
				block.R[i] = PlyPointSource.Byte(values[Colour[0]] * ColourScale);
				block.G[i] = PlyPointSource.Byte(values[Colour[1]] * ColourScale);
				block.B[i] = PlyPointSource.Byte(values[Colour[2]] * ColourScale);
			}
			block.Class[i] = ClassAt >= 0 ? PlyPointSource.Byte(values[ClassAt]) : (byte)0;
			if (++block.Count < PointBlock.Capacity) continue;
			stop.ThrowIfCancellationRequested();
			sink(block);
			block.Count = 0;
		}
		if (block.Count > 0) sink(block);
	}
}
