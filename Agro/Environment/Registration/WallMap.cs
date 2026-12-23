using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Agro;

/// <summary>
/// Finds where one map of walls lies on another one, for a given heading and without a starting point.
/// </summary>
/// <remarks>
/// Both maps are drawn as images whose pixels hold how much wall stands there and which way it runs. Their
/// cross-correlation, one multiplication in the frequency domain, scores every shift at once. The direction is stored as
/// a complex number of twice the wall's angle, so that crossing walls count against a match and a wall seen from its other
/// side does not.
/// </remarks>
sealed class WallMap
{
	const double Blur = 1.0;
	/// <summary>Walls are upright to within 15 degrees.</summary>
	const float Upright = 0.25f;

	/// <summary>Pixels per side, a power of two.</summary>
	readonly int Size;
	readonly Fourier Transform;
	readonly float[] ReferenceRe, ReferenceIm;
	/// <summary>Metres per pixel.</summary>
	public readonly double Cell;

	/// <param name="span">Largest sum of the two maps' extents; beyond it a shift would wrap around.</param>
	/// <param name="size">Twice the pixels show a small source better but take six times as long: the images no longer fit
	/// into the processor's cache.</param>
	public WallMap(SurfaceSample reference, double span, int size)
	{
		Size = size;
		Transform = new(size);
		Cell = Math.Max(1.5, span / Size);
		ReferenceRe = new float[Size * Size];
		ReferenceIm = new float[Size * Size];
		Draw(new(reference, [1, 0, 0, 0, 1, 0, 0, 0, 1], 1.0), 0.0, ReferenceRe, ReferenceIm);
		Transform.Forward(ReferenceRe, ReferenceIm);
		//softening both maps by a pixel tolerates the step between two headings; here it costs nothing
		for (int y = 0; y < Size; ++y)
			for (int x = 0; x < Size; ++x)
			{
				double fx = 2 * Math.PI * Math.Min(x, Size - x) / Size, fy = 2 * Math.PI * Math.Min(y, Size - y) / Size;
				var soft = (float)Math.Exp(-Blur * Blur * (fx * fx + fy * fy));
				ReferenceRe[y * Size + x] *= soft;
				ReferenceIm[y * Size + x] *= soft;
			}
	}

	/// <summary>The upright part of a sample, in metres with z up.</summary>
	public sealed class Walls
	{
		public readonly List<(float X, float Y, float Re, float Im)> Points = [];
		/// <summary>Most a pixel may count, per pixel size: a tower is one place with walls, not fifty.</summary>
		internal readonly Dictionary<double, float> Limits = [];

		public Walls(SurfaceSample sample, double[] toUpright, double scale)
		{
			var m = toUpright;
			//200,000 points outline a district; more would only cost time
			var step = 3 * Math.Max(1, sample.Count / 400_000);
			for (int i = 0; i < sample.Points.Length; i += step)
			{
				double x = sample.Normals[i], y = sample.Normals[i + 1], z = sample.Normals[i + 2];
				if (Math.Abs(m[6] * x + m[7] * y + m[8] * z) > Upright) continue;
				double nx = m[0] * x + m[1] * y + m[2] * z, ny = m[3] * x + m[4] * y + m[5] * z;
				var length = nx * nx + ny * ny;
				x = sample.Points[i]; y = sample.Points[i + 1]; z = sample.Points[i + 2];
				Points.Add(((float)(scale * (m[0] * x + m[1] * y + m[2] * z)), (float)(scale * (m[3] * x + m[4] * y + m[5] * z)),
					(float)((nx * nx - ny * ny) / length), (float)(2 * nx * ny / length)));
			}
		}
	}

	/// <summary>Working images, reused by the headings tried one after the other.</summary>
	readonly ConcurrentBag<(float[] Re, float[] Im)> Images = [];

