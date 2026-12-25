using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using StbImageSharp;

namespace Agro;

/// <summary>
/// Gives colours from photos to the points of a cloud that has none.
/// </summary>
/// <remarks>
/// The photos need known positions: <c>cameras.txt</c> and <c>images.txt</c> as COLMAP writes them and most photogrammetry
/// programs export them, in the cloud's coordinates. A point takes its colour only from photos that see it, which the
/// cloud itself tells: what lies closer in the same direction hides it.
/// </remarks>
static class PhotoColours
{
	sealed class Camera
	{
		public int Width, Height;
		public double FX, FY, CX, CY, K1, K2, P1, P2;
	}

	sealed class Pose
	{
		public required Camera Camera;
		public required string Path;
		/// <summary>Where it stands, and its right, down and forward axis, in the cloud's coordinates.</summary>
		public double[] Centre = [], Right = [], Down = [], Forward = [];
	}

	/// <summary>Colours the points without a colour and returns how many photos were used. <paramref name="photos"/> has the
	/// paths by file name; <paramref name="transform"/> leads from the scan's coordinates to the map.</summary>
	/// <exception cref="InvalidDataException">The camera files cannot be read, or none of the photos is among them.</exception>
	public static int Apply(ThinnedCloud cloud, string cameras, string images, IReadOnlyDictionary<string, string> photos, ThinnedCloud.Transform transform, Action<double>? progress = null)
	{
		if (cloud.Colour != null && cloud.Coloured == null) return 0;
		var poses = Poses(Cameras(cameras), images, photos, transform, cloud.Origin);
		var sums = new float[4 * cloud.Count];
		for (int p = 0; p < poses.Count; ++p)
		{
			Add(cloud, poses[p], sums);
			progress?.Invoke((p + 1.0) / poses.Count);
		}
		var colour = cloud.Colour ??= new byte[3 * cloud.Count];
		var known = cloud.Coloured;
		var coloured = new bool[cloud.Count];
		for (int i = 0; i < cloud.Count; ++i)
		{
			if (known != null && known[i]) { coloured[i] = true; continue; }
			var weight = sums[4 * i + 3];
			if (weight <= 0) continue;
			coloured[i] = true;
			for (int k = 0; k < 3; ++k) colour[3 * i + k] = (byte)Math.Clamp(sums[4 * i + k] / weight, 1, 255);
		}
		cloud.Coloured = coloured;
		return poses.Count;
	}

	static void Add(ThinnedCloud cloud, Pose pose, float[] sums)
	{
		var image = ImageResult.FromMemory(File.ReadAllBytes(pose.Path), ColorComponents.RedGreenBlue);
		//exported at another size than the cameras were computed at
		double sx = (double)image.Width / pose.Camera.Width, sy = (double)image.Height / pose.Camera.Height;
		//depths on a grid that is coarse enough for the points to close it
		const int Across = 480;
		var scale = (double)Across / image.Width;
		int width = Across, height = Math.Max(1, (int)(image.Height * scale) + 1);
		var depth = new float[width * height];
		Array.Fill(depth, float.MaxValue);
		var chunks = (cloud.Count + 65535) / 65536;
		var found = new List<(int Point, float X, float Y, float Depth)>[chunks];
		Work.For(0, chunks, chunk =>
		{
			var list = found[chunk] = [];
			for (int i = chunk * 65536; i < Math.Min(cloud.Count, (chunk + 1) * 65536); ++i)
			{
				double x = cloud.X[i] - pose.Centre[0], y = cloud.Y[i] - pose.Centre[1], z = cloud.Z[i] - pose.Centre[2];
				var forward = x * pose.Forward[0] + y * pose.Forward[1] + z * pose.Forward[2];
				if (forward < 0.3 || forward > 200) continue;
				double u = (x * pose.Right[0] + y * pose.Right[1] + z * pose.Right[2]) / forward, v = (x * pose.Down[0] + y * pose.Down[1] + z * pose.Down[2]) / forward, r = u * u + v * v;
				var c = pose.Camera;
				//far outside the picture the distortion folds points back into it
				if (r > 4) continue;
				var bend = 1 + r * (c.K1 + r * c.K2);
				double px = (c.FX * (u * bend + 2 * c.P1 * u * v + c.P2 * (r + 2 * u * u)) + c.CX) * sx, py = (c.FY * (v * bend + c.P1 * (r + 2 * v * v) + 2 * c.P2 * u * v) + c.CY) * sy;
				if (px >= 0 && py >= 0 && px < image.Width && py < image.Height) list.Add((i, (float)px, (float)py, (float)forward));
			}
		});
		foreach (var list in found)
			foreach (var (_, x, y, d) in list)
			{
				int column = (int)(x * scale), row = (int)(y * scale);
				//a point covers more of a near view
				var reach = d < 10 ? 2 : 1;
				for (int j = Math.Max(0, row - reach); j <= Math.Min(height - 1, row + reach); ++j)
					for (int i = Math.Max(0, column - reach); i <= Math.Min(width - 1, column + reach); ++i)
						depth[j * width + i] = Math.Min(depth[j * width + i], d);
			}
		Work.For(0, chunks, chunk =>
		{
			foreach (var (i, x, y, d) in found[chunk])
			{
				if (cloud.Coloured != null && cloud.Coloured[i]) continue;
				if (d > depth[(int)(y * scale) * width + (int)(x * scale)] * 1.03f + 0.15f) continue;
				var at = 3 * ((int)y * image.Width + (int)x);
				var weight = 1 / (d * d);
				for (int k = 0; k < 3; ++k) sums[4 * i + k] += weight * image.Data[at + k];
				sums[4 * i + 3] += weight;
			}
		});
	}

