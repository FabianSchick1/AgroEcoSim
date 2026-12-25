using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Agro;

/// <summary>One flat piece of a house's surface, triangulated.</summary>
sealed class BuildingFace
{
	public int House;
	public BuildingSurfaceKind Kind;
	/// <summary>Outward unit normal; for a roof whose corners are not quite level, that of the plane it follows.</summary>
	public double NX, NY, NZ;
	/// <summary>Flat x, y, z, relative to the cloud's origin.</summary>
	public List<double> Corners = [];
	public List<int> Triangles = [];
}

sealed class BuildingShape
{
	/// <summary>The city model's id, or null when there is none.</summary>
	public string? Id;
	/// <summary>Middle on the map, relative to the cloud's origin.</summary>
	public double X, Y;
	public double Ground, Height, Area;
}

/// <summary>How buildings are made out of a scan. A detailed surface mesh would be a second one of these.</summary>
interface IBuildingMethod
{
	(List<BuildingShape> Houses, List<BuildingFace> Faces) Build();
	/// <summary>After building, the cells of the ground's grid that are in a building.</summary>
	bool[] Footprint { get; }
}

/// <summary>
/// Buildings as closed volumes with flat walls and roofs.
/// </summary>
/// <remarks>
/// <para>
/// Walls, roof edges and ridges are lines on the map, and cut it into pieces. What the scan shows of each piece - roof,
/// ground or nothing - and where it shows walls decides which pieces are inside: the cheapest boundary wins, and following
/// a wall that was seen costs next to nothing. Every inside piece then rises to its roof. The volumes are closed because of
/// how they are made, whatever the scan missed.
/// </para>
/// </remarks>
sealed class FlatBuildings : IBuildingMethod
{
	/// <summary>What a cell of the map shows when it is not a roof.</summary>
	const int Free = -1, Unknown = -2;
	/// <summary>Depth of a building of which only the front was seen, metres. A tract of a block is 10 to 14 m deep.</summary>
	const double GuessedDepth = 12;
	const double LowestRoof = 2.2;
	/// <summary>Narrower roofs are cornices, balconies or the tops of walls, metres.</summary>
	const double NarrowestRoof = 1.6;
	/// <summary>Roofs that differ by more at their common edge belong to different houses, metres.</summary>
	const double HouseStep = 0.6, GuessedHouseStep = 3;
	/// <summary>A piece of roof that changes the building by less becomes part of its neighbour, cubic metres.</summary>
	const double SmallestPart = 0.5, LargestSimplified = 30;
	/// <summary>Walls and roofs before anything is divided for its colours; a layer may have 400,000 with its relief.</summary>
	const int MostTriangles = 240_000;

	sealed class Top
	{
		public double A, B, C, Low = double.MinValue, High = double.MaxValue;
		public double At(double x, double y) => Math.Clamp(A * x + B * y + C, Low, High);
	}

	readonly GroundSurface Ground;
	readonly SurfaceElements Elements;
	readonly CityShape? City;
	readonly List<ScanPlane> Roofs;
	readonly List<WallStretch> Walls;
	readonly ScanGrid Grid;
	readonly int[] Label;
	readonly float[] RoofLevel;
	/// <summary>Height of the wall in front of an unseen cell, NaN where there is none.</summary>
	readonly float[] Behind;
	/// <summary>Cells of the ground's grid that ended up in a building.</summary>
	readonly bool[] IsInside;

	public FlatBuildings(GroundSurface ground, SurfaceElements elements, List<ScanPlane> planes, bool[] foliage, CityShape? city)
	{
		Ground = ground;
		Elements = elements;
		City = city;
		Grid = ground.Grid;
		Roofs = JoinRoofs(planes);
		Walls = WallLines.Of(planes, elements, ground);

		Label = new int[Grid.Count];
		RoofLevel = new float[Grid.Count];
		Array.Fill(RoofLevel, float.MinValue);
		for (int c = 0; c < Label.Length; ++c) Label[c] = ground.IsMeasured(c) ? Free : Unknown;
		for (int r = 0; r < Roofs.Count; ++r)
			foreach (var e in Roofs[r].Elements)
			{
				var cell = Grid.At(elements.X[e], elements.Y[e]);
				if (elements.Z[e] <= RoofLevel[cell] || elements.Z[e] - ground.Level[cell] < LowestRoof) continue;
				RoofLevel[cell] = elements.Z[e];
				Label[cell] = r;
			}
		//below a crown is no house
		for (int e = 0; e < foliage.Length; ++e)
			if (foliage[e] && Grid.At(elements.X[e], elements.Y[e]) is var cell && Label[cell] == Unknown) Label[cell] = Free;
		CloseHoles();
		foreach (var wall in Walls) wall.Outward = OutwardSide(wall);
		IsInside = new bool[Grid.Count];
		Behind = new float[Grid.Count];
		Array.Fill(Behind, float.NaN);
		if (City == null) foreach (var wall in Walls) MarkBehind(wall);
	}

