using System.Text.Json;
using Automaton.Core.Models;
using Microsoft.AspNetCore.Http;

namespace Automaton.Runner.Console.Services;

/// <summary>Serves the API's read-only requests for an app's data volume: <c>/list</c> and <c>/content</c>.</summary>
public sealed class AppFilesTunnelHandler(AppVolumeFiles files, InfrastructureCommandService docker)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal async Task HandleAsync(HttpContext context)
    {
        var token = context.RequestAborted;
        var headers = context.Request.Headers;
        var volume = headers[TunnelHeaders.Volume].ToString();
        var path = context.Request.Query["path"].ToString();
        if (context.Request.Method != HttpMethods.Get
            || !Guid.TryParse(headers[TunnelHeaders.AppId].ToString(), out var appId)
            || !Guid.TryParse(headers[TunnelHeaders.TargetId].ToString(), out var targetId)
            || volume.Length == 0 || !AppVolumeFiles.IsSafeRelativePath(path))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var name = HostContainerComposeDocumentBuilder.VolumeName(new(Guid.Empty, Guid.Empty, appId, targetId), volume);
        var inspected = await docker.ExecuteTypedDockerAsync(
            ["docker", "volume", "inspect", "--format", "{{json .Labels}}", name], TimeSpan.FromSeconds(20), token);
        if (!inspected.Success || !MachineApplicationStorageCleanup.IsOwnedVolume(inspected.Output, appId, name))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (context.Request.Path == "/list")
        {
            var listing = await files.ListAsync(name, path, token);
            if (listing is null) context.Response.StatusCode = StatusCodes.Status404NotFound;
            else await context.Response.WriteAsJsonAsync(listing, Json, token);
        }
        else if (context.Request.Path == "/content")
        {
            long? max = long.TryParse(context.Request.Query["max"], out var limit) && limit > 0 ? limit : null;
            if (!await FileExistsAsync(name, path, token)) { context.Response.StatusCode = StatusCodes.Status404NotFound; return; }
            context.Response.ContentType = "application/octet-stream";
            await files.ReadAsync(name, path, max, context.Response.Body, token);
        }
        else context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private async Task<bool> FileExistsAsync(string volume, string path, CancellationToken token)
    {
        using var probe = new MemoryStream();
        return await files.ReadAsync(volume, path, 0, probe, token);
    }
}
