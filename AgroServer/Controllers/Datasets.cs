using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Agro;
using AgroServer.Models;
using AgroServer.Services;

namespace AgroServer.Controllers;

/// <summary>
/// Files the user loads: the facade model, the layers around it, and the library that keeps them.
/// </summary>
public static class DatasetController
{
    /// <summary>City reconstructions are far larger than the other files.</summary>
    const long MaxUpload = 1L << 30;
    public const string FacadeKind = "facade";

    /// <summary>JSON inside a query is spelled the way request bodies are; the plain context would skip every camelCase name.</summary>
    static readonly AppJsonSerializerContext QueryJson = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>One mesh at a time: decoding a large one takes gigabytes for a few seconds.</summary>
    static readonly SemaphoreSlim MeshGate = new(1, 1);
    /// <summary>Boxes of the field models seen since the start, so that asking again does not read a hundred megabytes.</summary>
    static readonly ConcurrentDictionary<string, double[]> ModelBoxes = new(StringComparer.OrdinalIgnoreCase);

    [RequiresUnreferencedCode("DatasetController")]
    public static void Map(RouteGroupBuilder api, ITerrainBuffer models, IRunStore store, IEnvironmentBuffer layers)
    {
        api.MapGet("/datasets", () => Results.Ok(store.Library().ToArray()));

        api.MapDelete("/datasets/{hash}", (string hash) => store.Unshelve(hash) ? Results.Ok() : Results.NotFound());

        //--- the facade ---------------------------------------------------------------------------

        //The OBJ is filed here, at the upload, because this is the last moment its source exists. The parse is not
        //reversible and the buffer entry is single-use and five minutes old at most, so a run that wants to be continued or
        //forked later has to capture its model now or never. Content-addressed, so uploading the same facade for the tenth
        //run costs nothing.
        api.MapPost("/terrain", async (HttpContext context, string? name, string? where) =>
        {
            AllowUpload(context);
            using var reader = new StreamReader(context.Request.Body);
            var data = await reader.ReadToEndAsync();
            FieldModelRequest request;
            try { request = new(Where: Parse(where, QueryJson.FacadeAlignmentRequest)); }
            catch (InvalidDataException e) { return Refuse(e); }
            var hash = store.StoreFieldModel(data);
            store.Shelve(hash, FacadeKind, name ?? "facade.obj", Encoding.UTF8.GetByteCount(data));
            return ReadModel(models, layers, data, hash, request);
        });

        //The same model again, read differently or by a tab that knows only its hash.
        api.MapPost("/terrain/{hash}", (string hash, FieldModelRequest request) =>
        {
            if (request.Frame == null && request.Current != null && ModelBoxes.TryGetValue(hash, out var box))
            {
                var reading = FacadeFit.Read(box, Buildings(layers, request.Where), request.Where);
                if (Same(reading.Frame, request.Current)) return Results.Ok(new FieldModelResponse(null, hash, request.Current, reading.Certain, reading.Message));
            }
            return store.TryReadFieldModel(hash, out var data)
                ? ReadModel(models, layers, data, hash, request)
                : Results.Text("The server no longer has this facade model. Load the file again.", statusCode: StatusCodes.Status404NotFound);
        });

        //--- meshes without a place of their own ----------------------------------------------------

        //Uploading and placing are two steps. Placing takes seconds and is repeated when buildings are loaded later; the
        //file is sent once.
        api.MapPost("/environment/mesh", async (HttpContext context, string? name, string? frame) =>
        {
            AllowUpload(context);
            var bytes = await ReadBody(context);
            if (bytes.Length == 0) return Results.Text("The upload is empty.", statusCode: StatusCodes.Status400BadRequest);
            await MeshGate.WaitAsync();
            try
            {
                if (!string.IsNullOrWhiteSpace(frame)) FrameDocument.Read(frame);
                var mesh = layers.AddMesh(bytes, string.IsNullOrWhiteSpace(name) ? "mesh" : name);
                store.Shelve(mesh.Hash, EnvironmentFormats.KindOf(mesh.Category), mesh.Name, bytes.LongLength, frame);
                return Results.Ok(Describe(mesh, store));
            }
            catch (InvalidDataException e) { return Refuse(e); }
            finally { MeshGate.Release(); }
        });

        api.MapPost("/environment/{hash}/place", async (string hash, MeshPlacementRequest request) =>
        {
            await MeshGate.WaitAsync();
            try
            {
                if (layers.Mesh(hash) is not { } mesh)
                    return Results.Text("The server no longer has this mesh. Load the file again.", statusCode: StatusCodes.Status404NotFound);
                var text = string.IsNullOrWhiteSpace(request.Frame) ? store.Shelved(hash)?.Frame : request.Frame;
                var declared = string.IsNullOrWhiteSpace(text) ? null : FrameDocument.Read(text);
                //the frame file belongs to the mesh from now on
                if (!string.IsNullOrWhiteSpace(request.Frame) && store.Shelved(hash) is { } known)
                    store.Shelve(hash, known.Kind, known.Name, known.Size, request.Frame);

                var reference = new AlignmentReference(request.Crs);
                foreach (var building in request.Buildings ?? [])
                    if (layers.TryGet(new EnvironmentLayerKey(building, Crs: request.Crs), out var entry)) reference.Add(entry.Dataset);
                foreach (var terrain in request.Terrain ?? [])
                    if (layers.TryGet(new EnvironmentLayerKey(terrain, request.Extent, null, request.Crs, "terrain"), out var entry)) reference.Add(entry.Dataset);

                var result = LayerRegistration.Align(mesh, declared, reference);
                Console.WriteLine($"Aligned '{mesh.Name}' ({hash[..Math.Min(12, hash.Length)]}): {result.State}. {result.Message}");
                return Results.Ok(result);
            }
            catch (InvalidDataException e) { return Refuse(e); }
            finally { MeshGate.Release(); }
        });

        //The original file, for a renderer that draws it at full resolution. It is placed by the layer's placement; see
        //EnvironmentLayer.sourceToScene in the frontend.
        api.MapGet("/environment/{hash}/source", (HttpContext http, string hash) =>
        {
            if (!store.TryReadEnvironmentSource(hash, out var bytes)) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=86400, immutable";
            return Results.Bytes(bytes, bytes.AsSpan().StartsWith("glTF"u8) ? "model/gltf-binary" : "application/octet-stream", enableRangeProcessing: true);
        });
    }

