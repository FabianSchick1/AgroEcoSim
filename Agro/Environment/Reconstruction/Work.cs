using System;
using System.Threading;
using System.Threading.Tasks;

namespace Agro;

/// <summary>Parallel loops of a reconstruction, on as many cores as its job may use and until it is cancelled.</summary>
static class Work
{
	[ThreadStatic] static ParallelOptions? Options;

	/// <summary>Limits the loops started from this thread until the result is disposed.</summary>
	public static IDisposable Limit(int cores, CancellationToken stop)
	{
		var before = new Scope(Options);
		Options = new() { MaxDegreeOfParallelism = cores <= 0 ? -1 : cores, CancellationToken = stop };
		return before;
	}

	public static void For(int from, int to, Action<int> body)
	{
		if (Options != null) Parallel.For(from, to, Options, body);
		else Parallel.For(from, to, body);
	}

	sealed class Scope(ParallelOptions? before) : IDisposable
	{
		public void Dispose() => Options = before;
	}
}
