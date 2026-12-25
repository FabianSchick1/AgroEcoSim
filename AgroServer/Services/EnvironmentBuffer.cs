using System.Security.Cryptography;
using Agro;
using AgentsSystem;

namespace AgroServer.Services;

/// <summary>A parsed environment dataset and the layer blob the viewport reads.</summary>
public sealed record EnvironmentEntry(EnvironmentDataset Dataset, byte[] Blob)
{
    /// <summary>Rough resident size, for the cache bound.</summary>
    public long Bytes => Blob.LongLength + Dataset.Positions.LongLength * sizeof(double) + Dataset.Indices.LongLength * sizeof(int);
}

/// <summary>A request names an environment dataset the server no longer has.</summary>
public sealed class EnvironmentUnavailableException(string message) : Exception(message);

public sealed record EnvironmentLayerKey(string? Hash, double[]? Extent = null, string[]? Ground = null, string? Crs = null, string? Kind = null,
    LayerPlacement? Placement = null, LayerCutout? Cutout = null)
{
    public static EnvironmentLayerKey Of(EnvironmentLayerRequest layer, string? crs) =>
        new(layer.Hash, layer.Extent, layer.Ground, crs, layer.Kind, layer.Placement, layer.Cutout);
}

public interface IEnvironmentBuffer
{
    /// <summary>
    /// Parses an uploaded dataset, files its source and remembers the result.
    /// </summary>
    /// <exception cref="InvalidDataException">The file cannot be read as what it claims to be;
    /// the message is meant for the person who uploaded it.</exception>
    EnvironmentEntry Add(byte[] source, string kind, string name, EnvironmentLayerKey layer);

    /// <summary>
    /// Reads an uploaded mesh, which cannot become a layer before it is aligned, and files its source.
    /// </summary>
    /// <exception cref="InvalidDataException">It is not a mesh, or not one that can be read.</exception>
    MeshSource AddMesh(byte[] source, string name);

    /// <summary>The mesh behind a hash, or null when there is none.</summary>
    MeshSource? Mesh(string hash);

    /// <summary>The dataset behind a hash: remembered, or rebuilt from its stored source.</summary>
    bool TryGet(EnvironmentLayerKey layer, out EnvironmentEntry entry);

    bool TryGet(string? hash, out EnvironmentEntry entry) => TryGet(new EnvironmentLayerKey(hash), out entry);

    /// <summary>Whether <see cref="TryGet"/> would succeed, without parsing anything.</summary>
    bool Has(string? hash);

    EnvironmentReport? Report(EnvironmentLayerKey layer, string[]? check);

    /// <summary>
    /// The datasets a request's simulated layers need, in no particular order.
    /// </summary>
    /// <exception cref="EnvironmentUnavailableException">A simulated layer names a dataset that
    /// is neither remembered nor stored.</exception>
    IReadOnlyList<EnvironmentDataset>? Resolve(SimulationRequest? request);
}

/// <summary>
/// The server's memory of uploaded environment datasets, keyed by content hash.
/// </summary>
/// <remarks>
/// <para>
/// Deliberately NOT per connection, unlike the field model's <c>ClientTerrains</c>. A dataset is
/// named by the hash of its bytes, the request carries that hash, and so nothing about a run
/// depends on which socket uploaded the file or whether that socket has reconnected since. That
/// is what makes a stored request sufficient to rebuild its run.
/// </para>
/// <para>
/// Two levels. This cache holds the parsed form, bounded by bytes and evicted least recently used
/// first; the run store holds the source, under the field models' retention rules. A miss here
/// re-parses from there - a fifth of a second for a 16 MB city tile - so the bound only has to
/// keep a long-lived server from growing, not to be generous.
/// </para>
/// </remarks>
public sealed class EnvironmentBuffer(IRunStore store) : IEnvironmentBuffer
{
    readonly IRunStore Store = store;
    readonly Dictionary<string, (object Value, long Bytes, long Used)> Entries = new(StringComparer.OrdinalIgnoreCase);
    long Clock;
    long Bytes;

    /// <summary>Upper bound on what the parsed datasets may occupy together.</summary>
    public long CacheBytes { get; set; } = 512L * 1024 * 1024;

