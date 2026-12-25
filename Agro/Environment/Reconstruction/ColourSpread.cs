using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>Gives the parts of a surface that have no colour of their own the colour of what they adjoin.</summary>
static class ColourSpread
{
	/// <summary>Fills in colours along the edges of the surface. The marks stay: only measured colours are
	/// <see cref="EnvironmentDataset.Coloured"/>. Does nothing where no corner has a colour.</summary>
	public static void Fill(EnvironmentDataset layer)
	{
		if (layer.Appearance is not { } look) return;
		//corners at one place are one, whichever face they belong to
		var place = new int[layer.VertexCount];
		var places = new Dictionary<(double, double, double), int>(layer.VertexCount);
		for (int v = 0; v < place.Length; ++v)
		{
			var key = (layer.Positions[3 * v], layer.Positions[3 * v + 1], layer.Positions[3 * v + 2]);
			if (!places.TryGetValue(key, out place[v])) places[key] = place[v] = places.Count;
		}
		var sums = new (long R, long G, long B, int N)[places.Count];
		for (int v = 0; v < place.Length; ++v) if ((look[4 * v + 3] & EnvironmentDataset.Coloured) != 0) Add(ref sums[place[v]], look[4 * v], look[4 * v + 1], look[4 * v + 2]);
		var colour = new (byte R, byte G, byte B)[sums.Length];
		var known = new bool[sums.Length];
		var front = new List<int>();
		(long R, long G, long B, int N) all = default;
		for (int p = 0; p < sums.Length; ++p)
		{
			if (sums[p].N == 0) continue;
			(known[p], colour[p]) = (true, Mean(sums[p]));
			Add(ref all, colour[p].R, colour[p].G, colour[p].B);
			front.Add(p);
		}
		if (all.N == 0) return;

		var first = new int[places.Count + 1];
		foreach (var i in layer.Indices) ++first[place[i] + 1];
		for (int p = 0; p < places.Count; ++p) first[p + 1] += first[p];
		var next = (int[])first.Clone();
		var corners = new int[layer.Indices.Length];
		for (int i = 0; i < layer.Indices.Length; ++i) corners[next[place[layer.Indices[i]]]++] = i;

		while (front.Count > 0)
		{
			var reached = new List<int>();
			foreach (var p in front)
				for (int k = first[p]; k < first[p + 1]; ++k)
				{
					var triangle = corners[k] - corners[k] % 3;
					for (int i = triangle; i < triangle + 3; ++i)
					{
						var q = place[layer.Indices[i]];
						if (known[q]) continue;
						if (sums[q].N == 0) reached.Add(q);
						Add(ref sums[q], colour[p].R, colour[p].G, colour[p].B);
					}
				}
			foreach (var q in reached) (known[q], colour[q]) = (true, Mean(sums[q]));
			front = reached;
		}
		var mean = Mean(all);
		for (int v = 0; v < place.Length; ++v)
		{
			if ((look[4 * v + 3] & EnvironmentDataset.Coloured) != 0) continue;
			(look[4 * v], look[4 * v + 1], look[4 * v + 2]) = known[place[v]] ? colour[place[v]] : mean;
		}

		static void Add(ref (long R, long G, long B, int N) sum, byte r, byte g, byte b) => sum = (sum.R + r, sum.G + g, sum.B + b, sum.N + 1);
		static (byte, byte, byte) Mean((long R, long G, long B, int N) sum) => ((byte)Math.Max(1, sum.R / sum.N), (byte)Math.Max(1, sum.G / sum.N), (byte)Math.Max(1, sum.B / sum.N));
	}
}