	List<ScanPlane> JoinRoofs(List<ScanPlane> planes)
	{
		var sorted = planes.FindAll(p =>
		{
			if (p.IsWall) return false;
			var m = p.Moments;
			m.Normal(out _, out var narrow, out _);
			return Math.Sqrt(12 * narrow) >= NarrowestRoof && m.Z / m.N - Ground.At((float)(m.X / m.N), (float)(m.Y / m.N)) >= LowestRoof;
		});
		var order = new Dictionary<ScanPlane, int>();
		for (int i = 0; i < sorted.Count; ++i) order[sorted[i]] = i;
		sorted.Sort((a, b) => b.Elements.Count.CompareTo(a.Elements.Count) is var by and not 0 ? by : order[a].CompareTo(order[b]));
		var result = new List<ScanPlane>();
		var boxes = new List<(float X0, float Y0, float X1, float Y1)>();
		foreach (var plane in sorted)
		{
			(float X0, float Y0, float X1, float Y1) box = (float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
			foreach (var e in plane.Elements)
				box = (Math.Min(box.X0, Elements.X[e]), Math.Min(box.Y0, Elements.Y[e]), Math.Max(box.X1, Elements.X[e]), Math.Max(box.Y1, Elements.Y[e]));
			double x = plane.Moments.X / plane.Moments.N, y = plane.Moments.Y / plane.Moments.N, z = plane.Moments.Z / plane.Moments.N;
			var home = -1;
			for (int i = 0; i < result.Count && home < 0; ++i)
			{
				var (other, near) = (result[i], boxes[i]);
				if (box.X0 > near.X1 + 3 || box.X1 < near.X0 - 3 || box.Y0 > near.Y1 + 3 || box.Y1 < near.Y0 - 3) continue;
				if (Math.Abs(other.Distance(x, y, z)) > 0.10 || other.NX * plane.NX + other.NY * plane.NY + other.NZ * plane.NZ < 0.9975) continue;
				var joined = new ScanPlane { Moments = other.Moments };
				joined.Moments.Add(plane.Moments);
				if (joined.Fit() > 0.06) continue;
				home = i;
			}
			if (home < 0) { result.Add(plane); boxes.Add(box); continue; }
			var into = result[home];
			into.Elements.AddRange(plane.Elements);
			into.Moments.Add(plane.Moments);
			into.Fit();
			(into.Low, into.High) = (Math.Min(into.Low, plane.Low), Math.Max(into.High, plane.High));
			var b = boxes[home];
			boxes[home] = (Math.Min(b.X0, box.X0), Math.Min(b.Y0, box.Y0), Math.Max(b.X1, box.X1), Math.Max(b.Y1, box.Y1));
		}
		return result;
	}

	/// <summary>Gives an unseen cell the roof that most of its neighbours have.</summary>
	void CloseHoles()
	{
		var source = (int[])Label.Clone();
		for (int y = 1; y < Grid.Height - 1; ++y)
			for (int x = 1; x < Grid.Width - 1; ++x)
			{
				var c = y * Grid.Width + x;
				if (source[c] != Unknown) continue;
				for (int k = 0; k < 4; ++k)
				{
					var roof = source[c + (k == 0 ? 1 : k == 1 ? -1 : k == 2 ? Grid.Width : -Grid.Width)];
					if (roof < 0) continue;
					var alike = 0;
					for (int dy = -1; dy <= 1; ++dy)
						for (int dx = -1; dx <= 1; ++dx)
							if (source[c + dy * Grid.Width + dx] == roof) ++alike;
					if (alike < 5) continue;
					Label[c] = roof;
					RoofLevel[c] = (float)Roofs[roof].Height((x + 0.5) * Grid.Cell, (y + 0.5) * Grid.Cell);
					break;
				}
			}
	}

	/// <summary>On which side of a wall the scan shows ground or lower roofs.</summary>
	int OutwardSide(WallStretch wall)
	{
		int votes = 0, cast = 0;
		for (int bin = 0; bin < wall.Seen.Length; ++bin)
		{
			if (wall.Seen[bin] == 0) continue;
			var (x, y) = wall.Line.At((wall.First + bin + 0.5) * WallStretch.Bin);
			for (int side = -1; side <= 1; side += 2)
				foreach (var d in (ReadOnlySpan<double>)[0.75, 1.25, 2, 3])
				{
					float px = (float)(x + side * d * wall.Line.A), py = (float)(y + side * d * wall.Line.B);
					if (!Grid.Contains(px, py)) continue;
					var cell = Grid.At(px, py);
					if (Label[cell] == Unknown && City != null)
					{
						votes += City.House[cell] < 0 ? side : -side;
						++cast;
						continue;
					}
					var outside = Label[cell] == Free || (Label[cell] >= 0 && RoofLevel[cell] < wall.High[bin] - 1.5f);
					if (Label[cell] == Unknown || (!outside && RoofLevel[cell] < wall.High[bin] - 1)) continue;
					votes += outside ? side : -side;
					++cast;
				}
		}
		return Math.Abs(votes) * 5 < cast || votes == 0 ? 0 : Math.Sign(votes);
	}

	/// <summary>Marks what is hidden behind a wall as part of the building.</summary>
	void MarkBehind(WallStretch wall)
	{
		if (wall.Outward == 0) return;
		for (int bin = 0; bin < wall.Seen.Length; ++bin)
		{
			if (wall.Seen[bin] == 0) continue;
			var (x, y) = wall.Line.At((wall.First + bin + 0.5) * WallStretch.Bin);
			for (double d = 0.5; d <= GuessedDepth; d += 0.4)
			{
				float px = (float)(x - wall.Outward * d * wall.Line.A), py = (float)(y - wall.Outward * d * wall.Line.B);
				if (!Grid.Contains(px, py)) break;
				var cell = Grid.At(px, py);
				//the wall's own foot shows ground here and there
				if (Label[cell] == Free && d > 1) break;
				if (Label[cell] == Unknown && !(Behind[cell] >= wall.Top[bin])) Behind[cell] = wall.Top[bin];
			}
		}
	}

	public bool[] Footprint => IsInside;
	bool IsBuilt(int cell) => Label[cell] >= 0 || !float.IsNaN(Behind[cell]) || (City != null && City.House[cell] >= 0);

	public (List<BuildingShape> Houses, List<BuildingFace> Faces) Build()
	{
		//blocks: what is built and connected, with a margin that shows where it ends
		var nearest = new int[Grid.Count];
		var distance = Grid.Distance(IsBuilt, nearest);
		var block = new int[Grid.Count];
		Array.Fill(block, -1);
		var cells = new List<List<int>>();
		var stack = new Stack<int>();
		for (int start = 0; start < block.Length; ++start)
		{
			if (block[start] >= 0 || distance[start] > 1.1f) continue;
			var list = new List<int>();
			block[start] = cells.Count;
			stack.Push(start);
			while (stack.TryPop(out var cell))
			{
				list.Add(cell);
				int x = cell % Grid.Width, y = cell / Grid.Width;
				Visit(x + 1, y); Visit(x - 1, y); Visit(x, y + 1); Visit(x, y - 1);
			}
			void Visit(int x, int y)
			{
				if (x < 0 || y < 0 || x >= Grid.Width || y >= Grid.Height) return;
				var next = y * Grid.Width + x;
				if (block[next] >= 0 || distance[next] > 1.1f) return;
				block[next] = cells.Count;
				stack.Push(next);
			}
			cells.Add(list);
		}
		for (int c = 0; c < block.Length; ++c)
			if (block[c] < 0 && distance[c] <= 3)
			{
				//not yet marked cells follow their nearest built one; those were all marked above
				cells[block[nearest[c]]].Add(c);
			}
		foreach (var list in cells) list.Sort();

		var walls = new List<WallStretch>[cells.Count];
		var edges = new List<RoofOutlines.Side>[cells.Count];
		var plan = new List<(double X0, double Y0, double X1, double Y1)>[cells.Count];
		for (int b = 0; b < cells.Count; ++b) (walls[b], edges[b], plan[b]) = ([], [], []);
		int BlockAt(double x, double y)
		{
			if (!Grid.Contains((float)x, (float)y)) return -1;
			var cell = Grid.At((float)x, (float)y);
			return distance[cell] <= 3 ? block[nearest[cell]] : -1;
		}
		var touched = new SortedSet<int>();
		foreach (var wall in Walls)
		{
			touched.Clear();
			for (int bin = 0; bin < wall.Seen.Length; ++bin)
			{
				var (x, y) = wall.Line.At((wall.First + bin + 0.5) * WallStretch.Bin);
				if (BlockAt(x, y) is >= 0 and var b) touched.Add(b);
			}
			foreach (var b in touched) walls[b].Add(wall);
		}
		foreach (var side in RoofOutlines.Trace(Grid, Label, Roofs.Count))
		{
			var (x, y) = side.Line.At((side.From + side.To) / 2);
			if (BlockAt(x, y) is >= 0 and var b) edges[b].Add(side);
		}
		if (City != null)
			foreach (var edge in City.Edges)
				if (BlockAt((edge.X0 + edge.X1) / 2, (edge.Y0 + edge.Y1) / 2) is >= 0 and var b) plan[b].Add(edge);

		var results = new (List<BuildingShape> Houses, List<BuildingFace> Faces)[cells.Count];
		var blocks = new Block?[cells.Count];
		//roofs of a photogrammetric model are bumpy: when the pieces are too many, the least of them go first
		for (var volume = SmallestPart; ; volume *= 2)
		{
			Work.For(0, cells.Count, b =>
			{
				if (blocks[b] is { } known && known.Build(volume) is var again && IsClosed(again.Faces)) { results[b] = again; return; }
				results[b] = default;
				//Lines that almost meet in one point can leave a fold in the map. Another tolerance resolves it.
				foreach (var weld in (ReadOnlySpan<double>)[0.004, 0.0005, 0.02, 1e-7])
				{
					var built = new Block(this, cells[b], walls[b], edges[b], plan[b], weld);
					var result = built.Build(volume);
					if (results[b].Faces == null) (results[b], blocks[b]) = (result, built);
					if (!IsClosed(result.Faces)) continue;
					(results[b], blocks[b]) = (result, built);
					break;
				}
			});
			long triangles = 0;
			foreach (var (_, their) in results) foreach (var face in their) triangles += face.Triangles.Count / 3;
			if (triangles <= MostTriangles || volume > LargestSimplified) break;
		}
		foreach (var each in blocks) each?.MarkInside();

		var houses = new List<BuildingShape>();
		var faces = new List<BuildingFace>();
		foreach (var (some, their) in results)
		{
			foreach (var face in their) face.House += houses.Count;
			houses.AddRange(some);
			faces.AddRange(their);
		}
		return (houses, faces);
	}

	/// <summary>Whether every edge of every house has a face on both sides.</summary>
	internal static bool IsClosed(List<BuildingFace> faces)
	{
		var sides = new Dictionary<(int, (double, double, double), (double, double, double)), int>();
		foreach (var face in faces)
		{
			(double, double, double) At(int i) => (face.Corners[3 * i], face.Corners[3 * i + 1], face.Corners[3 * i + 2]);
			for (int i = 0; i < face.Triangles.Count; ++i)
			{
				var (a, b) = (At(face.Triangles[i]), At(face.Triangles[i - i % 3 + (i + 1) % 3]));
				//one direction counts up and the other down
				var up = a.CompareTo(b) < 0;
				var key = up ? (face.House, a, b) : (face.House, b, a);
				var sum = sides.GetValueOrDefault(key) + (up ? 1 : -1);
				if (sum == 0) sides.Remove(key);
				else sides[key] = sum;
			}
		}
		return sides.Count == 0;
	}

	sealed class Block(FlatBuildings all, List<int> cells, List<WallStretch> walls, List<RoofOutlines.Side> roofEdges, List<(double X0, double Y0, double X1, double Y1)> plan, double weld)
	{
		readonly ScanGrid Grid = all.Grid;
		readonly Dictionary<MapLine, int> Numbers = [];
		readonly Dictionary<int, List<WallStretch>> WallsOf = [];
		readonly List<(MapLine Line, double From, double To, bool Wall)> Known = [];
		MapPartition Map = null!;
		readonly List<Top> Tops = [];
		/// <summary>The roof of every piece of the map as it was seen, and in the end.</summary>
		int[] Raised = [], Final = [];
		bool[] Guessed = [];

		public (List<BuildingShape> Houses, List<BuildingFace> Faces) Build(double smallest)
		{
			if (Map == null && !Prepare()) return ([], []);
			if (Raised.Length == 0) return ([], []);
			Final = (int[])Raised.Clone();
			Simplify(Final, smallest);
			var house = Houses(Final, Tops, Guessed, out var names);
			return new SolidMesher(all, Map!, Final, Tops, house, names).Build();
		}

		public void MarkInside()
		{
			if (Final.Length > 0)
				foreach (var piece in Map.Pieces)
					foreach (var c in piece.Cells) all.IsInside[c] = Final[piece.Index] >= 0;
		}

		bool Prepare()
		{
			int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0, seen = 0;
			foreach (var c in cells)
			{
				int x = c % Grid.Width, y = c / Grid.Width;
				(minX, maxX, minY, maxY) = (Math.Min(minX, x), Math.Max(maxX, x), Math.Min(minY, y), Math.Max(maxY, y));
				if (all.Label[c] >= 0) ++seen;
			}
			var area = seen * Grid.Cell * (double)Grid.Cell;
			foreach (var wall in walls) area += wall.Area;
			if (area < 15) return false;
			Map = new(minX * (double)Grid.Cell, minY * (double)Grid.Cell, (maxX + 1) * (double)Grid.Cell, (maxY + 1) * (double)Grid.Cell, Grid, cells, weld);
			CutAlongLines();
			Map.Refine(MixedPiece);
			Map.Finish();

			var pieces = Map.Pieces;
			var covered = new double[Map.Edges.Count];
			for (int e = 0; e < covered.Length; ++e) covered[e] = Covered(Map.Edges[e]);
			var inside = Inside(covered);
			Guessed = new bool[pieces.Count];
			Raised = Raise(inside, covered, Tops, Guessed);
			AbsorbSlivers(Raised);
			return true;
		}

		//--- lines -------------------------------------------------------------------------------

		int Cut(MapLine line, double from, double to)
		{
			if (Numbers.TryGetValue(line, out var number)) Map.CutAgain(number, from, to);
			else Numbers[line] = number = Map.Cut(line, from, to);
			return number;
		}

		void CutAlongLines()
		{
			const double beyond = 0.7;
			foreach (var wall in walls)
			{
				var number = Cut(wall.Line, wall.From - beyond, wall.To + beyond);
				if (!WallsOf.TryGetValue(number, out var list)) WallsOf[number] = list = [];
				list.Add(wall);
				Known.Add((wall.Line, wall.From, wall.To, true));
			}
			foreach (var side in roofEdges)
			{
				var (x0, y0) = side.Line.At(side.From);
				var (x1, y1) = side.Line.At(side.To);
				if (side.Beyond >= 0 && Meeting(all.Roofs[side.Roof], all.Roofs[side.Beyond]) is { } ridge
					&& Math.Abs(ridge.Distance(x0, y0)) < 0.7 && Math.Abs(ridge.Distance(x1, y1)) < 0.7)
				{
					Add(ridge, ridge.Along(x0, y0), ridge.Along(x1, y1), 0.35, 0.35);
					continue;
				}
				//an eave reaches over the wall below it, and the wall is what counts
				Add(side.Line, side.From, side.To, side.Beyond >= 0 ? 0.4 : 0.9, 0.35);
			}
			foreach (var (x0, y0, x1, y1) in plan)
			{
				if ((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0) < 0.25) continue;
				var line = MapLine.Through(x0, y0, x1, y1);
				Add(line, line.Along(x0, y0), line.Along(x1, y1), 0.6, 0.3);
			}
			if (all.City == null)
				foreach (var wall in walls) GuessBack(wall);

			void Add(MapLine line, double from, double to, double nearWall, double nearOther)
			{
				if (to < from) (from, to) = (to, from);
				var (x0, y0) = line.At(from);
				var (x1, y1) = line.At(to);
				foreach (var (other, start, end, isWall) in Known)
				{
					var near = isWall ? nearWall : nearOther;
					if (Math.Abs(other.Distance(x0, y0)) > near || Math.Abs(other.Distance(x1, y1)) > near) continue;
					double t0 = other.Along(x0, y0), t1 = other.Along(x1, y1);
					if (t1 < t0) (t0, t1) = (t1, t0);
					if (t1 - t0 < 0.9 * (to - from) || Math.Min(t1, end) - Math.Max(t0, start) < 0.6 * (t1 - t0)) continue;
					Cut(other, t0 - beyond, t1 + beyond);
					return;
				}
				Cut(line, from - beyond, to + beyond);
				Known.Add((line, from, to, false));
			}
		}

		static MapLine? Meeting(ScanPlane p, ScanPlane q)
		{
			//where both have the same height
			double a = p.NX / p.NZ - q.NX / q.NZ, b = p.NY / p.NZ - q.NY / q.NZ, length = Math.Sqrt(a * a + b * b);
			return length < 0.05 ? null : new(a / length, b / length, (p.D / p.NZ - q.D / q.NZ) / length);
		}

		/// <summary>The unseen back and ends of a building of which only a front is known.</summary>
		void GuessBack(WallStretch wall)
		{
			if (wall.Outward == 0) return;
			var normal = -wall.Outward;
			int hidden = 0, open = 0;
			for (double t = wall.From + 0.5; t < wall.To; t += 1)
			{
				if (State(t, GuessedDepth - 0.75) == 1) ++hidden;
				if (State(t, GuessedDepth + 0.75) == 0) ++open;
			}
			if (2 * hidden < wall.To - wall.From - 1) return;
			if (2 * open >= hidden) Cut(new(wall.Line.A, wall.Line.B, wall.Line.C + normal * GuessedDepth), wall.From - 0.7, wall.To + 0.7);
			foreach (var step in wall.Steps)
			{
				var (x, y) = wall.Line.At((wall.First + step) * WallStretch.Bin);
				Behind(x, y, GuessedDepth);
			}
			for (int end = 0; end < 2; ++end)
			{
				var t = end == 0 ? wall.From : wall.To;
				if (State(end == 0 ? t - 1 : t + 1, GuessedDepth / 2) != 0) continue;
				var (x, y) = wall.Line.At(t);
				Behind(x, y, GuessedDepth);
			}

			void Behind(double x, double y, double depth)
			{
				var line = MapLine.Through(x, y, x + normal * wall.Line.A, y + normal * wall.Line.B);
				double from = line.Along(x, y);
				Cut(line, from - 0.3, from + depth + 0.3);
			}

			//0 nothing known, 1 behind a wall, 2 seen
			int State(double t, double depth)
			{
				var (x, y) = wall.Line.At(t);
				float px = (float)(x + normal * depth * wall.Line.A), py = (float)(y + normal * depth * wall.Line.B);
				if (!Grid.Contains(px, py)) return 2;
				var cell = Grid.At(px, py);
				return all.Label[cell] != Unknown ? 2 : float.IsNaN(all.Behind[cell]) ? 0 : 1;
			}
		}

		/// <summary>
		/// The line across a narrow piece where a wall along it ends. Between two walls that are a hand's breadth apart, one
		/// is the outside up to there and the other one beyond.
		/// </summary>
		MapLine? WallEnd(MapPartition.Piece piece)
		{
			for (int i = 0; i < piece.X.Length; ++i)
			{
				if (!WallsOf.TryGetValue(piece.On[i], out var on)) continue;
				var line = Map.Lines[piece.On[i]];
				double depth = 0;
				for (int k = 0; k < piece.X.Length; ++k) depth = Math.Max(depth, Math.Abs(line.Distance(piece.X[k], piece.Y[k])));
				if (depth > 2) continue;
				var j = (i + 1) % piece.X.Length;
				double t0 = line.Along(piece.X[i], piece.Y[i]), t1 = line.Along(piece.X[j], piece.Y[j]);
				if (t1 < t0) (t0, t1) = (t1, t0);
				foreach (var wall in on)
					foreach (var end in (ReadOnlySpan<double>)[wall.From, wall.To])
						if (end > t0 + 0.4 && end < t1 - 0.4) return new(-line.B, line.A, end);
			}
			return null;
		}

		/// <summary>A cut through a piece that shows two different things and that no line has separated.</summary>
		(MapLine, double, double)? MixedPiece(MapPartition.Piece piece)
		{
			if (WallEnd(piece) is { } across) return (across, double.MinValue / 4, double.MaxValue / 4);
			if (piece.Cells.Count < 16) return null;
			var counts = new Dictionary<int, int>();
			foreach (var c in piece.Cells)
				if (all.Label[c] != Unknown) counts[all.Label[c]] = counts.GetValueOrDefault(all.Label[c]) + 1;
			int most = 0, known = 0;
			foreach (var n in counts.Values) { most = Math.Max(most, n); known += n; }
			if (known - most < 12 || known - most < 0.08 * known) return null;

			//along the longest edge of the piece or across it, where the two sides are purest
			int longest = 0;
			double length = 0;
			for (int i = 0; i < piece.X.Length; ++i)
			{
				var j = (i + 1) % piece.X.Length;
				var l = (piece.X[j] - piece.X[i]) * (piece.X[j] - piece.X[i]) + (piece.Y[j] - piece.Y[i]) * (piece.Y[j] - piece.Y[i]);
				if (l > length) { length = l; longest = i; }
			}
			var along = MapLine.Through(piece.X[longest], piece.Y[longest], piece.X[(longest + 1) % piece.X.Length], piece.Y[(longest + 1) % piece.X.Length]);
			(MapLine, double, double)? result = null;
			var best = most + 7;
			var values = new List<(double T, int Label)>();
			for (int axis = 0; axis < 2; ++axis)
			{
				var (a, b) = axis == 0 ? (along.A, along.B) : (-along.B, along.A);
				values.Clear();
				foreach (var c in piece.Cells)
				{
					if (all.Label[c] == Unknown) continue;
					var (x, y) = Grid.Middle(c);
					values.Add((a * x + b * y, all.Label[c]));
				}
				values.Sort();
				var left = new Dictionary<int, int>();
				var right = new Dictionary<int, int>(counts);
				var next = values[0].T + Grid.Cell;
				for (int i = 0; i < values.Count; ++i)
				{
					var (t, label) = values[i];
					if (t >= next && i >= 4 && values.Count - i >= 4 && t - values[i - 1].T > 1e-6)
					{
						int l = 0, r = 0;
						foreach (var n in left.Values) l = Math.Max(l, n);
						foreach (var n in right.Values) r = Math.Max(r, n);
						if (l + r > best)
						{
							best = l + r;
							result = (new(a, b, (t + values[i - 1].T) / 2), double.MinValue / 4, double.MaxValue / 4);
						}
						next = t + Grid.Cell / 2;
					}
					left[label] = left.GetValueOrDefault(label) + 1;
					--right[label];
				}
			}
			return result;
		}

		//--- inside or outside ---------------------------------------------------------------------

		double Covered(MapPartition.Edge edge)
		{
			if (!WallsOf.TryGetValue(edge.Line, out var on)) return 0;
			var line = Map.Lines[edge.Line];
			double t0 = line.Along(Map.Corners[edge.From].X, Map.Corners[edge.From].Y), t1 = line.Along(Map.Corners[edge.To].X, Map.Corners[edge.To].Y);
			double best = 0;
			foreach (var wall in on) best = Math.Max(best, wall.Covered(t0, t1));
			return best;
		}

		double Length(MapPartition.Edge edge)
		{
			var (ax, ay) = Map.Corners[edge.From];
			var (bx, by) = Map.Corners[edge.To];
			return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
		}

		/// <summary>Decides for every piece whether it is part of a building.</summary>
		/// <remarks>Prices are per square metre of map for what the scan shows from above, and per metre for walls.</remarks>
		bool[] Inside(double[] covered)
		{
			var cell = Grid.Cell * (double)Grid.Cell;
			var inside = new double[Map.Pieces.Count];
			var outside = new double[Map.Pieces.Count];
			foreach (var piece in Map.Pieces)
			{
				ref var ins = ref inside[piece.Index];
				ref var outs = ref outside[piece.Index];
				foreach (var c in piece.Cells)
				{
					if (all.Label[c] == Free) ins += 2 * cell;
					else if (all.Label[c] >= 0) outs += 1.5 * cell;
					else if (all.City != null) { if (all.City.House[c] >= 0) outs += 0.7 * cell; else ins += 0.7 * cell; }
					else if (!float.IsNaN(all.Behind[c])) outs += 0.4 * cell;
					else ins += 0.15 * cell;
				}
			}
			var cut = new MinimumCut(Map.Pieces.Count);
			for (int e = 0; e < covered.Length; ++e)
			{
				var edge = Map.Edges[e];
				if (edge.Left < 0 || edge.Right < 0) continue;
				var length = Length(edge);
				cut.Apart(edge.Left, edge.Right, length * (0.03 + (IsOutline(edge) ? 0.1 : 1.4) * (1 - covered[e])));
				if (covered[e] <= 0) continue;
				//what a wall says about its two sides: a building behind it, and none in front when it stands on the ground
				var line = Map.Lines[edge.Line];
				double t0 = line.Along(Map.Corners[edge.From].X, Map.Corners[edge.From].Y), t1 = line.Along(Map.Corners[edge.To].X, Map.Corners[edge.To].Y);
				foreach (var wall in WallsOf[edge.Line])
				{
					if (wall.Outward == 0 || !(wall.Covered(t0, t1) is > 0 and var share)) continue;
					var normalSide = t1 > t0 ? edge.Right : edge.Left;
					var other = t1 > t0 ? edge.Left : edge.Right;
					var (front, back) = wall.Outward > 0 ? (normalSide, other) : (other, normalSide);
					outside[back] += 0.6 * share * length;
					if (wall.StandsOnGround(all.Ground, (t0 + t1) / 2)) inside[front] += 0.6 * share * length;
				}
			}
			for (int i = 0; i < inside.Length; ++i) cut.Prices(i, inside[i], outside[i]);
			return cut.Solve();
		}

		/// <summary>Whether the city model has a building on one side of an edge only.</summary>
		bool IsOutline(MapPartition.Edge edge)
		{
			if (all.City == null) return false;
			var (ax, ay) = Map.Corners[edge.From];
			var (bx, by) = Map.Corners[edge.To];
			var length = Length(edge);
			double nx = (by - ay) / length * 0.4, ny = (ax - bx) / length * 0.4;
			return IsHouse(1) != IsHouse(-1);
			bool IsHouse(int side)
			{
				float x = (float)((ax + bx) / 2 + side * nx), y = (float)((ay + by) / 2 + side * ny);
				return Grid.Contains(x, y) && all.City.House[Grid.At(x, y)] >= 0;
			}
		}

		//--- roofs ---------------------------------------------------------------------------------

		/// <summary>The roof of every inside piece, as a number in <paramref name="tops"/>; -1 outside.</summary>
		int[] Raise(bool[] inside, double[] covered, List<Top> tops, bool[] guessed)
		{
			var pieces = Map.Pieces;
			var top = new int[pieces.Count];
			Array.Fill(top, -1);
			var ofRoof = new Dictionary<int, int>();
			var ofSlope = new Dictionary<int, int>();
			var votes = new Dictionary<int, int>();
			var open = new List<int>();
			foreach (var piece in pieces)
			{
				if (!inside[piece.Index]) continue;
				votes.Clear();
				foreach (var c in piece.Cells)
					if (all.Label[c] >= 0) votes[all.Label[c]] = votes.GetValueOrDefault(all.Label[c]) + 1;
				if (Most(votes, out var roof) is var count && count > 0 && count >= 0.15 * piece.Cells.Count)
				{
					if (!ofRoof.TryGetValue(roof, out top[piece.Index]))
					{
						var p = all.Roofs[roof];
						ofRoof[roof] = top[piece.Index] = tops.Count;
						tops.Add(new() { A = -p.NX / p.NZ, B = -p.NY / p.NZ, C = p.D / p.NZ, Low = p.Low - 0.3, High = p.High + 0.3 });
					}
					continue;
				}
				if (all.City != null)
				{
					votes.Clear();
					foreach (var c in piece.Cells)
						if (all.City.Roof[c] >= 0) votes[all.City.Roof[c]] = votes.GetValueOrDefault(all.City.Roof[c]) + 1;
					if (Most(votes, out var slope) > 0)
					{
						if (!ofSlope.TryGetValue(slope, out top[piece.Index]))
						{
							var s = all.City.Slopes[slope];
							ofSlope[slope] = top[piece.Index] = tops.Count;
							tops.Add(new() { A = s.A, B = s.B, C = s.C, Low = s.Low, High = s.High });
						}
						continue;
					}
				}
				open.Add(piece.Index);
				guessed[piece.Index] = true;
			}
			if (open.Count == 0) return top;

			RaiseUnseen(open, top, covered, tops);
			return top;
		}

		/// <summary>Flat roofs for unseen pieces: as high as the wall in front of them, or else as the roof beside them.</summary>
		void RaiseUnseen(List<int> open, int[] top, double[] covered, List<Top> tops)
		{
			var pieces = Map.Pieces;
			var level = new double[pieces.Count];
			Array.Fill(level, double.NaN);
			var isOpen = new bool[pieces.Count];
			var list = new List<(double Level, double Weight)>();
			foreach (var i in open)
			{
				isOpen[i] = true;
				list.Clear();
				foreach (var c in pieces[i].Cells)
					if (!float.IsNaN(all.Behind[c])) list.Add((all.Behind[c], 1));
				if (list.Count > 0 && list.Count >= 0.3 * pieces[i].Cells.Count) level[i] = Median(list);
			}
			//the rest takes the height of what it borders on, from the outside in
			var beside = new List<(double Level, double Weight)>?[pieces.Count];
			for (int round = 0; round < 30; ++round)
			{
				Array.Clear(beside);
				var any = false;
				for (int e = 0; e < covered.Length; ++e)
				{
					var edge = Map.Edges[e];
					if (edge.Left < 0 || edge.Right < 0) continue;
					var (ax, ay) = Map.Corners[edge.From];
					var (bx, by) = Map.Corners[edge.To];
					foreach (var (piece, other) in ((int, int)[])[(edge.Left, edge.Right), (edge.Right, edge.Left)])
					{
						if (!isOpen[piece] || !double.IsNaN(level[piece])) continue;
						var height = isOpen[other] ? level[other] : top[other] >= 0 ? tops[top[other]].At((ax + bx) / 2, (ay + by) / 2) : double.NaN;
						if (double.IsNaN(height)) continue;
						(beside[piece] ??= []).Add((height, Length(edge) * (1.1 - covered[e])));
						any = true;
					}
				}
				if (!any) break;
				foreach (var i in open)
					if (beside[i] is { } levels) level[i] = Median(levels);
			}

			//neighbours of about the same height are one roof
			var parent = new int[pieces.Count];
			for (int i = 0; i < parent.Length; ++i) parent[i] = i;
			for (int e = 0; e < covered.Length; ++e)
			{
				var edge = Map.Edges[e];
				if (edge.Left >= 0 && edge.Right >= 0 && isOpen[edge.Left] && isOpen[edge.Right] && covered[e] < 0.5 && Math.Abs(level[edge.Left] - level[edge.Right]) < 0.7)
					Join(parent, edge.Left, edge.Right);
			}
			var groups = new SortedDictionary<int, List<int>>();
			foreach (var i in open)
			{
				if (double.IsNaN(level[i])) continue;
				var root = Find(parent, i);
				if (!groups.TryGetValue(root, out var members)) groups[root] = members = [];
				members.Add(i);
			}
			foreach (var members in groups.Values)
			{
				list.Clear();
				foreach (var i in members)
				{
					top[i] = tops.Count;
					list.Add((level[i], pieces[i].Area));
				}
				tops.Add(new() { C = Median(list) });
			}
		}

		/// <summary>Pieces too small to be anything take what their longest neighbour has.</summary>
		void AbsorbSlivers(int[] top)
		{
			var longest = new Dictionary<int, (double Length, int Other)>();
			foreach (var edge in Map.Edges)
				foreach (var (piece, other) in ((int, int)[])[(edge.Left, edge.Right), (edge.Right, edge.Left)])
				{
					if (piece < 0 || other < 0 || Map.Pieces[piece].Area >= 0.05 || !IsLarger(other, piece)) continue;
					var length = Length(edge);
					if (!longest.TryGetValue(piece, out var known) || length > known.Length) longest[piece] = (length, other);
				}
			var order = new List<int>(longest.Keys);
			//the largest first, so that a sliver beside a sliver gets what that one has become
			order.Sort((a, b) => a == b ? 0 : IsLarger(a, b) ? -1 : 1);
			foreach (var piece in order) top[piece] = top[longest[piece].Other];

			bool IsLarger(int a, int b) => Map.Pieces[a].Area.CompareTo(Map.Pieces[b].Area) is var by && (by > 0 || (by == 0 && a < b));
		}

		/// <summary>Gives parts of a roof that hardly rise above or lie below their neighbour the neighbour's height.</summary>
		void Simplify(int[] top, double smallest)
		{
			var pieces = Map.Pieces;
			var parent = new int[pieces.Count];
			for (int round = 0; round < 12; ++round)
			{
				//a part is what is connected and has one roof
				for (int i = 0; i < parent.Length; ++i) parent[i] = i;
				foreach (var edge in Map.Edges)
					if (edge.Left >= 0 && edge.Right >= 0 && top[edge.Left] == top[edge.Right]) Join(parent, edge.Left, edge.Right);
				var parts = new SortedDictionary<int, (double Area, List<int> Members)>();
				for (int i = 0; i < parent.Length; ++i)
				{
					if (top[i] < 0) continue;
					var root = Find(parent, i);
					if (!parts.TryGetValue(root, out var part)) part = (0, []);
					part.Members.Add(i);
					parts[root] = (part.Area + pieces[i].Area, part.Members);
				}
				var beside = new Dictionary<int, SortedSet<int>>();
				foreach (var edge in Map.Edges)
				{
					if (edge.Left < 0 || edge.Right < 0 || top[edge.Left] < 0 || top[edge.Right] < 0) continue;
					int a = Find(parent, edge.Left), b = Find(parent, edge.Right);
					if (a == b) continue;
					(beside.TryGetValue(a, out var ofA) ? ofA : beside[a] = []).Add(b);
					(beside.TryGetValue(b, out var ofB) ? ofB : beside[b] = []).Add(a);
				}
				var changes = new List<(double Volume, int Part, int Into)>();
				foreach (var (root, (area, members)) in parts)
				{
					if (!beside.TryGetValue(root, out var others)) continue;
					(double Volume, int Part, int Into) best = (smallest, root, -1);
					foreach (var other in others)
					{
						//the smaller one gives way
						var larger = parts[other].Area;
						if (larger < area || (larger == area && other > root)) continue;
						double volume = 0;
						foreach (var i in members)
						{
							volume += Between(pieces[i], Tops[top[i]], Tops[top[other]]);
							if (volume >= best.Volume) break;
						}
						if (volume < best.Volume) best = (volume, root, other);
					}
					if (best.Into >= 0) changes.Add(best);
				}
				if (changes.Count == 0) return;
				changes.Sort();
				var taken = new HashSet<int>();
				foreach (var (_, part, into) in changes)
				{
					if (taken.Contains(part) || taken.Contains(into)) continue;
					taken.Add(part);
					var roof = top[into];
					foreach (var i in parts[part].Members) top[i] = roof;
				}
			}
		}

		/// <summary>The space between two roofs over a piece of the map.</summary>
		static double Between(MapPartition.Piece piece, Top one, Top two)
		{
			var (x, y) = piece.Middle;
			var sum = 2 * Math.Abs(one.At(x, y) - two.At(x, y));
			for (int k = 0; k < piece.X.Length; ++k) sum += Math.Abs(one.At(piece.X[k], piece.Y[k]) - two.At(piece.X[k], piece.Y[k]));
			return piece.Area * sum / (piece.X.Length + 2);
		}

		static double Median(List<(double Level, double Weight)> list)
		{
			list.Sort();
			double total = 0, sum = 0;
			foreach (var (_, weight) in list) total += weight;
			foreach (var (level, weight) in list)
				if ((sum += weight) >= total / 2) return level;
			return list[^1].Level;
		}

		static int Most(Dictionary<int, int> votes, out int winner)
		{
			(winner, var count) = (-1, 0);
			foreach (var (key, n) in votes)
				if (n > count || (n == count && key < winner)) (winner, count) = (key, n);
			return count;
		}

		static int Find(int[] parent, int i)
		{
			while (parent[i] != i) i = parent[i] = parent[parent[i]];
			return i;
		}

		static void Join(int[] parent, int a, int b)
		{
			(a, b) = (Find(parent, a), Find(parent, b));
			if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
		}

		//--- houses --------------------------------------------------------------------------------

		/// <summary>The house of every inside piece, -1 outside.</summary>
		int[] Houses(int[] top, List<Top> tops, bool[] guessed, out List<string?> names)
		{
			var pieces = Map.Pieces;
			var parent = new int[pieces.Count];
			var known = new int[pieces.Count];
			var votes = new Dictionary<int, int>();
			for (int i = 0; i < parent.Length; ++i)
			{
				(parent[i], known[i]) = (i, -1);
				if (all.City == null || top[i] < 0) continue;
				votes.Clear();
				foreach (var c in pieces[i].Cells)
					if (all.City.House[c] >= 0) votes[all.City.House[c]] = votes.GetValueOrDefault(all.City.House[c]) + 1;
				if (2 * Most(votes, out var home) > pieces[i].Cells.Count) known[i] = home;
			}
			var first = new Dictionary<int, int>();
			for (int i = 0; i < parent.Length; ++i)
				if (known[i] >= 0 && !first.TryAdd(known[i], i)) Join(parent, first[known[i]], i);

			var shared = new Dictionary<(int, int), double>();
			foreach (var edge in Map.Edges)
			{
				if (edge.Left < 0 || edge.Right < 0 || top[edge.Left] < 0 || top[edge.Right] < 0) continue;
				if (known[edge.Left] >= 0 && known[edge.Right] >= 0) continue;
				var (ax, ay) = Map.Corners[edge.From];
				var (bx, by) = Map.Corners[edge.To];
				//a guessed height says little about where a house ends
				var step = guessed[edge.Left] || guessed[edge.Right] ? GuessedHouseStep : HouseStep;
				if (all.City == null && Length(edge) > 0.5 && (top[edge.Left] == top[edge.Right]
					|| Math.Abs(tops[top[edge.Left]].At((ax + bx) / 2, (ay + by) / 2) - tops[top[edge.Right]].At((ax + bx) / 2, (ay + by) / 2)) < step))
					Join(parent, edge.Left, edge.Right);
			}
			//what is too small for a house, and what a city model does not know, joins its closest neighbour
			var smallest = all.City == null ? 25.0 : double.MaxValue;
			for (int round = 0; round < 8; ++round)
			{
				var areas = new Dictionary<int, double>();
				var named = new HashSet<int>();
				for (int i = 0; i < parent.Length; ++i)
				{
					if (top[i] < 0) continue;
					var root = Find(parent, i);
					areas[root] = areas.GetValueOrDefault(root) + pieces[i].Area;
					if (known[i] >= 0) named.Add(root);
				}
				shared.Clear();
				foreach (var edge in Map.Edges)
				{
					if (edge.Left < 0 || edge.Right < 0 || top[edge.Left] < 0 || top[edge.Right] < 0) continue;
					int a = Find(parent, edge.Left), b = Find(parent, edge.Right);
					if (a == b) continue;
					shared[(a, b)] = shared.GetValueOrDefault((a, b)) + Length(edge);
					shared[(b, a)] = shared.GetValueOrDefault((b, a)) + Length(edge);
				}
				var best = new SortedDictionary<int, (double Length, int With)>();
				foreach (var ((a, b), length) in shared)
				{
					if (named.Contains(a) || areas[a] >= smallest || (areas[b] < areas[a] && !named.Contains(b))) continue;
					if (!best.TryGetValue(a, out var other) || length > other.Length || (length == other.Length && b < other.With)) best[a] = (length, b);
				}
				if (best.Count == 0) break;
				foreach (var (a, (_, b)) in best)
					//joining two houses of a city model through a piece between them would lose one
					if (!(named.Contains(Find(parent, a)) && named.Contains(Find(parent, b))))
					{
						var isNamed = named.Contains(Find(parent, a)) || named.Contains(Find(parent, b));
						Join(parent, a, b);
						if (isNamed) named.Add(Find(parent, a));
					}
			}

			var house = new int[pieces.Count];
			names = [];
			var number = new Dictionary<int, int>();
			for (int i = 0; i < house.Length; ++i)
			{
				house[i] = -1;
				if (top[i] < 0) continue;
				var root = Find(parent, i);
				if (!number.TryGetValue(root, out house[i]))
				{
					number[root] = house[i] = names.Count;
					names.Add(null);
				}
				if (known[i] >= 0) names[house[i]] = all.City!.Names[known[i]];
			}
			return house;
		}
	}

	/// <summary>Turns the inside pieces of a block into closed surfaces, one per house.</summary>
	sealed class SolidMesher(FlatBuildings all, MapPartition map, int[] top, List<Top> tops, int[] house, List<string?> names)
	{
		/// <summary>Heights at one corner that differ by less are the same, metres.</summary>
		const double SameHeight = 0.03;

		readonly record struct Region(int House, int Top);

		sealed class Border
		{
			public int From, To;
			/// <summary>Numbers of the regions, -1 for outside.</summary>
			public int Left, Right;
		}

		readonly List<(double X, double Y)> Nodes = [.. map.Corners];
		readonly List<Region> Regions = [];
		List<Border> Borders = [];
		/// <summary>Nodes where two roofs cross. The wall between them changes sides there.</summary>
		readonly HashSet<int> Crossings = [];
		double[] Base = [];
		Dictionary<(int Node, int House), List<double>> Heights = [];

		public (List<BuildingShape> Houses, List<BuildingFace> Faces) Build()
		{
			var ofPiece = new int[top.Length];
			var numbers = new Dictionary<Region, int>();
			var shapes = new List<BuildingShape>();
			foreach (var _ in names) shapes.Add(new());
			for (int i = 0; i < top.Length; ++i)
			{
				ofPiece[i] = -1;
				if (house[i] < 0) continue;
				var region = new Region(house[i], top[i]);
				if (!numbers.TryGetValue(region, out ofPiece[i])) { numbers[region] = ofPiece[i] = Regions.Count; Regions.Add(region); }
				shapes[house[i]].Area += map.Pieces[i].Area;
			}
			foreach (var edge in map.Edges)
			{
				int left = edge.Left < 0 ? -1 : ofPiece[edge.Left], right = edge.Right < 0 ? -1 : ofPiece[edge.Right];
				if (left != right) Borders.Add(new() { From = edge.From, To = edge.To, Left = left, Right = right });
			}
			AddCrossings();
			DropStraightNodes();
			MeasureHeights();

			var faces = new List<BuildingFace>();
			var triangulator = new PolygonTriangulator();
			for (int r = 0; r < Regions.Count; ++r) Cover(r, triangulator, faces);
			for (int h = 0; h < shapes.Count; ++h) Floor(h, triangulator, faces);
			foreach (var border in Borders)
			{
				Wall(border, border.Left, border.Right, 1, faces);
				Wall(border, border.Right, border.Left, -1, faces);
			}

			var middle = new (double X, double Y, double Area)[shapes.Count];
			for (int i = 0; i < top.Length; ++i)
			{
				if (house[i] < 0) continue;
				var (x, y) = map.Pieces[i].Middle;
				var area = map.Pieces[i].Area;
				ref var m = ref middle[house[i]];
				m = (m.X + area * x, m.Y + area * y, m.Area + area);
			}
			var highest = new double[shapes.Count];
			Array.Fill(highest, double.MinValue);
			foreach (var ((_, h), list) in Heights) highest[h] = Math.Max(highest[h], list[^1]);
			var kept = new int[shapes.Count];
			var result = new List<BuildingShape>();
			for (int h = 0; h < shapes.Count; ++h)
			{
				var shape = shapes[h];
				kept[h] = -1;
				if (shape.Area < 8 || !(highest[h] - Base[h] >= LowestRoof)) continue;
				shape.Ground = Base[h];
				shape.Height = highest[h] - Base[h];
				shape.Id = names[h];
				(shape.X, shape.Y) = (middle[h].X / middle[h].Area, middle[h].Y / middle[h].Area);
				kept[h] = result.Count;
				result.Add(shape);
			}
			faces.RemoveAll(f => kept[f.House] < 0);
			foreach (var face in faces) face.House = kept[face.House];
			return (result, faces);
		}

		double TopAt(int region, int node) => tops[Regions[region].Top].At(Nodes[node].X, Nodes[node].Y);

		/// <summary>Puts a node where two roofs of a house change from one being higher to the other.</summary>
		void AddCrossings()
		{
			var result = new List<Border>(Borders.Count);
			foreach (var border in Borders)
			{
				result.Add(border);
				if (border.Left < 0 || border.Right < 0 || Regions[border.Left].House != Regions[border.Right].House) continue;
				double from = TopAt(border.Left, border.From) - TopAt(border.Right, border.From), to = TopAt(border.Left, border.To) - TopAt(border.Right, border.To);
				if (!(from * to < 0) || Math.Min(Math.Abs(from), Math.Abs(to)) < SameHeight) continue;
				var share = from / (from - to);
				var (ax, ay) = Nodes[border.From];
				var (bx, by) = Nodes[border.To];
				Crossings.Add(Nodes.Count);
				Nodes.Add((ax + share * (bx - ax), ay + share * (by - ay)));
				result.Add(new() { From = Nodes.Count - 1, To = border.To, Left = border.Left, Right = border.Right });
				border.To = Nodes.Count - 1;
			}
			Borders = result;
		}

		/// <summary>Joins borders that continue each other straight between the same two regions.</summary>
		void DropStraightNodes()
		{
			var at = new Dictionary<int, List<Border>>();
			foreach (var border in Borders)
			{
				Touch(border.From).Add(border);
				Touch(border.To).Add(border);
			}
			List<Border> Touch(int node)
			{
				if (!at.TryGetValue(node, out var list)) at[node] = list = [];
				return list;
			}
			var gone = new HashSet<Border>();
			var nodes = new List<int>(at.Keys);
			nodes.Sort();
			foreach (var node in nodes)
			{
				var list = at[node];
				if (list.Count != 2 || Crossings.Contains(node)) continue;
				Border a = list[0], b = list[1];
				//as if both ran the same way
				int start = a.From == node ? a.To : a.From, end = b.From == node ? b.To : b.From;
				if (start == end) continue;
				var (left, right) = a.To == node ? (a.Left, a.Right) : (a.Right, a.Left);
				if ((left, right) != (b.From == node ? (b.Left, b.Right) : (b.Right, b.Left))) continue;
				var line = MapLine.Through(Nodes[start].X, Nodes[start].Y, Nodes[end].X, Nodes[end].Y);
				if (!(Math.Abs(line.Distance(Nodes[node].X, Nodes[node].Y)) < 0.01)) continue;
				double t = line.Along(Nodes[node].X, Nodes[node].Y), t0 = line.Along(Nodes[start].X, Nodes[start].Y), t1 = line.Along(Nodes[end].X, Nodes[end].Y);
				if (!(t > t0 && t < t1)) continue;
				var share = (t - t0) / (t1 - t0);
				if (Bends(left) || Bends(right)) continue;
				bool Bends(int region) => region >= 0 && Math.Abs(TopAt(region, start) * (1 - share) + TopAt(region, end) * share - TopAt(region, node)) > 0.02;
				var joined = new Border { From = start, To = end, Left = left, Right = right };
				gone.Add(a);
				gone.Add(b);
				foreach (var other in (int[])[start, end])
				{
					at[other].Remove(other == start ? a : b);
					at[other].Add(joined);
				}
				list.Clear();
				Borders.Add(joined);
			}
			Borders.RemoveAll(gone.Contains);
		}

		void MeasureHeights()
		{
			Base = new double[names.Count];
			Array.Fill(Base, double.MaxValue);
			foreach (var border in Borders)
				foreach (var region in (int[])[border.Left, border.Right])
				{
					if (region < 0) continue;
					var h = Regions[region].House;
					foreach (var node in (int[])[border.From, border.To])
						Base[h] = Math.Min(Base[h], all.Ground.At((float)Nodes[node].X, (float)Nodes[node].Y));
				}
			foreach (var border in Borders)
				foreach (var region in (int[])[border.Left, border.Right])
				{
					if (region < 0) continue;
					var h = Regions[region].House;
					foreach (var node in (int[])[border.From, border.To])
					{
						if (!Heights.TryGetValue((node, h), out var list)) Heights[(node, h)] = list = [];
						list.Add(Math.Max(Base[h] + 1, TopAt(region, node)));
						var other = region == border.Left ? border.Right : border.Left;
						if (other < 0 || Regions[other].House != h) list.Add(Base[h]);
					}
				}
			foreach (var ((_, h), list) in Heights)
			{
				list.Sort();
				var kept = 0;
				for (int i = 0; i < list.Count;)
				{
					var j = i + 1;
					while (j < list.Count && list[j] - list[j - 1] < SameHeight) ++j;
					//the floor stays where it is
					list[kept++] = list[i] == Base[h] ? list[i] : (list[i] + list[j - 1]) / 2;
					i = j;
				}
				list.RemoveRange(kept, list.Count - kept);
			}
		}

		/// <summary>Height of a region's roof at a node, the same number for all roofs that meet there.</summary>
		double Level(int region, int node)
		{
			var list = Heights[(node, Regions[region].House)];
			var z = Math.Max(Base[Regions[region].House] + 1, TopAt(region, node));
			var best = list[0];
			foreach (var level in list) if (Math.Abs(level - z) < Math.Abs(best - z)) best = level;
			return best;
		}

		/// <summary>The rings around what <paramref name="isInside"/> accepts, which is on their left, by outer ring with its holes.</summary>
		List<List<List<int>>> Rings(Predicate<int> isInside)
		{
			var leaving = new SortedDictionary<int, List<int>>();
			foreach (var border in Borders)
			{
				bool left = isInside(border.Left), right = isInside(border.Right);
				if (left == right) continue;
				var (from, to) = left ? (border.From, border.To) : (border.To, border.From);
				if (!leaving.TryGetValue(from, out var list)) leaving[from] = list = [];
				list.Add(to);
			}
			foreach (var list in leaving.Values) list.Sort();
			List<List<int>> outer = [], holes = [];
			foreach (var start in leaving.Keys)
				while (leaving[start].Count > 0)
				{
					var ring = new List<int>();
					int node = start, before = -1;
					while (leaving.TryGetValue(node, out var next) && next.Count > 0)
					{
						var pick = 0;
						if (next.Count > 1 && before >= 0)
						{
							//the first one clockwise from where the ring came from keeps touching parts separate
							var back = Math.Atan2(Nodes[before].Y - Nodes[node].Y, Nodes[before].X - Nodes[node].X);
							var least = double.MaxValue;
							for (int i = 0; i < next.Count; ++i)
							{
								var turn = back - Math.Atan2(Nodes[next[i]].Y - Nodes[node].Y, Nodes[next[i]].X - Nodes[node].X);
								while (turn <= 1e-9) turn += 2 * Math.PI;
								if (turn < least) { least = turn; pick = i; }
							}
						}
						ring.Add(node);
						(before, node) = (node, next[pick]);
						next.RemoveAt(pick);
						if (node == start) break;
					}
					if (ring.Count >= 3) (Area(ring) > 0 ? outer : holes).Add(ring);
				}
			var result = new List<List<List<int>>>();
			foreach (var ring in outer) result.Add([ring]);
			foreach (var hole in holes)
			{
				var best = -1;
				for (int i = 0; i < outer.Count; ++i)
					if (Contains(outer[i], hole) && (best < 0 || Area(outer[i]) < Area(outer[best]))) best = i;
				if (best >= 0) result[best].Add(hole);
			}
			return result;
		}

		double Area(List<int> ring)
		{
			double sum = 0;
			var (x0, y0) = Nodes[ring[0]];
			for (int i = 1; i + 1 < ring.Count; ++i)
				sum += (Nodes[ring[i]].X - x0) * (Nodes[ring[i + 1]].Y - y0) - (Nodes[ring[i + 1]].X - x0) * (Nodes[ring[i]].Y - y0);
			return sum / 2;
		}

		bool Contains(List<int> ring, List<int> hole)
		{
			//a corner of the hole that is not also one of the ring's
			var test = hole.Find(node => !ring.Contains(node));
			if (hole.TrueForAll(ring.Contains)) return Area(ring) > -Area(hole);
			var (x, y) = Nodes[test];
			var inside = false;
			for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
			{
				var (ax, ay) = Nodes[ring[i]];
				var (bx, by) = Nodes[ring[j]];
				if (ay > y != by > y && x < (bx - ax) * (y - ay) / (by - ay) + ax) inside = !inside;
			}
			return inside;
		}

		void Fill(Predicate<int> isInside, PolygonTriangulator triangulator, BuildingFace face, Func<int, double> level, bool down)
		{
			var triangles = new List<int>();
			foreach (var rings in Rings(isInside))
			{
				var nodes = new List<int>();
				var holes = new List<int>();
				foreach (var ring in rings)
				{
					if (nodes.Count > 0) holes.Add(ring.Count);
					nodes.AddRange(ring);
				}
				var flat = new double[3 * nodes.Count];
				for (int i = 0; i < nodes.Count; ++i) (flat[3 * i], flat[3 * i + 1]) = Nodes[nodes[i]];
				triangles.Clear();
				if (!triangulator.Triangulate(flat, rings[0].Count, holes.ToArray(), triangles)) continue;
				FlatTriangles.UseEveryCorner(flat, rings, triangles);
				FlatTriangles.Improve(flat, triangles);
				var first = face.Corners.Count / 3;
				foreach (var node in nodes) face.Corners.AddRange([Nodes[node].X, Nodes[node].Y, level(node)]);
				for (int i = 0; i < triangles.Count; i += 3)
				{
					face.Triangles.Add(first + triangles[i]);
					face.Triangles.Add(first + triangles[down ? i + 2 : i + 1]);
					face.Triangles.Add(first + triangles[down ? i + 1 : i + 2]);
				}
			}
		}

		void Cover(int region, PolygonTriangulator triangulator, List<BuildingFace> faces)
		{
			var slope = tops[Regions[region].Top];
			var length = Math.Sqrt(slope.A * slope.A + slope.B * slope.B + 1);
			var face = new BuildingFace { House = Regions[region].House, Kind = BuildingSurfaceKind.Roof, NX = -slope.A / length, NY = -slope.B / length, NZ = 1 / length };
			Fill(r => r == region, triangulator, face, node => Level(region, node), false);
			if (face.Triangles.Count == 0) return;
			//a roof that is cut off at its lowest or highest point does not follow its plane there
			double nx = 0, ny = 0, nz = 0;
			for (int i = 0; i < face.Triangles.Count; i += 3)
			{
				int a = 3 * face.Triangles[i], b = 3 * face.Triangles[i + 1], c = 3 * face.Triangles[i + 2];
				var p = face.Corners;
				double ux = p[b] - p[a], uy = p[b + 1] - p[a + 1], uz = p[b + 2] - p[a + 2], vx = p[c] - p[a], vy = p[c + 1] - p[a + 1], vz = p[c + 2] - p[a + 2];
				(nx, ny, nz) = (nx + uy * vz - uz * vy, ny + uz * vx - ux * vz, nz + ux * vy - uy * vx);
			}
			length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
			if (length > 1e-9) (face.NX, face.NY, face.NZ) = (nx / length, ny / length, nz / length);
			faces.Add(face);
		}

		void Floor(int h, PolygonTriangulator triangulator, List<BuildingFace> faces)
		{
			var face = new BuildingFace { House = h, Kind = BuildingSurfaceKind.Ground, NZ = -1 };
			Fill(r => r >= 0 && Regions[r].House == h, triangulator, face, _ => Base[h], true);
			if (face.Triangles.Count > 0) faces.Add(face);
		}

		/// <summary>The part of a region's side that its neighbour does not hide, down to the floor unless both are one house.</summary>
		void Wall(Border border, int region, int beyond, int sign, List<BuildingFace> faces)
		{
			if (region < 0) return;
			var h = Regions[region].House;
			//walking with the region on the left, outside is on the right
			var (p, q) = sign > 0 ? (border.From, border.To) : (border.To, border.From);
			var same = beyond >= 0 && Regions[beyond].House == h;
			double pHigh = Level(region, p), qHigh = Level(region, q), pLow = same ? Level(beyond, p) : Base[h], qLow = same ? Level(beyond, q) : Base[h];
			if (pHigh <= pLow && qHigh <= qLow) return;
			double dx = Nodes[q].X - Nodes[p].X, dy = Nodes[q].Y - Nodes[p].Y, length = Math.Sqrt(dx * dx + dy * dy);
			var face = new BuildingFace { House = h, Kind = BuildingSurfaceKind.Wall, NX = dy / length, NY = -dx / length };
			List<double> left = Chain(p, pLow, pHigh), right = Chain(q, qLow, qHigh);
			foreach (var z in left) face.Corners.AddRange([Nodes[p].X, Nodes[p].Y, z]);
			foreach (var z in right) face.Corners.AddRange([Nodes[q].X, Nodes[q].Y, z]);
			for (int i = 0, j = 0; i + 1 < left.Count || j + 1 < right.Count;)
			{
				//up whichever side is lower
				var up = j + 1 >= right.Count || (i + 1 < left.Count && left[i + 1] <= right[j + 1]);
				if (up) face.Triangles.AddRange([i, left.Count + j, ++i]);
				else face.Triangles.AddRange([i, left.Count + j, left.Count + ++j]);
			}
			faces.Add(face);

			List<double> Chain(int node, double low, double high)
			{
				var chain = new List<double> { low };
				if (high <= low) return chain;
				foreach (var level in Heights[(node, h)])
					if (level > low && level < high) chain.Add(level);
				chain.Add(high);
				return chain;
			}
		}
	}
}
