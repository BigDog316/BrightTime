using BrightTime.Modules.Landscape.Assets;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.Web.Auth;

namespace BrightTime.Web.Composition;

/// <summary>
/// An asset's photo for the county's organisers (D137), approved or still waiting for review. A
/// waiting one is private, never at <c>/media</c>; an approved one is public there too. Never cached
/// here, and anything else, an unknown id included, is a 404.
/// </summary>
public static class AssetPhotoEndpoints
{
    public static string ForReview(Guid photoId) => $"/organiser/asset-photos/{photoId:D}";

    public static IEndpointRouteBuilder MapAssetPhotos(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/organiser/asset-photos/{PhotoId:guid}", ReviewAsync).RequireAuthorization(ConsoleServices.AssetsPolicy);
        return endpoints;
    }

    private static async Task<IResult> ReviewAsync(Guid photoId, HttpContext http)
    {
        if (http.RequestServices.GetService<AssetInventory>() is not { } assets
            || await assets.PhotoForReviewAsync(photoId, http.RequestAborted).ConfigureAwait(false) is not MediaFile file)
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(file.Bytes, file.ContentType);
    }
}
