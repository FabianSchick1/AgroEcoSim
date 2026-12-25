using System;

namespace Agro;

/// <summary>What the scan shows around a point of a finished surface: whether it was seen there, and in which colour.</summary>
sealed class ScanEvidence(SurfaceElements elements)
{
	const float Cell = SurfaceElements.Cell;
	/// <summary>A surface counts as seen up to this far from the next thing measured on it, metres.</summary>
	const float Reach = 1;
	const int Enough = 3;

	readonly SurfaceElements Elements = elements;
	public bool HasColour => Elements.Colour != null;

	/// <summary>Whether the scan shows anything around a point.</summary>
	public bool IsNear(double px, double py, double pz)
	{
		var grid = Elements.Grid;
		int column = (int)Math.Floor(px / Cell), row = (int)Math.Floor(py / Cell), low = (int)Math.Floor(pz / Cell) - 2;
		for (int y = Math.Max(0, row - 2); y <= Math.Min(grid.Height - 1, row + 2); y += 2)
			for (int x = Math.Max(0, column - 2); x <= Math.Min(grid.Width - 1, column + 2); x += 2)
			{
				int first = Elements.ColumnFirst[y * grid.Width + x], last = Elements.ColumnFirst[y * grid.Width + x + 1];
				var at = Elements.Level.AsSpan(first, last - first).BinarySearch(low);
				at = first + (at < 0 ? ~at : at);
				if (at < last && Elements.Level[at] <= low + 4) return true;
			}
		return false;
	}

	/// <summary>Colour and flags as <see cref="EnvironmentDataset.Appearance"/> has them, from what lies within
	/// <paramref name="thickness"/> of the surface.</summary>
	public (byte R, byte G, byte B, byte Flags) At(double px, double py, double pz, double nx, double ny, double nz, float thickness = 0.2f)
	{
		float x = (float)px, y = (float)py, z = (float)pz, a = (float)nx, b = (float)ny, c = (float)nz;
		var grid = Elements.Grid;
		int x0 = Math.Max(0, (int)((x - Reach) / Cell)), x1 = Math.Min(grid.Width - 1, (int)((x + Reach) / Cell));
		int y0 = Math.Max(0, (int)((y - Reach) / Cell)), y1 = Math.Min(grid.Height - 1, (int)((y + Reach) / Cell));
		int low = (int)MathF.Floor((z - Reach) / Cell), high = (int)MathF.Floor((z + Reach) / Cell);
		//a column of cells is no further from a wall than its middle is, give or take half a diagonal
		var margin = thickness + 0.75f * Cell + Reach * Math.Abs(c);
		Span<byte> red = stackalloc byte[96], green = stackalloc byte[96], blue = stackalloc byte[96];
		int found = 0, coloured = 0;
		for (int row = y0; row <= y1; ++row)
			for (int column = x0; column <= x1; ++column)
			{
				if (Math.Abs(((column + 0.5f) * Cell - x) * a + ((row + 0.5f) * Cell - y) * b) > margin) continue;
				int first = Elements.ColumnFirst[row * grid.Width + column], last = Elements.ColumnFirst[row * grid.Width + column + 1];
				if (first == last) continue;
				var at = Elements.Level.AsSpan(first, last - first).BinarySearch(low);
				for (int i = first + (at < 0 ? ~at : at); i < last && Elements.Level[i] <= high; ++i)
				{
					float dx = Elements.X[i] - x, dy = Elements.Y[i] - y, dz = Elements.Z[i] - z, across = dx * a + dy * b + dz * c;
					//the top of a wall does not show the roof beside it
					if (Math.Abs(Elements.NormalX[i] * a + Elements.NormalY[i] * b + Elements.NormalZ[i] * c) < 0.7f) continue;
					if (Math.Abs(across) > thickness || dx * dx + dy * dy + dz * dz - across * across > Reach * Reach) continue;
					++found;
					if (Elements.Colour is not { } colour || coloured == red.Length) continue;
					if ((colour[3 * i] | colour[3 * i + 1] | colour[3 * i + 2]) == 0) continue;
					(red[coloured], green[coloured], blue[coloured]) = (colour[3 * i], colour[3 * i + 1], colour[3 * i + 2]);
					++coloured;
				}
			}
		if (found < Enough) return (0, 0, 0, EnvironmentDataset.Guessed);
		if (coloured == 0) return (0, 0, 0, 0);
		//the median leaves out the odd sign and window
		return (Middle(red[..coloured]), Middle(green[..coloured]), Middle(blue[..coloured]), EnvironmentDataset.Coloured);
	}

	static byte Middle(Span<byte> values)
	{
		values.Sort();
		return values[values.Length / 2];
	}
}