    public EnvironmentEntry Add(byte[] source, string kind, string name, EnvironmentLayerKey layer)
    {
        var hash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        IEnvironmentSource parsed;
        if (Recall("source:" + hash) is IEnvironmentSource known)
        {
            //parsed again only for its message, when the file was dropped on the wrong section
            if (EnvironmentFormats.CategoryOfKind(kind) is { } expected && !known.Holds(expected))
                EnvironmentFormats.Parse(source, hash, name, kind);
            parsed = known;
        }
        else
        {
            parsed = EnvironmentFormats.Parse(source, hash, name, kind);
            Log(parsed);
        }
        //Filed again even when known: the stored copy may have been collected since, and
        //touching it is what restarts its grace period.
        Store.StoreEnvironmentSource(hash, source);
        Remember("source:" + hash, parsed, parsed.Bytes);
        return Derive(layer with { Hash = hash, Kind = layer.Kind ?? kind }, parsed);
    }

    public MeshSource AddMesh(byte[] source, string name)
    {
        var hash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        if (Recall("source:" + hash) is not MeshSource mesh)
        {
            mesh = EnvironmentFormats.Parse(source, hash, name, EnvironmentFormats.KindOf(ObstacleCategory.Reconstruction)) as MeshSource
                ?? throw new InvalidDataException("This file is not a triangle mesh (GLB, glTF, OBJ, PLY, STL).");
            Log(mesh);
            Remember("source:" + hash, mesh, mesh.Bytes);
        }
        Store.StoreEnvironmentSource(hash, source);
        return mesh;
    }

    public MeshSource? Mesh(string hash) => Source(hash) as MeshSource;

    public bool Has(string? hash)
    {
        if (string.IsNullOrEmpty(hash)) return false;
        lock (Entries)
            if (Entries.ContainsKey("source:" + hash)) return true;
        return Store.HasEnvironmentSource(hash);
    }

    public bool TryGet(EnvironmentLayerKey layer, out EnvironmentEntry entry)
    {
        entry = null!;
        var source = Source(layer.Hash);
        if (source == null) return false;
        try { entry = Derive(layer, source); }
        catch (EnvironmentUnavailableException) { return false; }
        catch (InvalidDataException e)
        {
            Console.Error.WriteLine($"EnvironmentBuffer: dataset {layer.Hash} cannot be built for this layer: {e.Message}");
            return false;
        }
        return true;
    }

    public EnvironmentReport? Report(EnvironmentLayerKey layer, string[]? check)
    {
        if (!TryGet(layer, out var entry)) return null;
        var dataset = entry.Dataset;
        var report = dataset.Report is { } r
            ? new EnvironmentReport
            {
                Objects = r.Objects, Triangles = r.Triangles, OnTerrain = r.OnTerrain, OnBuildings = r.OnBuildings,
                OnNothing = r.OnNothing, UnknownSize = r.UnknownSize, Drawn = r.Drawn, Reconstruction = r.Reconstruction,
            }
            : new EnvironmentReport { Objects = dataset.Objects.Length, Triangles = dataset.TriangleCount };
        if (dataset.Category == ObstacleCategory.Terrain && check?.Length > 0)
        {
            var ground = new GroundModel();
            ground.Add(dataset);
            var buildings = new List<EnvironmentDataset>();
            foreach (var hash in check)
                if (TryGet(new EnvironmentLayerKey(hash, Crs: layer.Crs), out var building)) buildings.Add(building.Dataset);
            ground.CompareWithPlinths(buildings, report);
        }
        return report;
    }

    public IReadOnlyList<EnvironmentDataset>? Resolve(SimulationRequest? request)
    {
        var layers = request?.Environment;
        if (layers == null || layers.Length == 0) return null;
        var crs = request!.GeoReference?.Crs;
        var result = new List<EnvironmentDataset>(layers.Length);
        foreach (var layer in layers)
        {
            //A layer that is only drawn takes no part in the world and needs nothing here.
            if (layer.Simulate == false) continue;
            var source = Source(layer.Hash) ?? throw new EnvironmentUnavailableException(
                $"The environment dataset '{layer.Name ?? layer.Kind ?? "unnamed"}' is no longer available on the server. " +
                "Load the file again in the Environment tab, then start the run.");
            EnvironmentEntry entry;
            try { entry = Derive(EnvironmentLayerKey.Of(layer, crs), source); }
            catch (InvalidDataException e) { throw new EnvironmentUnavailableException($"The environment layer '{layer.Name}' cannot be built: {e.Message}"); }
            if (entry.Dataset.Report is { Drawn: false })
                throw new EnvironmentUnavailableException($"'{layer.Name ?? entry.Dataset.Name}' has too many triangles to be simulated. Switch it off for the simulation, then start the run.");
            if (!result.Contains(entry.Dataset)) result.Add(entry.Dataset);
        }
        return result;
    }

