using System.Text.Json.Serialization;
using Agro;

namespace AgroServer.Models;

public sealed record ScanFile(string Name, long Size);

/// <summary>What a scan's record says about it, as the client reads it.</summary>
public static class ScanState
{
    /// <summary>Files can be added; nothing was started yet.</summary>
    public const string Open = "open";
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public sealed record ScanRecord
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public DateTime Created { get; init; }
    public ScanFile[] Files { get; init; } = [];
    /// <summary>One of <see cref="ScanState"/>.</summary>
    public string State { get; init; } = ScanState.Open;
    /// <summary>What is being done, and the finished share of the whole.</summary>
    public string? Stage { get; init; }
    public double Share { get; init; }
    /// <summary>Why it failed.</summary>
    public string? Message { get; init; }
    /// <summary>Time the last reconstruction took.</summary>
    public double Seconds { get; init; }
    public ScanStartRequest? Settings { get; init; }
    /// <summary>Hash of the last finished reconstruction, a dataset with buildings, trees and terrain.</summary>
    public string? Result { get; init; }
    public ReconstructionReport? Report { get; init; }

    [JsonIgnore]
    public bool IsActive => State is ScanState.Waiting or ScanState.Running;
}

/// <param name="Extent">The area to reconstruct: min easting, min northing, max easting, max northing.</param>
/// <param name="Focus">Easting and northing of the point that needs most detail.</param>
/// <param name="Crs">The scan's coordinate system, when its files do not name it.</param>
/// <param name="City">Hashes of loaded city models, to check or find the scan's place and to complete what it does not show.</param>
public sealed record ScanStartRequest(double[]? Extent = null, double[]? Focus = null, string? Crs = null, string[]? City = null);
