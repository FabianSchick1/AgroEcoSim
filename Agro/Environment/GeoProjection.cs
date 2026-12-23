using System;
using System.Globalization;

namespace Agro;

/// <summary>
/// The projected coordinate systems an imported environment dataset may be in, and their
/// conversion to WGS84.
/// </summary>
/// <remarks>
/// <para>
/// Only what the site needs: latitude and longitude of the scene origin, so the sun stands where
/// it stands over the imported buildings. The geometry itself never goes through this - it stays
/// in the projected, metric system and is only translated (see <see cref="GeoReferenceRequest"/>).
/// </para>
/// <para>
/// Every system here is a transverse Mercator projection, so one inverse covers them all:
/// Krueger's series in the third flattening (Karney 2011, eq. 35-36), exact to well under a
/// millimetre inside a zone. The Austrian systems are on the MGI datum (Bessel 1841) and are
/// shifted to WGS84 with the seven-parameter transformation EPSG:1618, which is good to about a
/// metre and a half - four orders of magnitude finer than the sun cares about.
/// </para>
/// </remarks>
public static class GeoProjection
{
	readonly record struct Ellipsoid(double A, double InverseFlattening);

	/// <summary>Position-vector Helmert parameters to WGS84: metres, arc seconds, parts per million.</summary>
	readonly record struct DatumShift(double Tx, double Ty, double Tz, double Rx, double Ry, double Rz, double Ppm);

	readonly record struct TransverseMercator(Ellipsoid Ellipsoid, double CentralMeridianDeg, double Scale,
		double FalseEasting, double FalseNorthing, DatumShift? ToWgs84, string Name);

	static readonly Ellipsoid Bessel1841 = new(6377397.155, 299.1528128);
	static readonly Ellipsoid Grs80 = new(6378137.0, 298.257222101);
	static readonly Ellipsoid Wgs84 = new(6378137.0, 298.257223563);

	//EPSG:1618, MGI to WGS 84 (3). The sign convention is the position vector one, which is what
	//the "towgs84" lists quoted for these systems use.
	static readonly DatumShift MgiToWgs84 = new(577.326, 90.129, 463.919, 5.137, 1.474, 5.297, 2.4232);

	static bool TryGet(int epsg, out TransverseMercator projection)
	{
		projection = epsg switch
		{
			//MGI / Austria GK West, Central, East: no false easting, northing reduced by 5000 km.
			31254 => new(Bessel1841, 10.0 + 20.0 / 60.0, 1.0, 0.0, -5_000_000.0, MgiToWgs84, "MGI / Austria GK West"),
			31255 => new(Bessel1841, 13.0 + 20.0 / 60.0, 1.0, 0.0, -5_000_000.0, MgiToWgs84, "MGI / Austria GK Central"),
			31256 => new(Bessel1841, 16.0 + 20.0 / 60.0, 1.0, 0.0, -5_000_000.0, MgiToWgs84, "MGI / Austria GK East"),
			//The same three with the false eastings of the M28 / M31 / M34 map sheets.
			31257 => new(Bessel1841, 10.0 + 20.0 / 60.0, 1.0, 150_000.0, -5_000_000.0, MgiToWgs84, "MGI / Austria GK M28"),
			31258 => new(Bessel1841, 13.0 + 20.0 / 60.0, 1.0, 450_000.0, -5_000_000.0, MgiToWgs84, "MGI / Austria GK M31"),
			31259 => new(Bessel1841, 16.0 + 20.0 / 60.0, 1.0, 750_000.0, -5_000_000.0, MgiToWgs84, "MGI / Austria GK M34"),
			//ETRS89 and WGS84 UTM zones 32 and 33 north; ETRS89 is WGS84 for this purpose.
			25832 => new(Grs80, 9.0, 0.9996, 500_000.0, 0.0, null, "ETRS89 / UTM zone 32N"),
			25833 => new(Grs80, 15.0, 0.9996, 500_000.0, 0.0, null, "ETRS89 / UTM zone 33N"),
			32632 => new(Wgs84, 9.0, 0.9996, 500_000.0, 0.0, null, "WGS 84 / UTM zone 32N"),
			32633 => new(Wgs84, 15.0, 0.9996, 500_000.0, 0.0, null, "WGS 84 / UTM zone 33N"),
			_ => default,
		};
		return projection.Name != null;
	}