    /// <summary>Lets one request carry more than the server's general limit.</summary>
    public static void AllowUpload(HttpContext context)
    {
        var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = MaxUpload;
    }

    public static async Task<byte[]> ReadBody(HttpContext context)
    {
        var expected = context.Request.ContentLength ?? 0;
        using var buffer = new MemoryStream(expected is > 0 and <= MaxUpload ? (int)expected : 0);
        await context.Request.Body.CopyToAsync(buffer);
        return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
    }

    /// <summary>The layer a query describes.</summary>
    /// <exception cref="InvalidDataException">One of its parts cannot be read.</exception>
    public static EnvironmentLayerKey LayerOf(string? hash, string? extent, string? ground, string? crs, string? kind, string? placement, string? cutout)
    {
        var place = Parse(placement, QueryJson.LayerPlacement);
        var cut = Parse(cutout, QueryJson.LayerCutout);
        place?.Validate();
        cut?.Validate();
        return new(hash, EnvironmentFormats.ParseExtent(extent), SplitHashes(ground), crs, kind, place, cut);
    }

    public static string[]? SplitHashes(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static T? Parse<T>(string? json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize(json, type); }
        catch (JsonException e) { throw new InvalidDataException($"The {typeof(T).Name} in the request cannot be read: {e.Message}"); }
    }

    static IResult Refuse(InvalidDataException e) => Results.Text(e.Message, statusCode: StatusCodes.Status400BadRequest);

    static MeshUploadResponse Describe(MeshSource mesh, IRunStore store) =>
        new(mesh.Hash, EnvironmentFormats.KindOf(mesh.Category), mesh.Name, mesh.TriangleCount, mesh.CanBeDrawn, store.Shelved(mesh.Hash)?.Frame);

    static List<EnvironmentDataset> Buildings(IEnvironmentBuffer layers, FacadeAlignmentRequest? where)
    {
        var result = new List<EnvironmentDataset>();
        foreach (var hash in where?.Hashes ?? [])
            if (layers.TryGet(new EnvironmentLayerKey(hash, Crs: where?.Crs), out var entry)) result.Add(entry.Dataset);
        return result;
    }

    static bool Same(FieldModelFrame a, FieldModelFrame b) => a.Unit == b.Unit && a.Up == b.Up;

    static IResult ReadModel(ITerrainBuffer models, IEnvironmentBuffer layers, string data, string? hash, FieldModelRequest request)
    {
        try
        {
            FieldModelReading reading;
            if (request.Frame is { } frame)
            {
                frame.Validate();
                reading = new(frame, true, "");
            }
            else
            {
                var box = FacadeFit.BoxOf(data);
                if (hash != null) ModelBoxes[hash] = box;
                reading = FacadeFit.Read(box, Buildings(layers, request.Where), request.Where);
                if (request.Current != null)
                {
                    if (Same(reading.Frame, request.Current))
                        return Results.Ok(new FieldModelResponse(null, hash, request.Current, reading.Certain, reading.Message));
                    reading = reading with { Frame = reading.Frame with { Fit = request.Current.Fit } };
                }
            }
            return Results.Ok(new FieldModelResponse(models.Add(data, reading.Frame, hash), hash, reading.Frame, reading.Certain, reading.Message));
        }
        catch (InvalidDataException e) { return Refuse(e); }
    }
}
