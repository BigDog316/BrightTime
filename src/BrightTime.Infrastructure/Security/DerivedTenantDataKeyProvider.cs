using System.Security.Cryptography;
using System.Text;
using BrightTime.Abstractions.Security;
using BrightTime.SharedKernel.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Infrastructure.Security;

/// <summary>One version of the master key tenant data keys are derived from.</summary>
public sealed class DataKeyVersion
{
    public short Version { get; set; }

    /// <summary>The vault reference of the master key. The key itself never appears in configuration that is logged.</summary>
    public string KeyRef { get; set; } = string.Empty;
}

/// <summary>
/// Per-tenant data keys derived with HKDF-SHA256 from a master key held in the vault: the tenant
/// id is the salt and the version is in the info, so each tenant and each version gets its own
/// 256-bit key and none is ever stored.
/// </summary>
/// <remarks>
/// <para>
/// <c>Security:DataKeys</c> lists the versions held, each with its vault reference. The highest
/// encrypts unless <c>Security:EncryptKeyVersion</c> names another, which lets a new version reach
/// every host before any host writes with it (D159). Every listed version still decrypts, so
/// rotation adds a version and the nightly
/// re-encryption pass (<see cref="FieldReencryptionHandler"/>, D159) moves every value onto it.
/// </para>
/// <para>
/// The blind index and token hashes are keyed from one fixed version,
/// <c>Security:IndexKeyVersion</c>, not the newest; that version stays listed for as long as the
/// tokens made under it are kept.
/// </para>
/// <para>
/// Derivation rather than a wrapped key per tenant: there is nothing to provision when a tenant
/// is created, and the vault holds one secret per version. Destroying a tenant's data by
/// destroying its key, which wrapped keys allow, would need a key row per tenant; when
/// offboarding demands it, that provider can replace this one behind the same interface.
/// </para>
/// </remarks>
public sealed class DerivedTenantDataKeyProvider : ITenantDataKeyProvider
{
    public const string SectionName = "Security:DataKeys";

    /// <summary>The data-key version the blind index and token hashes are keyed from (D159).</summary>
    public const string IndexKeyVersionName = "Security:IndexKeyVersion";

    /// <summary>The data-key version new values are sealed under, when it isn't the highest held (D159).</summary>
    public const string EncryptKeyVersionName = "Security:EncryptKeyVersion";

    private readonly IKeyVault _vault;
    private readonly Dictionary<short, string> _refs;
    private readonly short _current;

    /// <param name="vault">Where the master keys are.</param>
    /// <param name="versions">The versions held.</param>
    /// <param name="encryptVersion">The one new values are sealed under; the highest held when null.</param>
    public DerivedTenantDataKeyProvider(IKeyVault vault, IReadOnlyList<DataKeyVersion> versions, short? encryptVersion = null)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(versions);
        if (versions.Count == 0 || versions.Any(v => v.Version <= 0 || string.IsNullOrWhiteSpace(v.KeyRef)))
        {
            throw new InvalidOperationException($"{SectionName} needs at least one version, each with a positive Version and a KeyRef.");
        }

        _vault = vault;
        _refs = versions.ToDictionary(v => v.Version, v => v.KeyRef);
        _current = encryptVersion ?? versions.Max(v => v.Version);
        if (!_refs.ContainsKey(_current))
        {
            throw new InvalidOperationException($"{EncryptKeyVersionName} is {_current}, which {SectionName} doesn't list.");
        }
    }

    /// <summary>The version new values are sealed under, and the one the re-encryption pass moves values onto.</summary>
    public short CurrentVersion => _current;

    /// <summary>Whether <paramref name="version"/> is listed, so it can still decrypt.</summary>
    public bool Holds(short version) => _refs.ContainsKey(version);

    public ValueTask<TenantDataKey> GetCurrentAsync(TenantId tenant, CancellationToken cancellationToken = default) =>
        GetByVersionAsync(tenant, _current, cancellationToken);

    public async ValueTask<TenantDataKey> GetByVersionAsync(TenantId tenant, short version, CancellationToken cancellationToken = default)
    {
        if (!_refs.TryGetValue(version, out string? keyRef))
        {
            throw new CryptographicException($"Data key version {version} is no longer held.");
        }

        ReadOnlyMemory<byte> master = await _vault.GetSymmetricKeyAsync(keyRef, cancellationToken).ConfigureAwait(false);
        byte[] derived = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            master.Span.ToArray(),
            outputLength: 32,
            salt: tenant.Value.ToByteArray(),
            info: Encoding.UTF8.GetBytes($"brighttime.tenant-data-key.v{version}"));
        try
        {
            return new TenantDataKey(version, derived);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }
}

/// <summary>Registration of field encryption and blind indexing for a host.</summary>
public static class FieldEncryption
{
    /// <summary>
    /// The vault, the tenant data keys and the cipher and blind indexer over them. Without
    /// <c>Security:DataKeys</c>, Development gets version 1 under a made-up key; anywhere else
    /// resolving a cipher fails, which is when it matters.
    /// </summary>
    public static IServiceCollection AddFieldEncryption(this IServiceCollection services, IConfiguration configuration, bool development)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton<IKeyVault>(_ => new ConfiguredKeyVault(configuration, development));
        services.AddSingleton(sp =>
        {
            List<DataKeyVersion> versions = configuration.GetSection(DerivedTenantDataKeyProvider.SectionName).Get<List<DataKeyVersion>>() ?? [];
            if (versions.Count == 0 && development)
            {
                versions.Add(new DataKeyVersion { Version = 1, KeyRef = "development-data-key-1" });
            }

            return new DerivedTenantDataKeyProvider(
                sp.GetRequiredService<IKeyVault>(), versions, configuration.GetValue<short?>(DerivedTenantDataKeyProvider.EncryptKeyVersionName));
        });
        services.AddSingleton<ITenantDataKeyProvider>(sp => sp.GetRequiredService<DerivedTenantDataKeyProvider>());
        services.AddSingleton<IFieldCipher>(sp => new AesGcmFieldCipher(sp.GetRequiredService<ITenantDataKeyProvider>()));
        services.AddSingleton<IBlindIndexer>(sp => new HmacBlindIndexer(
            sp.GetRequiredService<ITenantDataKeyProvider>(), IndexKeyVersion(sp, configuration)));
        services.AddSingleton(sp => new HmacTokenHasher(sp.GetRequiredService<ITenantDataKeyProvider>(), IndexKeyVersion(sp, configuration)));
        return services;
    }

    /// <summary>
    /// <c>Security:IndexKeyVersion</c>, 1 unless set. It must be a version still held: tokens made
    /// under it are what lookups compare against, so a missing one fails here, not as lookups that
    /// quietly find nothing.
    /// </summary>
    private static short IndexKeyVersion(IServiceProvider services, IConfiguration configuration)
    {
        short version = configuration.GetValue<short?>(DerivedTenantDataKeyProvider.IndexKeyVersionName) ?? 1;
        if (!services.GetRequiredService<DerivedTenantDataKeyProvider>().Holds(version))
        {
            throw new InvalidOperationException(
                $"{DerivedTenantDataKeyProvider.IndexKeyVersionName} is {version}, which {DerivedTenantDataKeyProvider.SectionName} doesn't list. " +
                "Blind indexes and token hashes are keyed from it: keep that version listed.");
        }

        return version;
    }
}
