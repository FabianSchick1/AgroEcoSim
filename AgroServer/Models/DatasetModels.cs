using Agro;

namespace AgroServer.Models;

/// <summary>One file in the server's dataset library.</summary>
/// <param name="Kind">What it is: <c>facade</c>, or an environment kind such as <c>buildings</c>.</param>
/// <param name="Size">Bytes of the original file.</param>
/// <param name="Frame">The text of the frame file it came with, if any.</param>
/// <param name="InUse">A stored run was built from it.</param>
public sealed record StoredDataset(string Hash, string Kind, string Name, long Size, DateTime Added, DateTime Used, string? Frame, bool InUse);

/// <summary>How to read a field model. Without a frame the server finds out.</summary>
/// <param name="Where">The buildings and the position the facade belongs to, to compare its size with.</param>
/// <param name="Current">How the client reads it now. When that is what the server finds, nothing is built.</param>
public sealed record FieldModelRequest(FieldModelFrame? Frame = null, FacadeAlignmentRequest? Where = null, FieldModelFrame? Current = null);

/// <param name="Id">Names the parsed model for the hub's Terrain call; null when nothing had to change.</param>
/// <param name="Hash">Names the stored source; null when the store is off.</param>
public sealed record FieldModelResponse(string? Id, string? Hash, FieldModelFrame Frame, bool Certain, string Message);

/// <param name="Drawn">False for a mesh too large for this viewport; it can still be aligned.</param>
/// <param name="Frame">The frame file the library already has for it.</param>
public sealed record MeshUploadResponse(string Hash, string Kind, string Name, long Triangles, bool Drawn, string? Frame);

/// <param name="Buildings">Loaded building layers, the reference.</param>
/// <param name="Terrain">Loaded terrain layers, a further reference for the height.</param>
/// <param name="Extent">The part of the terrain that is loaded.</param>
/// <param name="Frame">The text of a frame file dropped with the mesh.</param>
public sealed record MeshPlacementRequest(string[]? Buildings = null, string[]? Terrain = null, double[]? Extent = null, string? Crs = null, string? Frame = null);
