using BrightTime.Modules.Platform.Contracts;
using Microsoft.Extensions.Options;

namespace BrightTime.Web.Auth;

/// <summary>
/// The external providers this county offers now (D162): every configured provider, except a
/// school's while the county's <see cref="FeatureFlagKeys.SchoolSignIn"/> is off.
/// </summary>
/// <remarks>
/// Every step of a provider's flow asks here, not only the buttons: a flow started before the
/// switch went off finishes as refused, and a connection to a school's provider signs nobody in
/// while it's off. The flag is read once per request. Without the database there are no flags, so
/// no school's provider is offered.
/// </remarks>
public sealed class ExternalProviders(IOptions<AuthOptions> options, IServiceProvider services)
{
    private bool? _schoolOn;

    /// <summary>Every provider configured for this deployment, offered or not.</summary>
    public IReadOnlyDictionary<string, ExternalProviderOptions> Configured => options.Value.External;

    /// <summary>The providers offered now, in configured order.</summary>
    public async Task<IReadOnlyList<KeyValuePair<string, ExternalProviderOptions>>> OfferedAsync(CancellationToken cancellationToken = default)
    {
        bool schoolOn = Configured.Values.Any(p => p.School) && await SchoolOnAsync(cancellationToken).ConfigureAwait(false);
        return [.. Configured.Where(p => !p.Value.School || schoolOn)];
    }

    /// <summary>The provider, if it's configured and offered now.</summary>
    public async Task<ExternalProviderOptions?> OfferedAsync(string? key, CancellationToken cancellationToken = default) =>
        key is not null && Configured.TryGetValue(key, out ExternalProviderOptions? provider)
        && (!provider.School || await SchoolOnAsync(cancellationToken).ConfigureAwait(false))
            ? provider
            : null;

    /// <summary>Whether the county has school sign-in switched on.</summary>
    public async Task<bool> SchoolOnAsync(CancellationToken cancellationToken = default) =>
        _schoolOn ??= services.GetService<IFeatureFlags>() is { } flags
                      && await flags.IsEnabledAsync(FeatureFlagKeys.SchoolSignIn, cancellationToken).ConfigureAwait(false);
}