	/// <summary>The best shifts for one heading, strongest first.</summary>
	public List<(double Score, double Yaw, double X, double Y)> Match(Walls walls, double yaw, int count)
	{
		if (!Images.TryTake(out var images)) images = (new float[Size * Size], new float[Size * Size]);
		var (re, im) = images;
		Array.Clear(re);
		Array.Clear(im);
		var norm = Draw(walls, yaw, re, im);
		var result = new List<(double, double, double, double)>(count);
		if (norm > 0) Correlate(re, im, norm, yaw, count, result);
		Images.Add(images);
		return result;
	}

	void Correlate(float[] re, float[] im, double norm, double yaw, int count, List<(double, double, double, double)> result)
	{
		Transform.Forward(re, im);
		for (int i = 0; i < re.Length; ++i)
		{
			float a = ReferenceRe[i], b = ReferenceIm[i], c = re[i], d = im[i];
			re[i] = a * c + b * d;
			im[i] = b * c - a * d;
		}
		Transform.Inverse(re, im);

		//a second candidate has to be a different place, not the slope of the first peak
		var apart = Math.Max(3, (int)Math.Ceiling(8.0 / Cell));
		for (int n = 0; n < count; ++n)
		{
			var highest = Highest(re);
			if (!(highest > 0)) break;
			var best = Array.IndexOf(re, highest);
			int row = best / Size, column = best % Size;
			result.Add((highest / norm, yaw, Cell * (column < Size / 2 ? column : column - Size), Cell * (row < Size / 2 ? row : row - Size)));
			for (int y = -apart; y <= apart; ++y)
				for (int x = -apart; x <= apart; ++x)
					re[((row + y) & (Size - 1)) * Size + ((column + x) & (Size - 1))] = float.MinValue;
		}
	}

	static float Highest(float[] values)
	{
		var best = new Vector<float>(float.MinValue);
		foreach (var part in MemoryMarshal.Cast<float, Vector<float>>(values)) best = Vector.Max(best, part);
		var result = float.MinValue;
		for (int i = 0; i < Vector<float>.Count; ++i) result = Math.Max(result, best[i]);
		return result;
	}

	/// <summary>Sets the limit before headings are tried in parallel; it hardly depends on them.</summary>
	public void Prepare(Walls walls)
	{
		if (!walls.Limits.ContainsKey(Cell)) Draw(walls, 0.0, new float[Size * Size], new float[Size * Size]);
	}

	double Draw(Walls walls, double yaw, float[] re, float[] im)
	{
		float cos = (float)Math.Cos(yaw), sin = (float)Math.Sin(yaw), cos2 = (float)Math.Cos(2 * yaw), sin2 = (float)Math.Sin(2 * yaw);
		var inverse = (float)(1.0 / Cell);
		foreach (var (x, y, a, b) in walls.Points)
		{
			var column = (int)MathF.Floor((x * cos - y * sin) * inverse) + Size / 2;
			var row = (int)MathF.Floor((x * sin + y * cos) * inverse) + Size / 2;
			if ((uint)column >= Size || (uint)row >= Size) continue;
			var pixel = row * Size + column;
			re[pixel] += a * cos2 - b * sin2;
			im[pixel] += a * sin2 + b * cos2;
		}
		if (!walls.Limits.TryGetValue(Cell, out var limit))
		{
			var strength = new List<float>();
			for (int i = 0; i < re.Length; ++i)
				if (re[i] != 0 || im[i] != 0) strength.Add(re[i] * re[i] + im[i] * im[i]);
			strength.Sort();
			walls.Limits[Cell] = limit = strength.Count == 0 ? 1f : MathF.Sqrt(strength[(int)(0.9 * (strength.Count - 1))]);
		}
		var norm = 0.0;
		for (int i = 0; i < re.Length; ++i)
		{
			var square = re[i] * re[i] + im[i] * im[i];
			if (square == 0) continue;
			if (square > limit * limit)
			{
				var shrink = limit / MathF.Sqrt(square);
				re[i] *= shrink;
				im[i] *= shrink;
				square = limit * limit;
			}
			norm += square;
		}
		return Math.Sqrt(norm);
	}
}