	static Dictionary<string, Camera> Cameras(string text)
	{
		var result = new Dictionary<string, Camera>(StringComparer.Ordinal);
		foreach (var line in Lines(text))
		{
			var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			if (parts.Length < 7) throw new InvalidDataException("cameras.txt has a line that does not describe a camera.");
			var n = new double[parts.Length - 4];
			for (int i = 0; i < n.Length; ++i) n[i] = Number(parts[4 + i], "cameras.txt");
			var camera = new Camera { Width = (int)Number(parts[2], "cameras.txt"), Height = (int)Number(parts[3], "cameras.txt") };
			var model = parts[1];
			var needed = model switch { "SIMPLE_PINHOLE" => 3, "PINHOLE" => 4, "SIMPLE_RADIAL" => 4, "RADIAL" => 5, "OPENCV" => 8, _ => 0 };
			if (needed == 0) throw new InvalidDataException($"cameras.txt uses the camera model {model}. Export the photos undistorted, or with OPENCV cameras.");
			if (n.Length < needed || camera.Width <= 0 || camera.Height <= 0) throw new InvalidDataException("cameras.txt has a camera with too few numbers.");
			var two = model is "PINHOLE" or "OPENCV";
			(camera.FX, camera.FY, camera.CX, camera.CY) = two ? (n[0], n[1], n[2], n[3]) : (n[0], n[0], n[1], n[2]);
			if (model is "SIMPLE_RADIAL" or "RADIAL") camera.K1 = n[3];
			if (model == "RADIAL") camera.K2 = n[4];
			if (model == "OPENCV") (camera.K1, camera.K2, camera.P1, camera.P2) = (n[4], n[5], n[6], n[7]);
			result[parts[0]] = camera;
		}
		return result;
	}

	static List<Pose> Poses(Dictionary<string, Camera> cameras, string text, IReadOnlyDictionary<string, string> photos, ThinnedCloud.Transform transform, double[] origin)
	{
		var result = new List<Pose>();
		var isPose = false;
		foreach (var line in Lines(text, keepEmpty: true))
		{
			//every second line lists image points, and may be empty
			isPose = !isPose;
			if (!isPose) continue;
			var parts = line.Split(' ', 10, StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length == 0) { isPose = false; continue; }
			if (parts.Length < 10) throw new InvalidDataException("images.txt has a line that does not describe an image.");
			if (!photos.TryGetValue(Path.GetFileName(parts[9].Trim()), out var path)) continue;
			if (!cameras.TryGetValue(parts[8], out var camera)) throw new InvalidDataException($"images.txt names camera {parts[8]}, which cameras.txt does not have.");
			var q = new double[7];
			for (int i = 0; i < 7; ++i) q[i] = Number(parts[1 + i], "images.txt");
			var length = Math.Sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
			double w = q[0] / length, x = q[1] / length, y = q[2] / length, z = q[3] / length;
			double[] right = [1 - 2 * (y * y + z * z), 2 * (x * y - w * z), 2 * (x * z + w * y)];
			double[] down = [2 * (x * y + w * z), 1 - 2 * (x * x + z * z), 2 * (y * z - w * x)];
			double[] forward = [2 * (x * z - w * y), 2 * (y * z + w * x), 1 - 2 * (x * x + y * y)];
			var centre = new double[3];
			for (int k = 0; k < 3; ++k) centre[k] = -(right[k] * q[4] + down[k] * q[5] + forward[k] * q[6]);
			var pose = new Pose { Camera = camera, Path = path };
			if (!transform(centre[0], centre[1], centre[2], out var e, out var n, out var h)) continue;
			pose.Centre = [e - origin[0], n - origin[1], h - origin[2]];
			pose.Right = Turned(right);
			pose.Down = Turned(down);
			pose.Forward = Turned(forward);
			result.Add(pose);

			double[] Turned(double[] axis)
			{
				transform(centre[0] + axis[0], centre[1] + axis[1], centre[2] + axis[2], out var te, out var tn, out var th);
				double dx = te - e, dy = tn - n, dz = th - h, size = Math.Sqrt(dx * dx + dy * dy + dz * dz);
				return [dx / size, dy / size, dz / size];
			}
		}
		if (result.Count == 0) throw new InvalidDataException("images.txt names none of the photos of this scan.");
		return result;
	}

	static IEnumerable<string> Lines(string text, bool keepEmpty = false)
	{
		foreach (var line in text.Split('\n'))
		{
			var trimmed = line.Trim();
			if (trimmed.StartsWith('#') || (trimmed.Length == 0 && !keepEmpty)) continue;
			yield return trimmed;
		}
	}

	static double Number(string text, string file) =>
		double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value
			: throw new InvalidDataException($"{file} has '{text}' where a number belongs.");
}
