using System;
using System.Collections.Generic;

namespace Agro;

/// <summary>
/// Splits a network of cells in two where that is cheapest: each cell has a price for either side, each pair of
/// neighbours one for being apart. Dinic's algorithm on whole numbers, so the result does not depend on rounding.
/// </summary>
sealed class MinimumCut(int cells)
{
	const double Unit = 1000;
	readonly int[] Head = Filled(cells + 2);
	readonly List<int> To = [], Next = [];
	readonly List<long> Capacity = [];
	int Source => cells;
	int Sink => cells + 1;

	static int[] Filled(int count)
	{
		var result = new int[count];
		Array.Fill(result, -1);
		return result;
	}

	void Link(int a, int b, long forward, long backward)
	{
		To.Add(b); Capacity.Add(forward); Next.Add(Head[a]); Head[a] = To.Count - 1;
		To.Add(a); Capacity.Add(backward); Next.Add(Head[b]); Head[b] = To.Count - 1;
	}

	public void Prices(int cell, double inside, double outside)
	{
		long i = (long)(inside * Unit), o = (long)(outside * Unit), common = Math.Min(i, o);
		if (o > common) Link(Source, cell, o - common, 0);
		else if (i > common) Link(cell, Sink, i - common, 0);
	}

	public void Apart(int a, int b, double price)
	{
		var p = (long)(price * Unit);
		if (p > 0) Link(a, b, p, p);
	}

	/// <summary>Which cells are inside. A cell without any evidence is outside.</summary>
	public bool[] Solve()
	{
		var level = new int[cells + 2];
		var next = new int[cells + 2];
		var queue = new Queue<int>();
		var path = new List<int>();
		while (true)
		{
			Array.Fill(level, -1);
			level[Source] = 0;
			queue.Enqueue(Source);
			while (queue.TryDequeue(out var node))
				for (int e = Head[node]; e >= 0; e = Next[e])
					if (Capacity[e] > 0 && level[To[e]] < 0) { level[To[e]] = level[node] + 1; queue.Enqueue(To[e]); }
			if (level[Sink] < 0) break;
			Head.CopyTo(next, 0);
			path.Clear();
			for (int node = Source; ;)
			{
				if (node == Sink)
				{
					var flow = long.MaxValue;
					foreach (var e in path) flow = Math.Min(flow, Capacity[e]);
					var cut = -1;
					for (int i = 0; i < path.Count; ++i)
					{
						Capacity[path[i]] -= flow;
						Capacity[path[i] ^ 1] += flow;
						if (cut < 0 && Capacity[path[i]] == 0) cut = i;
					}
					node = To[path[cut] ^ 1];
					path.RemoveRange(cut, path.Count - cut);
					continue;
				}
				while (next[node] >= 0 && !(Capacity[next[node]] > 0 && level[To[next[node]]] == level[node] + 1)) next[node] = Next[next[node]];
				if (next[node] >= 0)
				{
					path.Add(next[node]);
					node = To[next[node]];
				}
				else
				{
					if (path.Count == 0) break;
					level[node] = -1;
					node = To[path[^1] ^ 1];
					path.RemoveAt(path.Count - 1);
				}
			}
		}
		var inside = new bool[cells];
		for (int i = 0; i < cells; ++i) inside[i] = level[i] >= 0;
		return inside;
	}
}
