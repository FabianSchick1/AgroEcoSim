using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Serialization;

namespace Agro;

/// <summary>How the coordinates of a field model are read. The default is what every model was read as before.</summary>
/// <param name="Unit">Metres per unit of the file.</param>
/// <param name="Up">The file's vertical axis. X always runs along the facade.</param>
/// <param name="Fit">Correction of the size to the wall it stands on, 1 unless the user asks for it.</param>
public sealed record FieldModelFrame(double Unit = 1.0, UpAxis Up = UpAxis.Z, double Fit = 1.0)
{
	public static readonly FieldModelFrame Default = new();

	/// <summary>The one factor every coordinate of the model gets, and those of the seeds planted in it.</summary>
	[JsonIgnore]
	public float Scale => (float)(Unit * Fit);

	/// <exception cref="InvalidDataException">The numbers cannot describe a model.</exception>
	public void Validate()
	{
		if (!(Unit is > 0 and < 1000)) throw new InvalidDataException("The model's unit has to be a positive number of metres.");
		if (!(Fit is >= FacadeAlignment.MinSizeFactor and <= FacadeAlignment.MaxSizeFactor))
			throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
				$"The model's size can be changed by a factor of {FacadeAlignment.MinSizeFactor} to {FacadeAlignment.MaxSizeFactor}."));
	}
}

/// <summary>What was found out about a field model's coordinates.</summary>
/// <param name="Certain">No other unit or axis would do.</param>
public sealed record FieldModelReading(FieldModelFrame Frame, bool Certain, string Message);

/// <summary>
/// Finds the unit and the vertical axis of a facade model. OBJ files state neither.
/// </summary>
/// <remarks>
/// A reading is possible when the model would have the size of a facade and, once buildings are loaded, when the wall it
/// belongs to is large enough for it. Metres are kept whenever they are possible: a metre model read in feet is a third of
/// its size and fits on most walls too.
/// </remarks>
public static class FacadeFit
{
	static readonly (double Unit, string Name)[] Units = [(1.0, "metres"), (0.01, "centimetres"), (0.001, "millimetres"), (0.0254, "inches"), (0.3048, "feet")];
	const double MinWidth = 2.5, MaxWidth = 300, MinHeight = 2, MaxHeight = 150;
	/// <summary>A facade is higher than deep by at least this factor, or the vertical axis cannot be told.</summary>
	const double Upright = 1.4;

	/// <summary>Smallest and largest coordinates of an OBJ file's vertices, in its own unit and axes.</summary>
	/// <exception cref="InvalidDataException">The file has no vertices.</exception>
	public static double[] BoxOf(ReadOnlySpan<char> obj)
	{
		double[] box = [double.MaxValue, double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, double.MinValue];
		foreach (var whole in obj.EnumerateLines())
		{
			var line = whole.TrimStart();
			if (line.Length < 2 || line[0] != 'v' || !char.IsWhiteSpace(line[1])) continue;
			line = line[2..];
			for (int k = 0; k < 3; ++k)
			{
				line = line.TrimStart();
				var end = line.IndexOfAny(' ', '\t');
				if (end < 0) end = line.Length;
				if (!double.TryParse(line[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) break;
				box[k] = Math.Min(box[k], x);
				box[k + 3] = Math.Max(box[k + 3], x);
				line = line[end..];
			}
		}
		if (!(box[0] <= box[3] && box[1] <= box[4] && box[2] <= box[5])) throw new InvalidDataException("The model has no vertices.");
		return box;
	}

	/// <param name="datasets">Placed building layers; empty when none is loaded.</param>
	/// <param name="where">The reference position or marked building, as for the alignment; null when there is none.</param>
	public static FieldModelReading Read(double[] box, IReadOnlyList<EnvironmentDataset> datasets, FacadeAlignmentRequest? where)
	{
		double width = box[3] - box[0], y = box[4] - box[1], z = box[5] - box[2];
		var up = y > Upright * z ? UpAxis.Y : UpAxis.Z;
		var upCertain = Math.Max(y, z) > Upright * Math.Min(y, z);
		var (height, top) = up == UpAxis.Y ? (y, box[4]) : (z, box[5]);

		var possible = new List<(double Unit, string Name, double Mismatch)>();
		var checkedWall = false;
		foreach (var (unit, name) in Units)
		{
			if (width * unit is < MinWidth or > MaxWidth || height * unit is < MinHeight or > MaxHeight) continue;
			var mismatch = 1.0;
			if (datasets.Count > 0 && where != null)
				try
				{
					var wall = FacadeAlignment.Align(datasets, new()
					{
						Facade = new() { MinX = box[0] * unit, MaxX = box[3] * unit }, Hashes = where.Hashes,
						Latitude = where.Latitude, Longitude = where.Longitude, Easting = where.Easting, Northing = where.Northing,
						Facing = where.Facing, Buildings = where.Buildings,
					});
					checkedWall = true;
					if (width * unit > FacadeAlignment.MaxSizeFactor * wall.WallLength || top * unit > FacadeAlignment.MaxSizeFactor * wall.WallTop) continue;
					if (wall.SizeFactor.HasValue) mismatch = Math.Abs(Math.Log(wall.SizeFactor.Value));
				}
				catch (InvalidDataException) { }	//no wall to compare with; the size alone has to do
			possible.Add((unit, name, mismatch));
		}

		var axis = up == UpAxis.Y ? "Y up" : "Z up";
		if (!upCertain) axis += " (not certain: the model is about as deep as high)";
		if (possible.Count == 0)
			return new(new(1.0, up), false, $"Read in metres, {axis}, but in no known unit does it have the size of a facade"
				+ (checkedWall ? " that fits the wall." : "."));

		//Units are listed by how common they are, and a stable choice needs a clear reason to leave that order
		var chosen = possible[0];
		if (chosen.Unit != 1.0)
			foreach (var other in possible)
				if (other.Mismatch < 0.5 * chosen.Mismatch) chosen = other;
		var others = possible.FindAll(p => p.Unit != chosen.Unit).ConvertAll(p => p.Name);
		var message = $"Read in {chosen.Name}, {axis}: {(width * chosen.Unit).ToString("F1", CultureInfo.InvariantCulture)} m wide, "
			+ $"{(height * chosen.Unit).ToString("F1", CultureInfo.InvariantCulture)} m high.";
		if (others.Count > 0) message += $" It could also be in {string.Join(" or ", others)}.";
		return new(new(chosen.Unit, up), others.Count == 0 && upCertain, message);
	}
}
