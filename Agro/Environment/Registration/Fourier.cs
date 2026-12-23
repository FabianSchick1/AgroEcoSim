using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Agro;

/// <summary>Two-dimensional Fourier transform of square images whose side is a power of two, in place.</summary>
sealed class Fourier
{
	/// <summary>Columns transformed together.</summary>
	const int Strip = 32;

	readonly int Size;
	/// <summary>Twiddle factors of all stages in a row: the stage with half length h starts at h.</summary>
	readonly float[] Cos, Sin;
	readonly int[] Reversed;

	public Fourier(int size)
	{
		Size = size;
		Cos = new float[size];
		Sin = new float[size];
		for (int half = 1; half < size; half <<= 1)
			for (int k = 0; k < half; ++k)
			{
				Cos[half + k] = (float)Math.Cos(Math.PI * k / half);
				Sin[half + k] = (float)-Math.Sin(Math.PI * k / half);
			}
		Reversed = new int[size];
		for (int i = 1; i < size; ++i) Reversed[i] = (Reversed[i >> 1] >> 1) | ((i & 1) * (size >> 1));
	}

	public void Forward(float[] re, float[] im)
	{
		for (int row = 0; row < Size; ++row) Row(re.AsSpan(row * Size, Size), im.AsSpan(row * Size, Size));
		var strip = new float[2 * Size * Strip];
		for (int first = 0; first < Size; first += Strip) Columns(re, im, first, strip);
	}

	/// <summary>Not divided by the number of pixels: only the place of a maximum is of interest.</summary>
	/// <remarks>Swapping the two parts turns a forward transform into the inverse one.</remarks>
	public void Inverse(float[] re, float[] im) => Forward(im, re);

	void Row(Span<float> re, Span<float> im)
	{
		for (int i = 0; i < re.Length; ++i)
		{
			var j = Reversed[i];
			if (i >= j) continue;
			(re[i], re[j]) = (re[j], re[i]);
			(im[i], im[j]) = (im[j], im[i]);
		}
		for (int half = 1; half < Size; half <<= 1)
		{
			var cos = Cos.AsSpan(half, half);
			var sin = Sin.AsSpan(half, half);
			for (int block = 0; block < Size; block += 2 * half)
				Butterflies(re.Slice(block, half), im.Slice(block, half), re.Slice(block + half, half), im.Slice(block + half, half), cos, sin);
		}
	}

	static void Butterflies(Span<float> ar, Span<float> ai, Span<float> br, Span<float> bi, ReadOnlySpan<float> cos, ReadOnlySpan<float> sin)
	{
		var i = 0;
		if (Vector<float>.Count <= ar.Length)
		{
			Span<Vector<float>> var = MemoryMarshal.Cast<float, Vector<float>>(ar), vai = MemoryMarshal.Cast<float, Vector<float>>(ai),
				vbr = MemoryMarshal.Cast<float, Vector<float>>(br), vbi = MemoryMarshal.Cast<float, Vector<float>>(bi);
			ReadOnlySpan<Vector<float>> vc = MemoryMarshal.Cast<float, Vector<float>>(cos), vs = MemoryMarshal.Cast<float, Vector<float>>(sin);
			for (int v = 0; v < var.Length; ++v)
			{
				Vector<float> x = vbr[v] * vc[v] - vbi[v] * vs[v], y = vbr[v] * vs[v] + vbi[v] * vc[v];
				vbr[v] = var[v] - x; vbi[v] = vai[v] - y;
				var[v] += x; vai[v] += y;
			}
			i = var.Length * Vector<float>.Count;
		}
		for (; i < ar.Length; ++i)
		{
			float x = br[i] * cos[i] - bi[i] * sin[i], y = br[i] * sin[i] + bi[i] * cos[i];
			br[i] = ar[i] - x; bi[i] = ai[i] - y;
			ar[i] += x; ai[i] += y;
		}
	}

	void Columns(float[] re, float[] im, int first, float[] strip)
	{
		//In the image, the pixels of a column are a power of two apart and would all compete for the same few cache
		//lines; side by side they do not. Copied in bit-reversed order right away.
		var parts = strip.AsSpan();
		Span<float> partRe = parts[..(Size * Strip)], partIm = parts[(Size * Strip)..];
		for (int row = 0; row < Size; ++row)
		{
			re.AsSpan(Reversed[row] * Size + first, Strip).CopyTo(partRe[(row * Strip)..]);
			im.AsSpan(Reversed[row] * Size + first, Strip).CopyTo(partIm[(row * Strip)..]);
		}
		var width = Strip / Vector<float>.Count;
		Span<Vector<float>> vr = MemoryMarshal.Cast<float, Vector<float>>(partRe), vi = MemoryMarshal.Cast<float, Vector<float>>(partIm);
		for (int half = 1; half < Size; half <<= 1)
			for (int block = 0; block < Size; block += 2 * half)
				for (int k = 0; k < half; ++k)
				{
					var cos = new Vector<float>(Cos[half + k]);
					var sin = new Vector<float>(Sin[half + k]);
					Span<Vector<float>> ar = vr.Slice((block + k) * width, width), ai = vi.Slice((block + k) * width, width),
						br = vr.Slice((block + k + half) * width, width), bi = vi.Slice((block + k + half) * width, width);
					for (int v = 0; v < ar.Length; ++v)
					{
						Vector<float> x = br[v] * cos - bi[v] * sin, y = br[v] * sin + bi[v] * cos;
						br[v] = ar[v] - x; bi[v] = ai[v] - y;
						ar[v] += x; ai[v] += y;
					}
				}
		for (int row = 0; row < Size; ++row)
		{
			partRe.Slice(row * Strip, Strip).CopyTo(re.AsSpan(row * Size + first, Strip));
			partIm.Slice(row * Strip, Strip).CopyTo(im.AsSpan(row * Size + first, Strip));
		}
	}
}
