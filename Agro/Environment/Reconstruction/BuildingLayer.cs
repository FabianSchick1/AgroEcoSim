using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AgentsSystem;

namespace Agro;

/// <summary>Turns the faces of buildings into a layer: finer where colours need it, and marked where nothing was seen.</summary>
static class BuildingLayer
{
	/// <summary>Distance of the corners near the point of interest and elsewhere, metres. Colours are per corner.</summary>
	const double Fine = 2, Coarse = 5;
	const double FineWithin = 100;
	const int MaxTriangles = 400_000;

	sealed class Part
	{
		public readonly List<double> Corners = [];
		public readonly List<int> Triangles = [];
		public byte[] Appearance = [];
	}

	public static EnvironmentDataset Of(List<BuildingShape> houses, List<BuildingFace> faces, ScanEvidence evidence, ScanArea area, double[] origin, string? crs)
	{
		double focusX = area.FocusE - origin[0], focusY = area.FocusN - origin[1];
		var parts = new Part[faces.Count];
		for (var scale = 1.0; ; scale *= 1.25)
		{
			Work.For(0, faces.Count, f => parts[f] = Divided(faces[f], scale));
			long triangles = 0;
			foreach (var part in parts) triangles += part.Triangles.Count / 3;
			if (triangles <= MaxTriangles || scale > 10) break;
		}

		//how far corners are apart at a place; nothing needs dividing where nothing was seen
		double Distance(double x, double y, double z, double scale)
		{
			if (!evidence.IsNear(x, y, z)) return double.PositiveInfinity;
			var near = (x - focusX) * (x - focusX) + (y - focusY) * (y - focusY) < FineWithin * FineWithin;
			return scale * (near && evidence.HasColour ? Fine : Coarse);
		}

		Part Divided(BuildingFace face, double scale)
		{
			var part = new Part();
			var p = part.Corners;
			p.AddRange(face.Corners);
			part.Triangles.AddRange(face.Triangles);
			//upright on the face, seen from outside
			double level = Math.Sqrt(face.NX * face.NX + face.NY * face.NY), ux = 1, uy = 0;
			if (level > 1e-6) (ux, uy) = (-face.NY / level, face.NX / level);
			double vx = -face.NZ * uy, vy = face.NZ * ux, vz = face.NX * uy - face.NY * ux;
			var flat = new List<double>(p.Count);
			for (int i = 0; i < p.Count; i += 3) Flatten(p[i], p[i + 1], p[i + 2]);
			void Flatten(double x, double y, double z)
			{
				(x, y, z) = (x - p[0], y - p[1], z - p[2]);
				flat.AddRange([x * ux + y * uy, x * vx + y * vy + z * vz, 0]);
			}
			int Add(double x, double y, double z)
			{
				p.AddRange([x, y, z]);
				Flatten(x, y, z);
				return p.Count / 3 - 1;
			}

			//Its outline first. What happens to an edge depends on nothing but the edge, so the face beside it does the same.
			var t = part.Triangles;
			var sides = new HashSet<(int, int)>();
			for (int i = 0; i < t.Count; ++i) sides.Add((t[i], t[i - i % 3 + (i + 1) % 3]));
			var outline = new Dictionary<(int, int), int>();
			var open = new Queue<(int, int)>();
			for (int i = 0; i < t.Count; ++i)
			{
				int a = t[i], b = t[i - i % 3 + (i + 1) % 3];
				if (sides.Contains((b, a))) continue;
				outline[(a, b)] = i;
				open.Enqueue((a, b));
			}
			while (open.TryDequeue(out var edge))
			{
				var (a, b) = edge;
				if (!IsLong(a, b) || !outline.Remove(edge, out var i)) continue;
				int first = i - i % 3, c = t[first + (i + 2) % 3], last = t.Count;
				var m = Add((p[3 * a] + p[3 * b]) / 2, (p[3 * a + 1] + p[3 * b + 1]) / 2, (p[3 * a + 2] + p[3 * b + 2]) / 2);
				(t[first], t[first + 1], t[first + 2]) = (a, m, c);
				t.AddRange([m, b, c]);
				(outline[(a, m)], outline[(m, b)]) = (first, last);
				if (outline.ContainsKey((b, c))) outline[(b, c)] = last + 1;
				if (outline.ContainsKey((c, a))) outline[(c, a)] = first + 2;
				open.Enqueue((a, m));
				open.Enqueue((m, b));
			}
			bool IsLong(int a, int b)
			{
				double x = p[3 * a], y = p[3 * a + 1], z = p[3 * a + 2], dx = p[3 * b] - x, dy = p[3 * b + 1] - y, dz = p[3 * b + 2] - z;
				var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
				if (length <= scale * Fine) return false;
				var steps = 2 * (int)Math.Ceiling(length / Coarse);
				for (int k = 0; k <= steps; ++k)
					if (length > Distance(x + dx * k / steps, y + dy * k / steps, z + dz * k / steps, scale)) return true;
				return false;
			}

			//nobody sees a floor
			for (int round = 0; round < 12 && face.Kind != BuildingSurfaceKind.Ground; ++round)
			{
				FlatTriangles.Improve(flat, t);
				var before = t.Count;
				for (int i = 0; i < before; i += 3)
				{
					int a = t[i], b = t[i + 1], c = t[i + 2];
					var size = 0.5 * Math.Abs((flat[3 * b] - flat[3 * a]) * (flat[3 * c + 1] - flat[3 * a + 1]) - (flat[3 * b + 1] - flat[3 * a + 1]) * (flat[3 * c] - flat[3 * a]));
					double x = (p[3 * a] + p[3 * b] + p[3 * c]) / 3, y = (p[3 * a + 1] + p[3 * b + 1] + p[3 * c + 1]) / 3, z = (p[3 * a + 2] + p[3 * b + 2] + p[3 * c + 2]) / 3;
					if (size < 0.6 * scale * scale * Fine * Fine) continue;
					var distance = Distance(x, y, z, scale);
					if (size < 0.6 * distance * distance) continue;
					var m = Add(x, y, z);
					t[i + 2] = m;
					t.AddRange([b, c, m, c, a, m]);
				}
				if (t.Count == before) break;
			}

			part.Appearance = new byte[p.Count / 3 * 4];
			for (int i = 0; i < part.Appearance.Length; i += 4)
			{
				if (face.Kind == BuildingSurfaceKind.Ground) { part.Appearance[i + 3] = EnvironmentDataset.Guessed; continue; }
				var v = i / 4 * 3;
				(part.Appearance[i], part.Appearance[i + 1], part.Appearance[i + 2], part.Appearance[i + 3])
					= evidence.At(p[v], p[v + 1], p[v + 2], face.NX, face.NY, face.NZ);
			}
			return part;
		}

		var ofHouse = new List<int>[houses.Count];
		for (int h = 0; h < ofHouse.Length; ++h) ofHouse[h] = [];
		for (int f = 0; f < faces.Count; ++f) ofHouse[faces[f].House].Add(f);
		var positions = new List<double>();
		var indices = new List<int>();
		var appearance = new List<byte>();
		var objects = new List<EnvironmentObject>(houses.Count);
		var used = new HashSet<string>(StringComparer.Ordinal);
		for (int h = 0; h < houses.Count; ++h)
		{
			var item = new EnvironmentObject
			{
				VertexFirst = positions.Count / 3, IndexFirst = indices.Count, Parts = 1,
				Height = (float)houses[h].Height, GroundHeight = Rounded(houses[h].Ground + origin[2]),
			};
			for (int kind = 0; kind < 4; ++kind)
			{
				var before = indices.Count;
				foreach (var f in ofHouse[h])
				{
					if ((int)faces[f].Kind != kind) continue;
					var first = positions.Count / 3;
					var part = parts[f];
					for (int i = 0; i < part.Corners.Count; ++i) positions.Add(Rounded(part.Corners[i] + origin[i % 3]));
					foreach (var i in part.Triangles) indices.Add(first + i);
					appearance.AddRange(part.Appearance);
				}
				item.IndexCounts[kind] = indices.Count - before;
			}
			item.VertexCount = positions.Count / 3 - item.VertexFirst;
			//by position, so that a building keeps its id when the scan is reconstructed again
			var name = houses[h].Id ?? string.Create(CultureInfo.InvariantCulture, $"E{houses[h].X + origin[0]:F0}_N{houses[h].Y + origin[1]:F0}");
			var id = name;
			for (int suffix = 2; !used.Add(id); ++suffix) id = $"{name}#{suffix}";
			item.Id = item.Name = id;
			objects.Add(item);
		}
		return new("", "", ObstacleCategory.Building, crs, [.. positions], [.. indices], [.. objects], 0, 0) { Appearance = [.. appearance] };
	}

	/// <summary>Tenths of a millimetre: nothing is known more exactly, and files compress better.</summary>
	public static double Rounded(double value) => Math.Round(value, 4);
}
