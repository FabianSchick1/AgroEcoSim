using System.Diagnostics.CodeAnalysis;
using Agro;
using AgroServer.Models;
using AgroServer.Services;
using Microsoft.AspNetCore.Http.Features;

namespace AgroServer.Controllers;

/// <summary>
/// Scans: their upload, file by file, and their reconstruction.
/// </summary>
public static class ReconstructionController
{
    [RequiresUnreferencedCode("ReconstructionController")]
    public static void Map(RouteGroupBuilder api, ScanStore scans, ReconstructionRunner runner)
    {
        api.MapGet("/scans", () => Results.Ok(scans.List()));

        api.MapGet("/scans/{id}", (string id) => scans.Get(id) is { } scan ? Results.Ok(scan) : Results.NotFound());

        api.MapPost("/scans", (string? name) => Answer(() => scans.Create(name)));

        api.MapPut("/scans/{id}/files", async (HttpContext context, string id, string name) =>
        {
            //the store's budget is the limit here
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
            try { return Results.Ok(await scans.Receive(id, name, context.Request.Body, context.Request.ContentLength, context.RequestAborted)); }
            catch (ScanException e) { return Refuse(e); }
            catch (BadHttpRequestException e) { return Results.Text(e.Message, statusCode: e.StatusCode); }
            //the client gave up; nobody reads the answer
            catch (OperationCanceledException) { return Results.StatusCode(StatusCodes.Status499ClientClosedRequest); }
        });

        api.MapPost("/scans/{id}/start", (string id, ScanStartRequest request) => Answer(() => runner.Start(id, request)));

        api.MapPost("/scans/{id}/cancel", (string id) => runner.Cancel(id) ? Results.Ok() : Results.Text("This scan is not being reconstructed.", statusCode: StatusCodes.Status409Conflict));

        api.MapDelete("/scans/{id}", (string id) => Answer(() => { scans.Delete(id); return null; }));
    }

    static IResult Answer(Func<ScanRecord?> action)
    {
        try { return action() is { } scan ? Results.Ok(scan) : Results.Ok(); }
        catch (ScanException e) { return Refuse(e); }
        catch (InvalidDataException e) { return Results.Text(e.Message, statusCode: StatusCodes.Status400BadRequest); }
    }

    static IResult Refuse(ScanException e) => Results.Text(e.Message, statusCode: e.Status);
}
