using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace BrightTime.Hosting.Security;

/// <summary>
/// The response headers both hosts send on everything (D153), whatever the response: never sniff
/// a type, say little in a Referer, and switch off the device features neither host uses. HSTS is
/// the hosts' own (<c>UseHsts</c> outside Development), and so is each one's content security policy.
/// </summary>
public sealed record SecurityHeaderOptions
{
    /// <summary><c>strict-origin-when-cross-origin</c> for the website, whose links to partners carry only its origin; the API sends none.</summary>
    public string ReferrerPolicy { get; init; } = "strict-origin-when-cross-origin";

    /// <summary>
    /// <c>same-origin</c> for the website, so a page it opens can't reach back into it. Null on the
    /// API, which opens nothing.
    /// </summary>
    public string? OpenerPolicy { get; init; }

    /// <summary>A fixed policy for every response (the API's); null when the host writes its own.</summary>
    public string? ContentSecurityPolicy { get; init; }
}

public static class SecurityHeaders
{
    /// <summary>Device features no page of either host asks for. Passkeys keep their default, this site only.</summary>
    public const string PermissionsPolicy = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";

    /// <summary>The API's policy: JSON, files and images, none of which may run, load or be framed.</summary>
    public const string ApiContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, SecurityHeaderOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        return app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                IHeaderDictionary headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = options.ReferrerPolicy;
                headers["Permissions-Policy"] = PermissionsPolicy;
                if (options.OpenerPolicy is { } opener)
                {
                    headers["Cross-Origin-Opener-Policy"] = opener;
                }

                if (options.ContentSecurityPolicy is { } policy)
                {
                    headers.ContentSecurityPolicy = policy;
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
    }
}