	/// <summary>Whether <see cref="TryToWgs84"/> can convert coordinates of this system.</summary>
	public static bool IsKnown(int epsg) => TryGet(epsg, out _);

	/// <summary>Display name of a known system, or null.</summary>
	public static string? NameOf(int epsg) => TryGet(epsg, out var projection) ? projection.Name : null;

	/// <summary>
	/// Reads the EPSG code out of a GML <c>srsName</c>.
	/// </summary>
	/// <remarks>
	/// The spellings in the wild include <c>EPSG:31256</c>, <c>urn:ogc:def:crs:EPSG::31256</c>,
	/// <c>urn:ogc:def:crs,crs:EPSG::31256</c> (Vienna's, with a comma) and
	/// <c>http://www.opengis.net/def/crs/EPSG/0/31256</c>. What they share is the token EPSG followed
	/// by separators, sometimes a version, and then the code. A compound system names the
	/// horizontal one first, which is the one wanted.
	/// </remarks>
	public static bool TryParseEpsg(string? srsName, out int epsg)
	{
		epsg = 0;
		if (string.IsNullOrEmpty(srsName)) return false;
		var at = srsName.IndexOf("EPSG", StringComparison.OrdinalIgnoreCase);
		if (at < 0) return false;
		//Up to the first comma, which is where a compound system starts naming its vertical part.
		var end = srsName.IndexOf(',', at);
		if (end < 0) end = srsName.Length;
		//The code is the LAST run of digits in that stretch: a version may precede it.
		var best = -1;
		for (int i = at + 4; i < end;)
		{
			if (!char.IsDigit(srsName[i])) { ++i; continue; }
			var start = i;
			while (i < end && char.IsDigit(srsName[i])) ++i;
			if (i - start <= 9)
				best = int.Parse(srsName.AsSpan(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture);
		}
		if (best <= 0) return false;
		epsg = best;
		return true;
	}

	/// <summary>
	/// Finds a system by its display name, whatever separators and year spelling it is written with
	/// (<c>MGI_Austria_GK_East</c>, <c>ETRS_1989_UTM_Zone_33N</c>).
	/// </summary>
	public static bool TryParseName(string? name, out int epsg)
	{
		epsg = 0;
		if (string.IsNullOrWhiteSpace(name)) return false;
		var wanted = Plain(name);
		foreach (var code in KnownCodes)
			if (Plain(NameOf(code)!) == wanted) { epsg = code; return true; }
		return false;

		static string Plain(string text) =>
			string.Concat(Array.FindAll(text.ToLowerInvariant().ToCharArray(), char.IsLetterOrDigit)).Replace("1989", "89").Replace("1984", "84");
	}

	static readonly int[] KnownCodes = [31254, 31255, 31256, 31257, 31258, 31259, 25832, 25833, 32632, 32633];

	/// <summary>
	/// Converts a position between two known systems. The height is only the point's place on the
	/// ellipsoid here and is not converted: height systems differ by an offset no formula knows.
	/// </summary>
	/// <remarks>Between two datums this is as good as the datum shift, about a metre and a half;
	/// between two systems on the same datum it is exact.</remarks>
	public static bool TryConvert(int from, int to, double easting, double northing, double height, out double e, out double n)
	{
		(e, n) = (easting, northing);
		if (from == to) return true;
		return TryToWgs84(from, easting, northing, height, out var lat, out var lon) && TryFromWgs84(to, lat, lon, height, out e, out n);
	}

	/// <summary>Whether two names stand for different systems that <see cref="TryConvert"/> can convert between.</summary>
	public static bool Differ(string? from, string? to, out int fromEpsg, out int toEpsg)
	{
		toEpsg = 0;
		return TryParseEpsg(from, out fromEpsg) & TryParseEpsg(to, out toEpsg) && fromEpsg != toEpsg && IsKnown(fromEpsg) && IsKnown(toEpsg);
	}

	/// <summary>
	/// Converts projected easting and northing to WGS84 latitude and longitude in degrees.
	/// Returns false for a system that is not in the table.
	/// </summary>
	public static bool TryToWgs84(int epsg, double easting, double northing, double height,
		out double latitudeDeg, out double longitudeDeg)
	{
		latitudeDeg = double.NaN;
		longitudeDeg = double.NaN;
		if (!TryGet(epsg, out var p)) return false;

		InverseTransverseMercator(p, easting, northing, out var lat, out var lon);
		if (p.ToWgs84 is DatumShift shift)
		{
			ToGeocentric(p.Ellipsoid, lat, lon, height, out var x, out var y, out var z);
			Apply(shift, ref x, ref y, ref z);
			ToGeodetic(Wgs84, x, y, z, out lat, out lon);
		}

		latitudeDeg = lat * 180.0 / Math.PI;
		longitudeDeg = lon * 180.0 / Math.PI;
		return double.IsFinite(latitudeDeg) && double.IsFinite(longitudeDeg);
	}

	public static bool TryFromWgs84(int epsg, double latitudeDeg, double longitudeDeg, double height,
		out double easting, out double northing)
	{
		easting = double.NaN;
		northing = double.NaN;
		if (!TryGet(epsg, out var p)) return false;

		var lat = latitudeDeg * Math.PI / 180.0;
		var lon = longitudeDeg * Math.PI / 180.0;
		if (p.ToWgs84 is DatumShift shift)
		{
			ToGeocentric(Wgs84, lat, lon, height, out var tx, out var ty, out var tz);
			double x = tx, y = ty, z = tz;
			for (int i = 0; i < 6; ++i)
			{
				double ax = x, ay = y, az = z;
				Apply(shift, ref ax, ref ay, ref az);
				x += tx - ax; y += ty - ay; z += tz - az;
			}
			ToGeodetic(p.Ellipsoid, x, y, z, out lat, out lon);
		}

		ForwardTransverseMercator(p, lat, lon, out easting, out northing);
		return double.IsFinite(easting) && double.IsFinite(northing);
	}

	static void ForwardTransverseMercator(in TransverseMercator p, double latitude, double longitude,
		out double easting, out double northing)
	{
		var f = 1.0 / p.Ellipsoid.InverseFlattening;
		var n = f / (2.0 - f);
		var n2 = n * n;
		var n3 = n2 * n;
		var a = p.Ellipsoid.A / (1.0 + n) * (1.0 + n2 / 4.0 + n2 * n2 / 64.0);
		var e = Math.Sqrt(f * (2.0 - f));

		var sin = Math.Sin(latitude);
		var t = Math.Sinh(Math.Atanh(sin) - e * Math.Atanh(e * sin));
		var dl = longitude - p.CentralMeridianDeg * Math.PI / 180.0;
		var xi0 = Math.Atan2(t, Math.Cos(dl));
		var eta0 = Math.Atanh(Math.Sin(dl) / Math.Sqrt(1.0 + t * t));

		var a1 = n / 2.0 - 2.0 * n2 / 3.0 + 5.0 * n3 / 16.0;
		var a2 = 13.0 * n2 / 48.0 - 3.0 * n3 / 5.0;
		var a3 = 61.0 * n3 / 240.0;

		var xi = xi0 + a1 * Math.Sin(2 * xi0) * Math.Cosh(2 * eta0)
		             + a2 * Math.Sin(4 * xi0) * Math.Cosh(4 * eta0)
		             + a3 * Math.Sin(6 * xi0) * Math.Cosh(6 * eta0);
		var eta = eta0 + a1 * Math.Cos(2 * xi0) * Math.Sinh(2 * eta0)
		               + a2 * Math.Cos(4 * xi0) * Math.Sinh(4 * eta0)
		               + a3 * Math.Cos(6 * xi0) * Math.Sinh(6 * eta0);

		easting = p.FalseEasting + p.Scale * a * eta;
		northing = p.FalseNorthing + p.Scale * a * xi;
	}

	public static double GridConvergenceDeg(int epsg, double easting, double northing)
	{
		if (!TryGet(epsg, out var p)) return 0.0;
		InverseTransverseMercator(p, easting, northing, out var lat, out var lon);
		var dl = lon - p.CentralMeridianDeg * Math.PI / 180.0;
		return Math.Atan(Math.Tan(dl) * Math.Sin(lat)) * 180.0 / Math.PI;
	}

	static void InverseTransverseMercator(in TransverseMercator p, double easting, double northing,
		out double latitude, out double longitude)
	{
		var f = 1.0 / p.Ellipsoid.InverseFlattening;
		var n = f / (2.0 - f);
		var n2 = n * n;
		var n3 = n2 * n;
		//Rectifying radius: the meridian quadrant over a quarter turn.
		var a = p.Ellipsoid.A / (1.0 + n) * (1.0 + n2 / 4.0 + n2 * n2 / 64.0);

		var xi = (northing - p.FalseNorthing) / (p.Scale * a);
		var eta = (easting - p.FalseEasting) / (p.Scale * a);

		var b1 = n / 2.0 - 2.0 * n2 / 3.0 + 37.0 * n3 / 96.0;
		var b2 = n2 / 48.0 + n3 / 15.0;
		var b3 = 17.0 * n3 / 480.0;

		var xi0 = xi - b1 * Math.Sin(2 * xi) * Math.Cosh(2 * eta)
		             - b2 * Math.Sin(4 * xi) * Math.Cosh(4 * eta)
		             - b3 * Math.Sin(6 * xi) * Math.Cosh(6 * eta);
		var eta0 = eta - b1 * Math.Cos(2 * xi) * Math.Sinh(2 * eta)
		               - b2 * Math.Cos(4 * xi) * Math.Sinh(4 * eta)
		               - b3 * Math.Cos(6 * xi) * Math.Sinh(6 * eta);

		//Conformal latitude, then back to the geodetic one.
		var chi = Math.Asin(Math.Sin(xi0) / Math.Cosh(eta0));
		var d1 = 2.0 * n - 2.0 * n2 / 3.0 - 2.0 * n3;
		var d2 = 7.0 * n2 / 3.0 - 8.0 * n3 / 5.0;
		var d3 = 56.0 * n3 / 15.0;

		latitude = chi + d1 * Math.Sin(2 * chi) + d2 * Math.Sin(4 * chi) + d3 * Math.Sin(6 * chi);
		longitude = p.CentralMeridianDeg * Math.PI / 180.0 + Math.Atan2(Math.Sinh(eta0), Math.Cos(xi0));
	}

	static void ToGeocentric(in Ellipsoid e, double lat, double lon, double h, out double x, out double y, out double z)
	{
		var f = 1.0 / e.InverseFlattening;
		var e2 = f * (2.0 - f);
		var sin = Math.Sin(lat);
		var cos = Math.Cos(lat);
		var nu = e.A / Math.Sqrt(1.0 - e2 * sin * sin);
		x = (nu + h) * cos * Math.Cos(lon);
		y = (nu + h) * cos * Math.Sin(lon);
		z = (nu * (1.0 - e2) + h) * sin;
	}

	static void ToGeodetic(in Ellipsoid e, double x, double y, double z, out double lat, out double lon)
	{
		var f = 1.0 / e.InverseFlattening;
		var e2 = f * (2.0 - f);
		lon = Math.Atan2(y, x);
		var p = Math.Sqrt(x * x + y * y);
		//Fixed-point iteration on the latitude; converges to double precision in a handful of
		//steps anywhere away from the poles, which no supported system reaches.
		lat = Math.Atan2(z, p * (1.0 - e2));
		for (int i = 0; i < 8; ++i)
		{
			var sin = Math.Sin(lat);
			var nu = e.A / Math.Sqrt(1.0 - e2 * sin * sin);
			var next = Math.Atan2(z + e2 * nu * sin, p);
			if (Math.Abs(next - lat) < 1e-14) { lat = next; break; }
			lat = next;
		}
	}

	static void Apply(in DatumShift s, ref double x, ref double y, ref double z)
	{
		const double ArcSecond = Math.PI / (180.0 * 3600.0);
		var rx = s.Rx * ArcSecond;
		var ry = s.Ry * ArcSecond;
		var rz = s.Rz * ArcSecond;
		var m = 1.0 + s.Ppm * 1e-6;
		var x1 = s.Tx + m * (x - rz * y + ry * z);
		var y1 = s.Ty + m * (rz * x + y - rx * z);
		var z1 = s.Tz + m * (-ry * x + rx * y + z);
		x = x1; y = y1; z = z1;
	}
}
