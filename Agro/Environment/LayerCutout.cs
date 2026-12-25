using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Agro;

/// <summary>
/// The box a detailed model fills, taken out of a layer that shows the same thing more coarsely.
/// </summary>
/// <remarks>
/// The facade under study exists twice, once as its own model and once as a wall of the city model. The two never
/// coincide exactly, so part of the coarse wall would stand in front of the facade, among its plants. Only the box is
/// cut out; the rest of the building stays and keeps shading the scene.
/// </remarks>
public sealed class LayerCutout
{
	/// <summary>Easting and northing of the box's centre, in the scene's coordinate system.</summary>
	public double E { get; set; }
	public double N { get; set; }
	/// <summary>Grid bearing of the depth axis, degrees clockwise from north.</summary>
	public double Bearing { get; set; }
	public double Width { get; set; }
	public double Depth { get; set; }
	public double Bottom { get; set; }
	public double Top { get; set; }
	/// <summary>Ids of the objects it applies to; null for the whole layer.</summary>
	public string[]? Objects { get; set; }

	[System.Text.Json.Serialization.JsonIgnore]
	public string Key => string.Create(CultureInfo.InvariantCulture, $"{E:R},{N:R},{Bearing:R},{Width:R},{Depth:R},{Bottom:R},{Top:R}")
		+ (Objects == null ? "" : ":" + string.Join(",", Objects));

	/// <exception cref="InvalidDataException">The box is empty or not made of numbers.</exception>
	public void Validate()
	{
		if (!double.IsFinite(E + N + Bearing + Width + Depth + Bottom + Top) || Width <= 0 || Depth <= 0 || Top <= Bottom)
			throw new InvalidDataException("The cut-out is not a box.");
	}

	/// <summary>Coordinates along the box's width, depth and height, relative to its centre.</summary>
	readonly record struct Point(double U, double V, double W);

	/// <summary>
	/// Removes everything inside the box from a dataset. Triangles that cross its sides are cut there, so nothing outside
	/// the box changes.
	/// </summary>
	public EnvironmentDataset Apply(EnvironmentDataset dataset)
	{
		Validate();
		var turn = Bearing * Math.PI / 180.0;
		double ve = Math.Sin(turn), vn = Math.Cos(turn), ue = -vn, un = ve;
		double middle = 0.5 * (Bottom + Top), halfU = 0.5 * Width, halfV = 0.5 * Depth, halfW = 0.5 * (Top - Bottom);
		var only = Objects == null ? null : new HashSet<string>(Objects, StringComparer.Ordinal);

		Point ToBox(int vertex)
		{
			var p = 3 * vertex;
			double e = dataset.Positions[p] - E, n = dataset.Positions[p + 1] - N;
			return new(e * ue + n * un, e * ve + n * vn, dataset.Positions[p + 2] - middle);
		}

		var positions = new List<double>(dataset.Positions.Length);
		var indices = new List<int>(dataset.Indices.Length);
		var objects = new List<EnvironmentObject>(dataset.Objects.Length);
		var known = new Dictionary<(long, long, long, int), int>();
		var changed = false;
		var colours = dataset.Appearance;
		var appearance = colours == null ? null : new List<byte>(colours.Length);
		//the triangle being cut, whose colours the new corners get
		int from0 = 0, from1 = 0, from2 = 0;

		foreach (var item in dataset.Objects)
		{
			var result = new EnvironmentObject
			{
				Id = item.Id, Name = item.Name, Height = item.Height, GroundHeight = item.GroundHeight, RoofType = item.RoofType, Parts = item.Parts,
				VertexFirst = positions.Count / 3, IndexFirst = indices.Count,
			};
			var shift = result.VertexFirst - item.VertexFirst;
			for (int i = 3 * item.VertexFirst; i < 3 * (item.VertexFirst + item.VertexCount); ++i) positions.Add(dataset.Positions[i]);
			appearance?.AddRange(colours.AsSpan(4 * item.VertexFirst, 4 * item.VertexCount));

			var affected = only == null || only.Contains(item.Id);
			known.Clear();
			var at = item.IndexFirst;
			for (int kind = 0; kind < 4; ++kind)
			{
				var before = indices.Count;
				for (var last = at + item.IndexCounts[kind]; at + 2 < last; at += 3)
				{
					int a = dataset.Indices[at], b = dataset.Indices[at + 1], c = dataset.Indices[at + 2];
					if (affected)
					{
						(from0, from1, from2) = (a, b, c);
						Point pa = ToBox(a), pb = ToBox(b), pc = ToBox(c);
						if (!Outside(pa.U, pb.U, pc.U, halfU) && !Outside(pa.V, pb.V, pc.V, halfV) && !Outside(pa.W, pb.W, pc.W, halfW)
							&& Cut([pa, pb, pc], halfU, halfV, halfW, Emit))
						{
							changed = true;
							continue;
						}
					}
					indices.Add(a + shift); indices.Add(b + shift); indices.Add(c + shift);
				}
				at = item.IndexFirst + SumTo(item.IndexCounts, kind);
				result.IndexCounts[kind] = indices.Count - before;
			}
			result.VertexCount = positions.Count / 3 - result.VertexFirst;
			if (result.IndexCount > 0) objects.Add(result);
			else
			{
				positions.RemoveRange(3 * result.VertexFirst, positions.Count - 3 * result.VertexFirst);
				appearance?.RemoveRange(4 * result.VertexFirst, appearance.Count - 4 * result.VertexFirst);
			}
		}
		return changed ? dataset.With([.. positions], [.. indices], [.. objects], appearance?.ToArray()) : dataset;

		void Emit(List<Point> polygon)
		{
			var first = Vertex(polygon[0]);
			for (int i = 1; i + 1 < polygon.Count; ++i)
			{
				int b = Vertex(polygon[i]), c = Vertex(polygon[i + 1]);
				if (first == b || b == c || first == c) continue;
				indices.Add(first); indices.Add(b); indices.Add(c);
			}
		}

		int Vertex(Point p)
		{
			double e = E + p.U * ue + p.V * ve, n = N + p.U * un + p.V * vn, h = middle + p.W;
			//surfaces of different colours do not share a corner
			var look = colours == null ? 0 : Look(p);
			var key = ((long)Math.Round(e * 1000.0), (long)Math.Round(n * 1000.0), (long)Math.Round(h * 1000.0), look);
			if (!known.TryGetValue(key, out var index))
			{
				known[key] = index = positions.Count / 3;
				positions.Add(e); positions.Add(n); positions.Add(h);
				appearance?.AddRange(BitConverter.GetBytes(look));
			}
			return index;
		}

		int Look(Point p)
		{
			//by closeness to the triangle's corners; it is small where colours are measured
			Span<double> weight = stackalloc double[3];
			ReadOnlySpan<int> corner = [from0, from1, from2];
			double sum = 0;
			for (int i = 0; i < 3; ++i)
			{
				var q = ToBox(corner[i]);
				double u = p.U - q.U, v = p.V - q.V, w = p.W - q.W;
				sum += weight[i] = 1 / (u * u + v * v + w * w + 1e-9);
			}
			Span<byte> look = stackalloc byte[4];
			for (int k = 0; k < 3; ++k)
			{
				double value = 0;
				for (int i = 0; i < 3; ++i) value += weight[i] * colours![4 * corner[i] + k];
				look[k] = (byte)Math.Round(value / sum);
			}
			var nearest = weight[0] >= weight[1] && weight[0] >= weight[2] ? from0 : weight[1] >= weight[2] ? from1 : from2;
			look[3] = colours![4 * nearest + 3];
			return BitConverter.ToInt32(look);
		}
	}

