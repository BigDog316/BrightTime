using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace BrightTime.Hosting.Calendars;

/// <summary>
/// How a calendar feed is sent (D151), by the API and the website alike: kept by clients and
/// proxies for a quarter hour, with a strong ETag so a calendar app that asks again gets a 304
/// when nothing changed.
/// </summary>
public static class CalendarFeedResults
{
    public const string ContentType = "text/calendar; charset=utf-8";

    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(15);

    public static IResult Send(HttpContext http, string ics, string fileName)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(ics);
        byte[] body = System.Text.Encoding.UTF8.GetBytes(ics);
        string etag = "\"" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body))[..32] + "\"";

        IHeaderDictionary headers = http.Response.Headers;
        headers.CacheControl = $"public, max-age={(int)CacheFor.TotalSeconds}";
        headers.ETag = etag;
        if (http.Request.Headers.IfNoneMatch.Any(v => v is not null && (v == etag || v == "*" || v.Split(',').Any(t => t.Trim() == etag))))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        // Inline, so a calendar app subscribing reads it; a browser following the link offers the file by its name.
        headers.ContentDisposition = new ContentDispositionHeaderValue("inline") { FileNameStar = fileName }.ToString();
        return Results.Bytes(body, ContentType);
    }
}
