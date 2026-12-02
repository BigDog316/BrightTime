namespace BrightTime.SharedKernel.Text;

/// <summary>
/// A web origin as browsers send it (D149, D150): scheme, host and port, lowercase, with no path,
/// query or fragment; https, or http for a loopback host. What API keys and widgets list as the
/// sites they may be used from.
/// </summary>
public static class WebOrigin
{
    public static string? Normalise(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || uri.UserInfo.Length > 0 || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }
}