    IEnvironmentSource? Source(string? hash)
    {
        if (string.IsNullOrEmpty(hash)) return null;
        if (Recall("source:" + hash) is IEnvironmentSource known) return known;
        if (!Store.TryReadEnvironmentSource(hash, out var bytes)) return null;
        IEnvironmentSource parsed;
        try
        {
            parsed = EnvironmentFormats.Parse(bytes, hash.ToLowerInvariant(), Store.Shelved(hash)?.Name ?? hash[..Math.Min(12, hash.Length)], null);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"EnvironmentBuffer: stored dataset {hash} no longer parses: {e.Message}");
            return null;
        }
        Remember("source:" + hash, parsed, parsed.Bytes);
        return parsed;
    }

    EnvironmentEntry Derive(EnvironmentLayerKey layer, IEnvironmentSource source)
    {
        var extent = source.UsesExtent ? layer.Extent : null;
        var ground = source.UsesGround ? layer.Ground ?? [] : [];
        var crs = layer.Crs;
        var placement = source.UsesPlacement ? layer.Placement : null;
        var category = source.UsesKind ? EnvironmentFormats.CategoryOfKind(layer.Kind) ?? source.Category : source.Category;
        var key = $"layer:{source.Hash}|{EnvironmentFormats.KeyOf(extent)}|{string.Join(",", ground)}|{crs}|{category}|{EnvironmentDataset.VariantOf(placement, layer.Cutout)}";
        if (Recall(key) is EnvironmentEntry known) return known;

        GroundModel? model = null;
        if (ground.Length > 0)
        {
            model = new GroundModel();
            foreach (var entry in ground)
            {
                var (hash, kind) = EnvironmentLayerRequest.SplitGround(entry);
                var groundSource = Source(hash) ?? throw new EnvironmentUnavailableException(
                    $"The ground ({hash[..Math.Min(12, hash.Length)]}) that '{source.Name}' stands on is no longer available on the server. Load it again.");
                if (groundSource.UsesGround) continue;
                model.Add(Derive(new EnvironmentLayerKey(hash, layer.Extent, null, layer.Crs, kind), groundSource).Dataset);
            }
        }

        var dataset = EnvironmentFormats.BuildLayer(source, new EnvironmentBuildOptions
        {
            Extent = extent, Ground = model, Crs = crs, Category = category, Placement = placement, Cutout = layer.Cutout,
        });
        var result = new EnvironmentEntry(dataset, EnvironmentLayerSerializer.Serialize(dataset));
        Remember(key, result, result.Bytes);
        return result;
    }

    static void Log(IEnvironmentSource source) =>
        Console.WriteLine($"EnvironmentBuffer: parsed '{source.Name}' ({source.Hash[..12]}) as {EnvironmentFormats.KindOf(source.Category)}.");

    object? Recall(string key)
    {
        lock (Entries)
        {
            if (!Entries.TryGetValue(key, out var known)) return null;
            Entries[key] = (known.Value, known.Bytes, ++Clock);
            return known.Value;
        }
    }

    void Remember(string key, object value, long bytes)
    {
        lock (Entries)
        {
            if (Entries.TryGetValue(key, out var old)) Bytes -= old.Bytes;
            Entries[key] = (value, bytes, ++Clock);
            Bytes += bytes;
            //Least recently used first, and never the one just added: a single dataset over the
            //bound is still served, it is simply alone.
            while (Bytes > CacheBytes && Entries.Count > 1)
            {
                string? oldest = null;
                var oldestUse = long.MaxValue;
                foreach (var (name, entry) in Entries)
                    if (entry.Used < oldestUse && !string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                    {
                        oldest = name;
                        oldestUse = entry.Used;
                    }
                if (oldest == null) break;
                Bytes -= Entries[oldest].Bytes;
                Entries.Remove(oldest);
            }
        }
    }
}
