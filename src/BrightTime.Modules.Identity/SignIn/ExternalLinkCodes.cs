using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Npgsql;

namespace BrightTime.Modules.Identity.SignIn;

/// <summary>Who a provider said the person was, for the app that asked to connect it (D162).</summary>
/// <param name="Issuer">The issuer the handler validated the ID token against.</param>
/// <param name="Subject">The provider's id for the person.</param>
/// <param name="DisplayName">The provider's name, as configured.</param>
/// <param name="Provider">The provider's configured key.</param>
public sealed record ExternalIdentity(string Issuer, string Subject, string DisplayName, string Provider);

/// <summary>
/// One-time codes that carry an external identity from the web to the app that asked to connect it
/// (D162). The app has no session on the web, so the web can't connect anything itself: it keeps
/// the identity for two minutes, bound to the app's PKCE challenge, and hands the app a code. The
/// app, signed in, redeems it through the API, which connects the identity to whoever redeems it.
/// </summary>
/// <remarks>
/// <para>
/// The code names no account and is worth nothing alone: redeeming needs the verifier that only the
/// app which started the flow holds, and a recent sign-in to the account it will be connected to.
/// </para>
/// <para>
/// 256 random bits, kept as a SHA-256 hash in <c>identity.external_link_code</c> with the
/// identity, the challenge and an expiry, spent on the first attempt whether or not it succeeds.
/// Expired codes go when the next is issued.
/// </para>
/// </remarks>
public sealed class ExternalLinkCodes(NpgsqlDataSource authDataSource, IClock clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private const int SecretBytes = 32;

    /// <summary>A code for the identity, redeemable once by the holder of the challenge's verifier.</summary>
    public async Task<string> IssueAsync(TenantId tenant, ExternalIdentity identity, string codeChallenge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!AppSignInCodes.IsChallenge(codeChallenge))
        {
            throw new ArgumentException("An S256 code challenge.", nameof(codeChallenge));
        }

        byte[] secret = RandomNumberGenerator.GetBytes(SecretBytes);
        DateTimeOffset now = clock.UtcNow;

        await using NpgsqlConnection connection = await authDataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction tx = await BeginAsync(connection, tenant, cancellationToken).ConfigureAwait(false);
        await using (NpgsqlCommand sweep = new("delete from identity.external_link_code where expires_at <= @now", connection, tx))
        {
            sweep.Parameters.Add(new NpgsqlParameter("now", now));
            await sweep.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (NpgsqlCommand insert = new(
            """
            insert into identity.external_link_code
              (code_hash, tenant_id, login_provider, provider_key, provider_display_name, provider, code_challenge, expires_at)
            values (@hash, @tenant, @issuer, @subject, @name, @provider, @challenge, @expires)
            """, connection, tx))
        {
            insert.Parameters.Add(new NpgsqlParameter("hash", SHA256.HashData(secret)));
            insert.Parameters.Add(new NpgsqlParameter("tenant", tenant.Value));
            insert.Parameters.Add(new NpgsqlParameter("issuer", identity.Issuer));
            insert.Parameters.Add(new NpgsqlParameter("subject", identity.Subject));
            insert.Parameters.Add(new NpgsqlParameter("name", identity.DisplayName));
            insert.Parameters.Add(new NpgsqlParameter("provider", identity.Provider));
            insert.Parameters.Add(new NpgsqlParameter("challenge", codeChallenge));
            insert.Parameters.Add(new NpgsqlParameter("expires", now + Lifetime));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Base64Url(secret);
    }

    /// <summary>
    /// The identity, when the code is current and the verifier matches its challenge; null for
    /// anything else. The code is spent either way.
    /// </summary>
    public async Task<ExternalIdentity?> RedeemAsync(TenantId tenant, string? code, string? verifier, CancellationToken cancellationToken = default)
    {
        if (!TryDecode(code, out byte[] secret) || verifier is not { Length: >= 43 and <= 128 })
        {
            return null;
        }

        await using NpgsqlConnection connection = await authDataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction tx = await BeginAsync(connection, tenant, cancellationToken).ConfigureAwait(false);

        ExternalIdentity? identity = null;
        string? challenge = null;
        DateTimeOffset expires = default;
        await using (NpgsqlCommand take = new(
            """
            delete from identity.external_link_code where code_hash = @hash
            returning login_provider, provider_key, provider_display_name, provider, code_challenge, expires_at
            """, connection, tx))
        {
            take.Parameters.Add(new NpgsqlParameter("hash", SHA256.HashData(secret)));
            await using NpgsqlDataReader reader = await take.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                identity = new ExternalIdentity(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
                challenge = reader.GetString(4);
                expires = await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (identity is null || challenge is null || expires <= clock.UtcNow)
        {
            return null;
        }

        // RFC 7636's S256: the challenge is the base64url SHA-256 of the verifier.
        byte[] expected = Encoding.ASCII.GetBytes(Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(challenge)) ? identity : null;
    }

    private static bool TryDecode(string? code, out byte[] secret)
    {
        secret = [];
        if (string.IsNullOrWhiteSpace(code) || code.Length > 64)
        {
            return false;
        }

        try
        {
            string padded = code.Replace('-', '+').Replace('_', '/');
            byte[] bytes = Convert.FromBase64String(padded + new string('=', (4 - (padded.Length % 4)) % 4));
            if (bytes.Length != SecretBytes)
            {
                return false;
            }

            secret = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<NpgsqlTransaction> BeginAsync(NpgsqlConnection connection, TenantId tenant, CancellationToken ct)
    {
        NpgsqlTransaction tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using NpgsqlCommand set = new("select set_config(@key, @value, true)", connection, tx);
        set.Parameters.Add(new NpgsqlParameter("key", SessionVariables.TenantId));
        set.Parameters.Add(new NpgsqlParameter("value", tenant.Value.ToString("D", CultureInfo.InvariantCulture)));
        await set.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return tx;
    }
}
