using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Agro;

/// <summary>
/// Where a layer that is not already in the map's coordinates belongs: a uniform scale, a rotation and a shift from
/// the coordinates of its file to easting, northing and height.
/// </summary>
/// <remarks>
/// <para>
/// <c>target = PivotTarget + Scale * Rotation * (source - PivotSource)</c>, in double precision, before the scene's origin
/// is subtracted. The pivot lies in the middle of the data. Rotating about a distant origin instead would turn a
/// thousandth of a degree into metres.
/// </para>
/// <para>
/// The placement is part of the request, so a stored run rebuilds the scene it ran in. Nothing is ever sheared,
/// mirrored or stretched along one axis: a dataset that would need that does not fit, and says so.
/// </para>
/// </remarks>
public sealed class LayerPlacement
{
	/// <summary>Coordinate system of <see cref="PivotTarget"/>; a layer in another one than the scene's is converted
	/// vertex by vertex, because even the scale of two map projections differs by centimetres over a few hundred metres.</summary>
	public string? Crs { get; set; }
	public double[] PivotSource { get; set; } = [0, 0, 0];
	/// <summary>Easting, northing, height of the pivot.</summary>
	public double[] PivotTarget { get; set; } = [0, 0, 0];
	/// <summary>Row-major 3x3 rotation, including the change of the up axis.</summary>
	public double[] Rotation { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];
	/// <summary>Metres per unit of the file.</summary>
	public double Scale { get; set; } = 1.0;

	public void Apply(double x, double y, double z, out double e, out double n, out double h)
	{
		x -= PivotSource[0]; y -= PivotSource[1]; z -= PivotSource[2];
		var r = Rotation;
		e = PivotTarget[0] + Scale * (r[0] * x + r[1] * y + r[2] * z);
		n = PivotTarget[1] + Scale * (r[3] * x + r[4] * y + r[5] * z);
		h = PivotTarget[2] + Scale * (r[6] * x + r[7] * y + r[8] * z);
	}

	/// <summary>The same placement expressed about another point of the source.</summary>
	public LayerPlacement About(double[] pivotSource)
	{
		Apply(pivotSource[0], pivotSource[1], pivotSource[2], out var e, out var n, out var h);
		return new() { Crs = Crs, PivotSource = [.. pivotSource], PivotTarget = [e, n, h], Rotation = [.. Rotation], Scale = Scale };
	}

	/// <summary>Identity of the placement in a cache key; every digit counts.</summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public string Key
	{
		get
		{
			var text = new StringBuilder(Crs);
			foreach (var part in (double[][])[PivotSource, PivotTarget, Rotation, [Scale]])
				foreach (var value in part)
					text.Append(',').Append(value.ToString("R", CultureInfo.InvariantCulture));
			return text.ToString();
		}
	}

	/// <exception cref="InvalidDataException">The numbers do not describe a scale, a rotation and a shift.</exception>
	public void Validate()
	{
		if (PivotSource is not { Length: 3 } || PivotTarget is not { Length: 3 } || Rotation is not { Length: 9 })
			throw new InvalidDataException("A placement needs two pivots of three numbers and a rotation of nine.");
		foreach (var part in (double[][])[PivotSource, PivotTarget, Rotation, [Scale]])
			foreach (var value in part)
				if (!double.IsFinite(value))
					throw new InvalidDataException("A placement contains a number that is not finite.");
		if (Scale is < 1e-6 or > 1e6)
			throw new InvalidDataException("The scale of a placement is out of range.");
		if (!Matrix3.IsRotation(Rotation, 1e-6))
			throw new InvalidDataException("The rotation of a placement is not a rotation.");
	}

	/// <summary>
	/// Splits a row-major 4x4 matrix into scale, rotation and shift.
	/// </summary>
	/// <exception cref="InvalidDataException">The matrix shears, mirrors or stretches.</exception>
	public static LayerPlacement FromMatrix(double[] matrix, string? crs)
	{
		if (matrix.Length != 16)
			throw new InvalidDataException("A placement matrix has four rows of four numbers.");
		var m = new[] { matrix[0], matrix[1], matrix[2], matrix[4], matrix[5], matrix[6], matrix[8], matrix[9], matrix[10] };
		var determinant = Matrix3.Determinant(m);
		if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-18)
			throw new InvalidDataException("The placement matrix is singular.");
		if (determinant < 0)
			throw new InvalidDataException("The placement matrix mirrors the data. A mirrored dataset cannot be placed.");
		var scale = Math.Cbrt(determinant);
		var rotation = Array.ConvertAll(m, v => v / scale);
		if (!Matrix3.IsRotation(rotation, 1e-4))
			throw new InvalidDataException("The placement matrix shears the data or scales its axes differently.");
		var result = new LayerPlacement
		{
			Crs = crs,
			PivotTarget = [matrix[3], matrix[7], matrix[11]],
			Rotation = Matrix3.Orthonormal(rotation),
			Scale = scale,
		};
		result.Validate();
		return result;
	}
}

/// <summary>Row-major 3x3 matrices in double precision, as far as placing data needs them.</summary>
static class Matrix3
{
	public static double Determinant(double[] m) =>
		m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);

	public static double[] Multiply(double[] a, double[] b)
	{
		var r = new double[9];
		for (int i = 0; i < 3; ++i)
			for (int j = 0; j < 3; ++j)
				r[3 * i + j] = a[3 * i] * b[j] + a[3 * i + 1] * b[3 + j] + a[3 * i + 2] * b[6 + j];
		return r;
	}

	public static bool IsRotation(double[] m, double tolerance)
	{
		for (int i = 0; i < 3; ++i)
			for (int j = i; j < 3; ++j)
			{
				var dot = m[3 * i] * m[3 * j] + m[3 * i + 1] * m[3 * j + 1] + m[3 * i + 2] * m[3 * j + 2];
				if (Math.Abs(dot - (i == j ? 1 : 0)) > tolerance) return false;
			}
		return Determinant(m) > 0;
	}

	/// <summary>Removes the rounding error of an almost exact rotation.</summary>
	public static double[] Orthonormal(double[] m)
	{
		double[] x = [m[0], m[1], m[2]], y = [m[3], m[4], m[5]];
		Normalize(x);
		var along = x[0] * y[0] + x[1] * y[1] + x[2] * y[2];
		for (int k = 0; k < 3; ++k) y[k] -= along * x[k];
		Normalize(y);
		return [x[0], x[1], x[2], y[0], y[1], y[2],
			x[1] * y[2] - x[2] * y[1], x[2] * y[0] - x[0] * y[2], x[0] * y[1] - x[1] * y[0]];

		static void Normalize(double[] v)
		{
			var length = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
			for (int k = 0; k < 3; ++k) v[k] /= length;
		}
	}

	/// <summary>Rotation by a vector whose length is the angle in radians.</summary>
	public static double[] FromVector(double x, double y, double z)
	{
		var angle = Math.Sqrt(x * x + y * y + z * z);
		if (angle < 1e-15) return [1, 0, 0, 0, 1, 0, 0, 0, 1];
		x /= angle; y /= angle; z /= angle;
		double c = Math.Cos(angle), s = Math.Sin(angle), t = 1 - c;
		return [t * x * x + c, t * x * y - s * z, t * x * z + s * y,
			t * x * y + s * z, t * y * y + c, t * y * z - s * x,
			t * x * z - s * y, t * y * z + s * x, t * z * z + c];
	}
}
