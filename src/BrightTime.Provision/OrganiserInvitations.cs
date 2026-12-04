using BrightTime.Abstractions.Messaging;
using BrightTime.Hosting.Mail;
using BrightTime.Hosting.Tenancy;
using BrightTime.Localisation;
using BrightTime.Modules.Identity.Authorization;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.Modules.Platform.Tenancy;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Provision;

/// <summary>What happened for one organiser.</summary>
internal sealed record InvitationOutcome(string Email, bool Sent, string Note);

/// <summary>
/// Emails each of a tenant's network organisers who has no password yet a link to choose one
/// (D172): the reset link, lasting <see cref="PasswordAccounts.InvitationLifetime"/>, which also
/// confirms the address. In the tenant's default language: the accounts have none of their own yet.
/// </summary>
/// <remarks>
/// Run again, it sends a fresh link to whoever still has no password, and nothing to anyone who
/// has one. Each send is audited, with whether the mail server took it.
/// </remarks>
internal sealed class OrganiserInvitations(
    NpgsqlDataSource dataSource,
    PasswordAccounts accounts,
    IEmailSender email,
    TenancyOptions tenancy,
    Uri? fixedBaseUrl,
    ILoggerFactory loggers)
{
    public const string InvitedAction = "tenant.organiser_invited";

    public async Task<IReadOnlyList<InvitationOutcome>> SendAsync(string slug, CancellationToken ct)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await ProvisionDatabase.EnsureBypassAsync(connection, ct).ConfigureAwait(false);
        ProvisionTenant tenant = await ProvisionDatabase.FindAsync(connection, null, slug, forUpdate: false, ct).ConfigureAwait(false)
            ?? throw new ProvisionRefusedException($"There's no tenant \"{slug}\".");
        if (tenant.Status != "active" || tenant.PrimaryHost is null)
        {
            // The link would land on a site that answers 503.
            throw new ProvisionRefusedException($"The tenant is {tenant.Status}: activate it first, so the link opens its site.");
        }

        Uri site = fixedBaseUrl ?? HostTenancy.BaseUrlFor(
            new TenantSite(tenant.Id, tenant.DisplayName, tenant.Status, tenant.TimeZone, tenant.DefaultLocale, tenant.PrimaryHost), tenancy);
        Text t = await TextAsync(tenant, ct).ConfigureAwait(false);

        List<InvitationOutcome> outcomes = [];
        foreach ((Guid id, string address) in await WaitingAsync(connection, tenant.Id, ct).ConfigureAwait(false))
        {
            PasswordResetRequest? link = await accounts.CreateInvitationAsync(tenant.Id, new UserId(id), ct).ConfigureAwait(false);
            if (link is null)
            {
                outcomes.Add(new InvitationOutcome(address, false, "not sent: one went less than a minute ago"));
                continue;
            }

            DeliveryReceipt receipt = await email.SendAsync(Compose(t, tenant, link, site), ct).ConfigureAwait(false);
            await ProvisionDatabase.AuditAsync(connection, null, tenant.Id, InvitedAction,
                new Dictionary<string, object> { ["email_sent"] = receipt.Accepted ? "true" : "false" },
                ct, subjectKind: "user", subject: id).ConfigureAwait(false);
            outcomes.Add(receipt.Accepted
                ? new InvitationOutcome(address, true, "sent")
                : new InvitationOutcome(address, false, $"refused by the mail server: {receipt.ErrorCode ?? "no reason given"}"));
        }

        return outcomes;
    }

    /// <summary>The invitation. Its link is the reset page's, which sets the password and confirms the address.</summary>
    public static EmailMessage Compose(Text t, ProvisionTenant tenant, PasswordResetRequest link, Uri site)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(link);
        (string, object) name = ("site", tenant.DisplayName);
        int days = (int)PasswordAccounts.InvitationLifetime.TotalDays;

        return LinkEmail.Compose(link.Email, t.Format("email.organiser_invite.subject", name), t,
            [
                new(t.Format("email.organiser_invite.intro", name, ("email", link.Email))),
                new(t.Format("email.organiser_invite.use_link", ("days", days))),
            ],
            new Uri(site, $"/account/reset?token={Uri.EscapeDataString(link.Token)}").AbsoluteUri,
            t["email.organiser_invite.button"],
            t["email.organiser_invite.not_you"]);
    }

    /// <summary>Active network organisers without a password: those an invitation is for.</summary>
    private static async Task<IReadOnlyList<(Guid Id, string Email)>> WaitingAsync(NpgsqlConnection connection, TenantId tenant, CancellationToken ct)
    {
        await using NpgsqlCommand find = new(
            """
            select distinct u.id, u.email::text
              from identity.app_user u
              join identity.app_user_role ur on ur.user_id = u.id
              join identity.app_role r on r.id = ur.role_id and r.tenant_id = u.tenant_id and r.name = $2
             where u.tenant_id = $1 and u.status = 'active' and u.account_kind = 'adult' and u.deleted_at is null
               and u.password_hash is null and u.email is not null
             order by 2
            """, connection);
        find.Parameters.Add(new NpgsqlParameter { Value = tenant.Value });
        find.Parameters.Add(new NpgsqlParameter { Value = BrightTimeRoles.NetworkOrganiser });
        List<(Guid, string)> waiting = [];
        await using NpgsqlDataReader reader = await find.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            waiting.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return waiting;
    }

    private async Task<Text> TextAsync(ProvisionTenant tenant, CancellationToken ct)
    {
        Locale locale = Locale.TryFromCode(tenant.DefaultLocale, out Locale l) ? l : Locale.Default;
        Text text = new(Catalogue.Load(), new FixedTextContext(tenant.Id, locale, HostTenancy.Zone(tenant.TimeZone)),
            new NoWordingOverrides(), loggers.CreateLogger<Text>());
        await text.LoadAsync(ct).ConfigureAwait(false);
        return text;
    }

    /// <summary>The tenant and its language, fixed: there's no request to take them from.</summary>
    private sealed record FixedTextContext(TenantId TenantId, Locale Locale, TimeZoneInfo TimeZone) : ITextContext
    {
        public bool IsResolved => true;
    }
}
