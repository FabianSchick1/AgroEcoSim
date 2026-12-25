using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>A flat piece of a building: all points p with <c>NX x + NY y + NZ z = D</c>.</summary>
public sealed class ScanPlane
{
	public double NX, NY, NZ, D;
	public PointMoments Moments;
	/// <summary>The surface elements that form it.</summary>
	public List<int> Elements = [];
	public float Low = float.MaxValue, High = float.MinValue;

	/// <summary>Steeper than 80 degrees. The mansard roofs of old city houses reach 75.</summary>
	public bool IsWall => Math.Abs(NZ) < 0.17;
	public double Area => Elements.Count * (SurfaceElements.Cell * SurfaceElements.Cell * 0.8);
	public double Distance(double x, double y, double z) => NX * x + NY * y + NZ * z - D;
	/// <summary>Height of the plane above a point of the map.</summary>
	public double Height(double x, double y) => (D - NX * x - NY * y) / NZ;

	public double Fit()
	{
		//about the middle, because products of coordinates of hundreds of metres lose the millimetres that count here
		double x = Moments.X / Moments.N, y = Moments.Y / Moments.N, z = Moments.Z / Moments.N;
		(NX, NY, NZ) = Moments.Normal(out var across, out _, out _);
		if (NZ < 0) (NX, NY, NZ) = (-NX, -NY, -NZ);
		D = NX * x + NY * y + NZ * z;
		return Math.Sqrt(across);
	}
}

/// <summary>Finds the flat pieces among the surface elements by letting them grow from the flattest ones.</summary>
public static class ScanPlanes
{
	/// <summary>Smaller pieces are not worth a wall or a roof of their own, square metres.</summary>
	public const double MinArea = 3.0;
	const float MaxRoughness = 0.04f;
	const double Reach = 0.12;
	static readonly double Agreement = Math.Cos(25 * Math.PI / 180);

	/// <summary>Returns the planes, largest first, and for every element the plane it belongs to or -1.</summary>
	public static List<ScanPlane> Find(SurfaceElements elements, out int[] owner)
	{
		var count = elements.Count;
		owner = new int[count];
		Array.Fill(owner, -1);
		var seeds = new int[count];
		var keys = new float[count];
		var flat = 0;
		for (int i = 0; i < count; ++i)
			if (elements.Roughness[i] < MaxRoughness) { seeds[flat] = i; keys[flat++] = elements.Roughness[i]; }
		//equal keys in the order of the elements, whatever the sort does with them
		Array.Sort(keys, seeds, 0, flat, null);
		for (int from = 0; from < flat;)
		{
			var to = from + 1;
			while (to < flat && keys[to] == keys[from]) ++to;
			if (to - from > 1) Array.Sort(seeds, from, to - from);
			from = to;
		}

		var tried = new int[count];
		var planes = new List<ScanPlane>();
		var queue = new List<int>();
		Span<int> around = stackalloc int[27];
		var attempt = 0;
		for (int s = 0; s < flat; ++s)
		{
			var seed = seeds[s];
			//an element that a piece too small has claimed does not start another
			if (owner[seed] >= 0 || tried[seed] != 0) continue;
			++attempt;
			var plane = new ScanPlane { NX = elements.NormalX[seed], NY = elements.NormalY[seed], NZ = elements.NormalZ[seed] };
			plane.D = plane.NX * elements.X[seed] + plane.NY * elements.Y[seed] + plane.NZ * elements.Z[seed];
			queue.Clear();
			queue.Add(seed);
			tried[seed] = attempt;
			var refit = 12;
			for (int head = 0; head < queue.Count; ++head)
			{
				var element = queue[head];
				plane.Moments.Add(elements.Of(element));
				if (head + 1 == refit)
				{
					plane.Fit();
					refit += Math.Max(12, refit / 2);
				}
				foreach (var next in around[..elements.Around(element, around)])
				{
					if (owner[next] >= 0 || tried[next] == attempt || elements.Roughness[next] >= 2 * MaxRoughness) continue;
					var agreement = plane.NX * elements.NormalX[next] + plane.NY * elements.NormalY[next] + plane.NZ * elements.NormalZ[next];
					if (Math.Abs(agreement) < Agreement || Math.Abs(plane.Distance(elements.X[next], elements.Y[next], elements.Z[next])) > Reach) continue;
					tried[next] = attempt;
					queue.Add(next);
				}
			}
			if (queue.Count * SurfaceElements.Cell * SurfaceElements.Cell * 0.8 < MinArea) continue;
			plane.Fit();
			//the first elements were taken before the plane was known well
			plane.Moments = default;
			foreach (var element in queue)
			{
				if (Math.Abs(plane.Distance(elements.X[element], elements.Y[element], elements.Z[element])) > Reach) { tried[element] = 0; continue; }
				plane.Elements.Add(element);
				plane.Moments.Add(elements.Of(element));
				plane.Low = Math.Min(plane.Low, elements.Z[element]);
				plane.High = Math.Max(plane.High, elements.Z[element]);
			}
			if (plane.Area < MinArea) continue;
			plane.Fit();
			foreach (var element in plane.Elements) owner[element] = planes.Count;
			planes.Add(plane);
		}
		return planes;
	}
}
