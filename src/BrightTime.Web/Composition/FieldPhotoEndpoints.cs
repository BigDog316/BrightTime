using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Landscape.Field;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;

namespace BrightTime.Web.Composition;

/// <summary>
/// An observation's photo (D138), for the county's organisers, the assignment's supervisor and the
/// collector who took it: private, never at <c>/media</c>, never cached. Anything else is a 404.
/// </summary>
public static class FieldPhotoEndpoints
{
    public static string For(Guid observationId) => $"/field/observation-photos/{observationId:D}";

    public static IEndpointRouteBuilder MapFieldPhotos(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/field/observation-photos/{ObservationId:guid}", PhotoAsync).RequireAuthorization();
        return endpoints;
    }

    private static async Task<IResult> PhotoAsync(Guid observationId, HttpContext http)
    {
        if (http.RequestServices.GetService<FieldWork>() is not { } field || http.User.GetUserId() is not { } user
            || await field.ObservationPhotoAsync(observationId, new UserId(user), http.User.HasPermission(Permissions.Field.Review), http.RequestAborted).ConfigureAwait(false)
                is not MediaFile file)
        {
            return Results.NotFound();
        }

        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(file.Bytes, file.ContentType);
    }
}
