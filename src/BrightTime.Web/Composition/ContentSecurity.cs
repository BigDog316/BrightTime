using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BrightTime.Web.Auth;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace BrightTime.Web.Composition;

/// <summary>
/// The website's content security policy (D153), enforced. A page runs and styles only what this
/// site serves, plus what carries the request's nonce: Blazor's import map and a widget's accent.
/// It posts forms only here and to the configured external sign-in providers, and it may be framed
/// only by this site, except a widget's page (<see cref="EmbedPath"/>, D150), which its listed sites
/// may frame too. Other responses (files, feeds) carry only who may frame them, unless they set a
/// policy of their own (pictures: <c>default-src 'none'; sandbox</c>).
/// </summary>
public static partial class ContentSecurity
{
    /// <summary>A widget's pages, which partners' sites frame.</summary>
    public static readonly PathString EmbedPath = "/embed";

    private const string NonceItem = "BrightTime.ContentSecurity.Nonce";
    private const string AncestorsItem = "BrightTime.ContentSecurity.FrameAncestors";

    /// <summary>This request's nonce, made on first use: whatever renders it and the header agree.</summary>
    public static string Nonce(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.Items.TryGetValue(NonceItem, out object? value) && value is string nonce)
        {
            return nonce;
        }

        nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        http.Items[NonceItem] = nonce;
        return nonce;
    }

    /// <summary>Lets the sites a widget lists frame this response (already normalised origins).</summary>
    public static void AllowFramingBy(HttpContext http, IEnumerable<string> origins)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(origins);
        http.Items[AncestorsItem] = origins.ToArray();
    }

    public static string FrameAncestors(IReadOnlyCollection<string> origins)
    {
        ArgumentNullException.ThrowIfNull(origins);
        return origins.Count == 0 ? "frame-ancestors 'self'" : "frame-ancestors 'self' " + string.Join(' ', origins);
    }

    /// <summary>Where a sign-in form's redirect may go: each external provider's own origin.</summary>
    public static IReadOnlyList<string> FormTargets(AuthOptions auth)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return [.. auth.External.Values
            .Where(p => p.Authority is { IsAbsoluteUri: true, Scheme: "https" })
            .Select(p => p.Authority!.GetLeftPart(UriPartial.Authority))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// A page's policy. The live connection (interactive pages) is this host's own socket, named
    /// because 'self' doesn't cover ws: everywhere; in Development, the browser refresh's too.
    /// </summary>
    public static string PagePolicy(
        string nonce, string? socketOrigin, IReadOnlyCollection<string> formTargets, IReadOnlyCollection<string> frameAncestors, bool development)
    {
        ArgumentNullException.ThrowIfNull(formTargets);
        StringBuilder policy = new();
        policy.Append("default-src 'self'; ");
        policy.Append("script-src 'self' 'nonce-").Append(nonce).Append("'; ");
        policy.Append("style-src 'self' 'nonce-").Append(nonce).Append("'; ");
        policy.Append("img-src 'self' data:; font-src 'self'; ");
        policy.Append("connect-src 'self'");
        if (socketOrigin is not null)
        {
            policy.Append(' ').Append(socketOrigin);
        }

        if (development)
        {
            policy.Append(" ws://localhost:* wss://localhost:*");
        }

        policy.Append("; frame-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'");
        foreach (string target in formTargets)
        {
            policy.Append(' ').Append(target);
        }

        policy.Append("; ").Append(FrameAncestors(frameAncestors));
        return policy.ToString();
    }

    public static IApplicationBuilder UseContentSecurity(this IApplicationBuilder app, bool development)
    {
        ArgumentNullException.ThrowIfNull(app);
        AuthOptions? auth = app.ApplicationServices.GetService<IOptions<AuthOptions>>()?.Value;
        IReadOnlyList<string> formTargets = auth is null ? [] : FormTargets(auth);
        return app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                IHeaderDictionary headers = context.Response.Headers;
                string[] ancestors = context.Items.TryGetValue(AncestorsItem, out object? value) && value is string[] origins ? origins : [];
                if (context.Request.Path.StartsWithSegments(EmbedPath, StringComparison.OrdinalIgnoreCase))
                {
                    // frame-ancestors is the rule here; an antiforgery SAMEORIGIN would refuse the partner's page.
                    headers.Remove(HeaderNames.XFrameOptions);
                }

                if (context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                {
                    headers.ContentSecurityPolicy = PagePolicy(Nonce(context), Socket(context.Request), formTargets, ancestors, development);
                }
                else if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
                {
                    headers.ContentSecurityPolicy = FrameAncestors(ancestors);
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
    }

    /// <summary>This host's socket origin, or none for a Host header that isn't a plain name and port.</summary>
    private static string? Socket(HttpRequest request) =>
        request.Host.HasValue && PlainHost().IsMatch(request.Host.Value!)
            ? (request.IsHttps ? "wss://" : "ws://") + request.Host.Value
            : null;

    [GeneratedRegex(@"^[A-Za-z0-9.\-]+(:[0-9]{1,5})?$")]
    private static partial Regex PlainHost();
}
