using Microsoft.Net.Http.Headers;

namespace BrightTime.Web.Composition;

/// <summary>
/// Who may put the website's pages in a frame (D150). A widget's page (<see cref="Path"/>) sets
/// its own <c>frame-ancestors</c>: this site and the widget's listed sites. Every other page may be
/// framed only by this site, so nobody can dress the county's pages up in theirs.
/// </summary>
public static class EmbedFraming
{
    public static readonly PathString Path = "/embed";

    public const string SelfOnly = "frame-ancestors 'self'";

    /// <summary>The policy for a widget's page: this site and its listed sites (already normalised origins).</summary>
    public static string For(IEnumerable<string> origins) => "frame-ancestors 'self' " + string.Join(' ', origins);

    public static IApplicationBuilder UseEmbedFraming(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                IHeaderDictionary headers = context.Response.Headers;
                if (context.Request.Path.StartsWithSegments(Path, StringComparison.OrdinalIgnoreCase))
                {
                    // frame-ancestors is the rule here; an antiforgery SAMEORIGIN would refuse the partner's page.
                    headers.Remove(HeaderNames.XFrameOptions);
                    if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
                    {
                        headers.ContentSecurityPolicy = SelfOnly;
                    }
                }
                else if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
                {
                    headers.ContentSecurityPolicy = SelfOnly;
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
}
