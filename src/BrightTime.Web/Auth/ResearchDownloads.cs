using BrightTime.Modules.Analytics.Research;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;

namespace BrightTime.Web.Auth;

/// <summary>
/// The console's research download (D146): the Research data page links here, and the extract comes
/// straight back to the person who asked for it, never cached. A page can't answer with a file, so
/// this is an endpoint, with the same checks as the API's; the download is audited by the module.
/// </summary>
public static class ResearchDownloads
{
    public static IEndpointRouteBuilder MapResearchDownloads(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/research/exports/{exportId:guid}/download", DownloadAsync).RequireAuthorization();
        return endpoints;
    }

    private static async Task<IResult> DownloadAsync(Guid exportId, HttpContext http, ResearchExports research)
    {
        if (!http.User.HasPermission(Permissions.Research.Request) || http.User.GetUserId() is not { } user)
        {
            return Results.Forbid();
        }

        Result<ResearchFile> file = await research.DownloadAsync(exportId, new UserId(user), http.RequestAborted).ConfigureAwait(false);
        if (!file.IsSuccess)
        {
            return Results.LocalRedirect($"/research?problem={Uri.EscapeDataString(file.Error.Code)}");
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.File(file.Value.Bytes, "application/zip", file.Value.FileName);
    }
}
