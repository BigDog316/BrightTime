using System.Globalization;
using BrightTime.Localisation;
using BrightTime.Ui.Shared.Api;
using BrightTime.Ui.Shared.Attendance;
using BrightTime.Ui.Shared.Platform;
using BrightTime.Ui.Shared.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BrightTime.Ui.Shared;

/// <summary>Where this build of the app points: the region's API, and its web pages.</summary>
/// <param name="ApiBase">The region's API, ending <c>/api/v1/</c>.</param>
/// <param name="SiteBase">The region's web address, for pages the app opens outside itself.</param>
public sealed record AppEndpoints(Uri ApiBase, Uri SiteBase)
{
    /// <summary>Where the web hands an external sign-in back to the app (D41): the app's own scheme.</summary>
    public Uri AppCallback { get; init; } = new("org.brighttime.app://external");

    /// <summary>The web's start of an external sign-in for the app, with its PKCE challenge and state.</summary>
    public Uri ExternalStart(string provider, string challenge, string state) =>
        new(SiteBase, $"/sign-in/external/app/{Uri.EscapeDataString(provider)}?challenge={challenge}&state={state}");

    /// <summary>The web's start of connecting a provider to the signed-in account (D162), with its PKCE challenge and state.</summary>
    public Uri ExternalConnect(string provider, string challenge, string state) =>
        new(SiteBase, $"/sign-in/external/app/{Uri.EscapeDataString(provider)}/connect?challenge={challenge}&state={state}");

    /// <summary>A listing's calendar file, which the phone's calendar opens.</summary>
    public Uri Calendar(string slug) => new(SiteBase, $"/listings/{Uri.EscapeDataString(slug)}/calendar.ics");

    /// <summary>The privacy notice on the website (D168), which the stores and the app link to.</summary>
    public Uri Privacy() => new(SiteBase, "/privacy");

    /// <summary>The accessibility statement, where a barrier can be reported (D169).</summary>
    public Uri Accessibility() => new(SiteBase, "/accessibility");

    /// <summary>A listing's web page, for sharing with someone who has no app.</summary>
    public Uri Listing(string slug) => new(SiteBase, $"/listings/{Uri.EscapeDataString(slug)}");

    /// <summary>A public picture at the website (D105): a listing's, which the API names by its id.</summary>
    public Uri Media(Guid mediaId) => new(SiteBase, $"/media/{mediaId:D}");

    /// <summary>The width of a picture's copy for a card (D106), as the website makes it.</summary>
    public const int MediaCard = 480;

    /// <summary>The width of a picture's copy for a screen's main picture (D106).</summary>
    public const int MediaPage = 1280;

    /// <summary>A public picture's smaller copy (D106); the website sends the original where there's none.</summary>
    public Uri Media(Guid mediaId, int width) => new(SiteBase, $"/media/{mediaId:D}/{width.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>A <c>srcset</c> of a public picture's copies, for the WebView to choose from by the screen.</summary>
    public string MediaSrcSet(Guid mediaId) =>
        $"{Media(mediaId, MediaCard)} {MediaCard.ToString(CultureInfo.InvariantCulture)}w, {Media(mediaId, MediaPage)} {MediaPage.ToString(CultureInfo.InvariantCulture)}w";

    /// <summary>A shown portfolio's web page (D77), by its link name, for its owner to share.</summary>
    public Uri Portfolio(string slug) => new(SiteBase, $"/portfolios/{Uri.EscapeDataString(slug)}");

    /// <summary>The site's public showcase of young people's work (D124).</summary>
    public Uri Showcase => new(SiteBase, "/showcase");
}

public static class AppServices
{
    /// <summary>
    /// The shared app: the API client, the session, the region and its words, and in-memory
    /// stand-ins for the device services, which a host replaces by registering its own first.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="endpoints">The region's API and web addresses.</param>
    /// <param name="http">Makes the client for the API. The host chooses the handler (and, in development, the Host header).</param>
    public static IServiceCollection AddBrightTimeApp(this IServiceCollection services, AppEndpoints endpoints, Func<IServiceProvider, HttpClient> http)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(http);

        services.AddSingleton(endpoints);
        services.AddSingleton(sp =>
        {
            HttpClient client = http(sp);
            client.BaseAddress ??= endpoints.ApiBase;
            return new ApiHttp(client);
        });
        services.TryAddSingleton(TimeProvider.System);

        services.TryAddSingleton<ISecretStore, MemorySecretStore>();
        services.TryAddSingleton<IAppPreferences, MemoryPreferences>();
        services.TryAddSingleton<IOfflineStore, MemoryOfflineStore>();
        services.TryAddSingleton<IBlobStore, MemoryBlobStore>();
        services.TryAddSingleton<IFileShare, MemoryFileShare>();
        services.TryAddSingleton<ILocationProvider, NoLocation>();
        services.TryAddSingleton<IFieldLocation, NoFieldLocation>();
        services.TryAddSingleton<IPhotoCapture, NoPhotoCapture>();
        services.TryAddSingleton<IPushRegistrar, NoPush>();
        services.TryAddSingleton<IPasskeyAuthenticator, NoPasskeys>();
        services.TryAddSingleton<IExternalAuthenticator, NoExternalAuthenticator>();
        services.TryAddSingleton<IShareService, NoShare>();
        services.TryAddSingleton<IExternalLauncher, NoLauncher>();

        services.AddSingleton<AppRegion>();
        services.AddSingleton<ITextContext>(sp => sp.GetRequiredService<AppRegion>());
        services.AddSingleton(_ => Catalogue.Load());
        services.TryAddSingleton<IWordingOverrides, NoWordingOverrides>();
        services.AddSingleton<Text>();

        services.AddSingleton(sp => new AppSession(sp.GetRequiredService<ApiHttp>().Client, sp.GetRequiredService<ISecretStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new BrightTimeApi(sp.GetRequiredService<ApiHttp>().Client, sp.GetRequiredService<AppSession>(), sp.GetRequiredService<ITextContext>()));
        services.AddSingleton<AppState>();
        services.AddSingleton<AppLinks>();
        services.AddSingleton<PendingConsent>();
        services.AddSingleton<SealedStore>();
        services.AddSingleton<OfflineRoster>();
        services.AddSingleton<Field.OfflineField>();
        return services;
    }

    /// <summary>The one client the app talks to its API with, so its handler is shared.</summary>
    internal sealed record ApiHttp(HttpClient Client);

    private sealed class NoShare : IShareService
    {
        public Task ShareAsync(string title, Uri link) => Task.CompletedTask;
    }

    private sealed class NoLauncher : IExternalLauncher
    {
        public Task OpenAsync(Uri link) => Task.CompletedTask;
    }
}