	static int SumTo(int[] counts, int last)
	{
		var sum = 0;
		for (int i = 0; i <= last; ++i) sum += counts[i];
		return sum;
	}

	static bool Outside(double a, double b, double c, double half) =>
		(a >= half && b >= half && c >= half) || (a <= -half && b <= -half && c <= -half);

	/// <summary>Cuts a polygon at the box's six planes, passing on each piece that lies outside. Returns false, having
	/// passed on nothing, when the polygon does not reach into the box after all.</summary>
	static bool Cut(List<Point> polygon, double halfU, double halfV, double halfW, Action<List<Point>> outside)
	{
		var pieces = new List<List<Point>>();
		for (int side = 0; side < 6 && polygon.Count >= 3; ++side)
		{
			var half = (side / 2) switch { 0 => halfU, 1 => halfV, _ => halfW };
			var sign = (side & 1) == 0 ? 1.0 : -1.0;
			var kept = new List<Point>(polygon.Count + 1);
			var cut = new List<Point>(polygon.Count + 1);
			for (int i = 0; i < polygon.Count; ++i)
			{
				Point p = polygon[i], q = polygon[(i + 1) % polygon.Count];
				double dp = sign * Along(p, side) - half, dq = sign * Along(q, side) - half;
				if (dp <= 0) kept.Add(p);
				if (dp >= 0) cut.Add(p);
				if (dp < 0 && dq > 0 || dp > 0 && dq < 0)
				{
					var t = dp / (dp - dq);
					var x = new Point(p.U + t * (q.U - p.U), p.V + t * (q.V - p.V), p.W + t * (q.W - p.W));
					kept.Add(x);
					cut.Add(x);
				}
			}
			if (Area(cut) > 1e-8) pieces.Add(cut);
			polygon = kept;
		}
		if (Area(polygon) <= 1e-8) return false;
		foreach (var piece in pieces) outside(piece);
		return true;
	}

	static double Along(Point p, int side) => (side / 2) switch { 0 => p.U, 1 => p.V, _ => p.W };

	static double Area(List<Point> polygon)
	{
		double x = 0, y = 0, z = 0;
		for (int i = 1; i + 1 < polygon.Count; ++i)
		{
			Point a = polygon[0], b = polygon[i], c = polygon[i + 1];
			double u1 = b.U - a.U, v1 = b.V - a.V, w1 = b.W - a.W, u2 = c.U - a.U, v2 = c.V - a.V, w2 = c.W - a.W;
			x += v1 * w2 - w1 * v2; y += w1 * u2 - u1 * w2; z += u1 * v2 - v1 * u2;
		}
		return 0.5 * Math.Sqrt(x * x + y * y + z * z);
	}
}
