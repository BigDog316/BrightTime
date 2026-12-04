using System.Globalization;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Integrations.OneRoster;
using BrightTime.Modules.Integrations.Persistence;
using BrightTime.Modules.Platform.Contracts;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using BrightTime.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BrightTime.Modules.Integrations.Districts;

/// <summary>Where a district's data would come from (<c>ck_district_provider</c>).</summary>
public static class DistrictProviders
{
    public const string OneRoster = "oneroster";
    public const string EdFi = "edfi";
    public const string Clever = "clever";
    public const string ClassLink = "classlink";
    public const string CsvSftp = "csv_sftp";

    public static readonly string[] All = [OneRoster, EdFi, Clever, ClassLink, CsvSftp];

    /// <summary>The kinds that read a roster each night: OneRoster (D160), Ed-Fi (D166) and OneRoster files over SFTP (D170).</summary>
    public static readonly string[] Syncing = [OneRoster, EdFi, CsvSftp];

    public static bool Syncs(string provider) => Syncing.Contains(provider, StringComparer.Ordinal);
}

/// <summary>
/// The fields a connection may ever read from a district (<c>ck_district_data_elements</c>), in
/// the order they're shown. A connection names the ones its agreement covers; the sync (next)
/// drops anything else it's sent.
/// </summary>
public static class DistrictDataElements
{
    public static readonly string[] All =
        ["student_id", "first_name", "last_name", "grade", "school", "date_of_birth", "guardian_email", "guardian_phone", "enrollment_status"];
}

/// <summary>What switching a connection on still needs (D158), in the order they're asked for.</summary>
public static class DistrictReadiness
{
    public const string Reference = "reference";
    public const string SignedOn = "signed";
    public const string Expired = "expired";
    public const string Purpose = "purpose";
    public const string Elements = "elements";

    /// <summary>Who at the district is told of a breach (D165).</summary>
    public const string Contact = "contact";

    /// <summary>The file server's host key, for files over SFTP (D170): without it, nothing proves the server is the district's.</summary>
    public const string HostKey = "host_key";
}

/// <summary>What a sync still needs before it can run (D160), in the order they're asked for.</summary>
public static class SyncReadiness
{
    /// <summary>Only OneRoster, Ed-Fi and files over SFTP sync.</summary>
    public const string Provider = "provider";
    public const string Address = "address";
    public const string Credentials = "credentials";

    /// <summary>An Ed-Fi connection reads only through the API Profile the district set up (D166).</summary>
    public const string Profile = "profile";

    /// <summary>Matching needs the student's id, first and last name, and a guardian's email.</summary>
    public const string Matching = "matching";

    /// <summary>The fields a student can't be matched without.</summary>
    public static readonly string[] MatchingElements = ["student_id", "first_name", "last_name", "guardian_email"];
}

/// <summary>Why a connection was switched off (<c>ck_district_switched_off_reason</c>).</summary>
public static class DistrictSwitchedOff
{
    /// <summary>An organiser switched it off.</summary>
    public const string Organiser = "organiser";

    /// <summary>Its agreement, purpose or fields changed while it was on: someone else has to look again.</summary>
    public const string Changed = "changed";

    /// <summary>Its agreement ran out, and the night's sweep switched it off.</summary>
    public const string AgreementLapsed = "agreement_lapsed";
}

/// <summary>What an organiser writes about a district connection.</summary>
public sealed record DistrictConnectionInput(
    string? Provider,
    Guid? DistrictId,
    string? Name,
    string? BaseUrl,
    string? Purpose,
    IReadOnlyList<string>? DataElements,
    string? AgreementReference,
    DateOnly? AgreementSignedOn,
    DateOnly? AgreementExpiresOn,
    string? CredentialRef = null,
    string? PrivacyContactName = null,
    string? PrivacyContactEmail = null,
    string? ApiProfile = null,
    string? HostKey = null);

/// <summary>A district agreement in force, as the public may see it (D168).</summary>
public sealed record AgreementInForce(
    string District, string Purpose, IReadOnlyList<string> DataElements, DateOnly? SignedOn, DateOnly? ExpiresOn);

/// <summary>A district connection as its organisers see it.</summary>
public sealed record DistrictConnectionView(
    Guid Id,
    string Provider,
    Guid? DistrictId,
    string? DistrictName,
    string Name,
    string? BaseUrl,
    string? Purpose,
    IReadOnlyList<string> DataElements,
    string? AgreementReference,
    DateOnly? AgreementSignedOn,
    DateOnly? AgreementExpiresOn,
    bool IsEnabled,
    DateTimeOffset? EnabledAt,
    Guid? EnabledBy,
    Guid? UpdatedBy,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SwitchedOffAt,
    string? SwitchedOffReason,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> StillNeeds,
    string? CredentialRef,
    DateTimeOffset? LastSyncAt,
    string? LastSyncState,
    IReadOnlyList<string> SyncNeeds,
    DateTimeOffset? DataPurgedAt,
    int Remembered,
    string? PrivacyContactName,
    string? PrivacyContactEmail,
    string? ApiProfile,
    string? HostKey);

/// <summary>A <c>district_connection</c> row as read.</summary>
public sealed record DistrictConnectionRow(
    Guid Id,
    string Provider,
    Guid? DistrictId,
    string Name,
    string? BaseUrl,
    string? Purpose,
    string[] DataElements,
    string? AgreementReference,
    DateOnly? AgreementSignedOn,
    DateOnly? AgreementExpiresOn,
    bool IsEnabled,
    DateTimeOffset? EnabledAt,
    Guid? EnabledBy,
    Guid? UpdatedBy,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? SwitchedOffAt,
    string? SwitchedOffReason,
    DateTimeOffset CreatedAt,
    string? CredentialRef,
    DateTimeOffset? LastSyncAt,
    string? LastSyncState,
    DateTimeOffset? DataPurgedAt,
    int Remembered,
    string? PrivacyContactName,
    string? PrivacyContactEmail,
    string? ApiProfile,
    string? HostKey);

/// <summary>
/// District connections (D158, <c>integration.district_connection</c>): where a school district's
/// roster would come from, and the data-sharing agreement that allows it. A connection is recorded
/// switched off, and can only be switched on with a current agreement (its reference and the day
/// it was signed), a purpose, and the fields it may read; the schema's
/// <c>ck_district_enabled_needs_dpa</c> holds that too. Whoever last changed a connection can't be
/// the one who switches it on, and a change while it's on switches it off until someone else looks
/// again. None of it happens while the county's <see cref="FeatureFlagKeys.DistrictConnections"/>
/// flag is off, except switching off, which always works. Every step is audited. A OneRoster
/// connection that's on syncs each night and when asked (D160, <see cref="RosterSync"/>).
/// It also needs a privacy contact at the district (D165), who is told of a breach involving its
/// students; changing only the contact leaves a connection on. A file drop over SFTP also needs its
/// server's host key pinned (D170), and changing the key is a change of terms.
/// </summary>
public sealed class DistrictConnections(
    IntegrationsDbContext db, ITenantContext tenant, AuditTrail audit, IClock clock, IFeatureFlags flags, IGeographyQueries geography)
{
    public const string Created = "integration.district_connection.created";
    public const string Changed = "integration.district_connection.changed";
    public const string Enabled = "integration.district_connection.enabled";
    public const string Disabled = "integration.district_connection.disabled";
    public const string Lapsed = "integration.district_connection.lapsed";

    /// <summary>Who looks after connections (plan/04): Identity holds the permission's name.</summary>
    public const string ConfigurePermission = "district_connection.configure";

    public const int MaxName = 120;
    public const int MinPurpose = 20;
    public const int MaxPurpose = 2000;
    public const int MaxReference = 200;
    public const int MaxBaseUrl = 500;
    public const int MaxCredentialRef = 80;
    public const int MaxContactName = 120;
    public const int MaxContactEmail = 254;

    public const int MaxApiProfile = 100;

    public const string SyncRequested = "integration.roster_sync.requested";
    public const string PurgeRequested = "integration.district_data.purge_requested";

    private const string Columns =
        """
        select id as "Id", provider as "Provider", district_id as "DistrictId", display_name as "Name", base_url as "BaseUrl",
               purpose as "Purpose", data_elements as "DataElements", dpa_reference as "AgreementReference",
               dpa_signed_on as "AgreementSignedOn", dpa_expires_on as "AgreementExpiresOn", is_enabled as "IsEnabled",
               enabled_at as "EnabledAt", enabled_by as "EnabledBy", updated_by as "UpdatedBy", updated_at as "UpdatedAt",
               switched_off_at as "SwitchedOffAt", switched_off_reason as "SwitchedOffReason", created_at as "CreatedAt",
               credential_ref as "CredentialRef", last_sync_at as "LastSyncAt", last_sync_state as "LastSyncState",
               data_purged_at as "DataPurgedAt", privacy_contact_name as "PrivacyContactName", privacy_contact_email as "PrivacyContactEmail",
               api_profile as "ApiProfile", host_key as "HostKey",
               (select count(distinct m.internal_id)::int from integration.external_identity_map m
                 where m.connection_id = district_connection.id and m.entity_kind = 'student') as "Remembered"
          from integration.district_connection
        """;

    /// <summary>Whether the county has district connections switched on at all.</summary>
    public Task<bool> IsOnAsync(CancellationToken cancellationToken = default) =>
        flags.IsEnabledAsync(FeatureFlagKeys.DistrictConnections, cancellationToken);

    /// <summary>The county's today, which agreements run out by.</summary>
    public DateOnly Today => clock.TodayIn(tenant.TimeZone);

    /// <summary>The county's connections, those on first, then by name.</summary>
    public async Task<IReadOnlyList<DistrictConnectionView>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<DistrictConnectionRow> rows = await db.InTransactionAsync(ct =>
            db.Database.SqlQueryRaw<DistrictConnectionRow>(Columns + " order by is_enabled desc, display_name, id").ToListAsync(ct), cancellationToken)
            .ConfigureAwait(false);
        Dictionary<Guid, string> districts = await DistrictNamesAsync(cancellationToken).ConfigureAwait(false);
        DateOnly today = Today;
        return [.. rows.Select(r => View(r, districts, today))];
    }

    /// <summary>
    /// The agreements in force, as the parents' bill of rights lists them for anyone (D168): each
    /// connection that's on, with what it's for, the fields it may read and its agreement's days.
    /// Nothing about where or how it connects.
    /// </summary>
    public async Task<IReadOnlyList<AgreementInForce>> InForceAsync(CancellationToken cancellationToken = default) =>
    [
        .. (await ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(c => c.IsEnabled)
            .Select(c => new AgreementInForce(
                c.DistrictName ?? c.Name, c.Purpose ?? "", c.DataElements, c.AgreementSignedOn, c.AgreementExpiresOn)),
    ];

    public async Task<DistrictConnectionView?> FindAsync(Guid id, CancellationToken cancellationToken = default)
    {
        DistrictConnectionRow? row = await db.InTransactionAsync(ct => RowAsync(id, ct), cancellationToken).ConfigureAwait(false);
        return row is null ? null : View(row, await DistrictNamesAsync(cancellationToken).ConfigureAwait(false), Today);
    }

    /// <summary>Records a connection, switched off.</summary>
    public async Task<Result<DistrictConnectionView>> CreateAsync(DistrictConnectionInput input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await IsOnAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result<DistrictConnectionView>.Failure(Off());
        }

        Result<Checked> valid = await CheckAsync(input, cancellationToken).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return Result<DistrictConnectionView>.Failure(valid.Error!);
        }

        Checked c = valid.Value;
        Guid id = UuidV7.NewId();
        Guid tenantId = tenant.TenantId.Value;
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        try
        {
            Result made = await db.InTransactionAsync(async ct =>
            {
                if (await TakenAsync(c, null, ct).ConfigureAwait(false))
                {
                    return Result.Failure(Duplicate());
                }

                await db.Database.ExecuteSqlAsync(
                    $"""
                     insert into integration.district_connection (id, tenant_id, district_id, provider, display_name, base_url, purpose, data_elements,
                                                                  dpa_reference, dpa_signed_on, dpa_expires_on, credential_ref, privacy_contact_name, privacy_contact_email,
                                                                  api_profile, host_key, is_enabled, created_at, created_by, updated_at, updated_by)
                     values ({id}, {tenantId}, {c.DistrictId}, {c.Provider}, {c.Name}, {c.BaseUrl}, {c.Purpose}, {c.Elements},
                             {c.Reference}, {c.SignedOn}, {c.ExpiresOn}, {c.CredentialRef}, {c.ContactName}, {c.ContactEmail},
                             {c.ApiProfile}, {c.HostKey}, false, {now}, {by}, {now}, {by})
                     """, ct).ConfigureAwait(false);
                await AuditAsync(Created, id, actor, ct).ConfigureAwait(false);
                return Result.Success();
            }, cancellationToken).ConfigureAwait(false);
            if (!made.IsSuccess)
            {
                return Result<DistrictConnectionView>.Failure(made.Error!);
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Result<DistrictConnectionView>.Failure(Duplicate());
        }

        return Result<DistrictConnectionView>.Success((await FindAsync(id, cancellationToken).ConfigureAwait(false))!);
    }

    /// <summary>
    /// Changes a connection. A change while it's on switches it off: whoever changed it can't
    /// switch it back on, so someone else looks at the new terms. Saving it unchanged changes nothing.
    /// A new privacy contact alone (D165) isn't a change of terms: the connection stays on, and
    /// who last changed its terms stays as it was. Taking the contact away switches it off.
    /// </summary>
    public async Task<Result> SaveAsync(Guid id, DistrictConnectionInput input, UserId actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await IsOnAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result.Failure(Off());
        }

        Result<Checked> valid = await CheckAsync(input, cancellationToken).ConfigureAwait(false);
        if (!valid.IsSuccess)
        {
            return Result.Failure(valid.Error!);
        }

        Checked c = valid.Value;
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        try
        {
            return await db.InTransactionAsync(async ct =>
            {
                if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
                {
                    return Result.Failure(NotFound());
                }

                if (Same(row, c))
                {
                    return Result.Success();
                }

                if (await TakenAsync(c, id, ct).ConfigureAwait(false))
                {
                    return Result.Failure(Duplicate());
                }

                if (SameTerms(row, c) && c.ContactEmail is not null)
                {
                    await db.Database.ExecuteSqlAsync(
                        $"""
                         update integration.district_connection
                            set privacy_contact_name = {c.ContactName}, privacy_contact_email = {c.ContactEmail}, updated_at = {now}
                          where id = {id}
                         """, ct).ConfigureAwait(false);
                    await AuditAsync(Changed, id, actor, ct, [("contact", "true")]).ConfigureAwait(false);
                    return Result.Success();
                }

                bool switchOff = row.IsEnabled;
                string? reason = switchOff ? DistrictSwitchedOff.Changed : row.SwitchedOffReason;
                DateTimeOffset? offAt = switchOff ? now : row.SwitchedOffAt;
                await db.Database.ExecuteSqlAsync(
                    $"""
                     update integration.district_connection
                        set district_id = {c.DistrictId}, provider = {c.Provider}, display_name = {c.Name}, base_url = {c.BaseUrl}, purpose = {c.Purpose},
                            data_elements = {c.Elements}, dpa_reference = {c.Reference}, dpa_signed_on = {c.SignedOn}, dpa_expires_on = {c.ExpiresOn},
                            credential_ref = {c.CredentialRef}, privacy_contact_name = {c.ContactName}, privacy_contact_email = {c.ContactEmail}, api_profile = {c.ApiProfile}, host_key = {c.HostKey}, is_enabled = false, switched_off_at = {offAt}, switched_off_reason = {reason}, updated_at = {now}, updated_by = {by}
                      where id = {id}
                     """, ct).ConfigureAwait(false);
                await AuditAsync(Changed, id, actor, ct, switchOff ? [("switched_off", "true")] : []).ConfigureAwait(false);
                return Result.Success();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Result.Failure(Duplicate());
        }
    }

    /// <summary>
    /// Switches a connection on: the county's flag is on, its agreement is current and complete,
    /// and the one switching it on isn't whoever last changed it.
    /// </summary>
    public async Task<Result> EnableAsync(Guid id, UserId actor, CancellationToken cancellationToken = default)
    {
        if (!await IsOnAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result.Failure(Off());
        }

        DateOnly today = Today;
        Guid by = actor.Value;
        DateTimeOffset now = clock.StoredNow();
        try
        {
            return await db.InTransactionAsync(async ct =>
            {
                if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
                {
                    return Result.Failure(NotFound());
                }

                if (row.IsEnabled)
                {
                    return Result.Failure(Error.Conflict("district.already_on", "That connection is already switched on."));
                }

                if (row.UpdatedBy == by)
                {
                    return Result.Failure(Error.Forbidden("district.own", "You made the last change to this connection, so someone else has to check it and switch it on."));
                }

                if (StillNeeds(row, today).Count > 0)
                {
                    return Result.Failure(NotReady());
                }

                await db.Database.ExecuteSqlAsync(
                    $"""
                     update integration.district_connection
                        set is_enabled = true, enabled_at = {now}, enabled_by = {by}, switched_off_at = null, switched_off_reason = null
                      where id = {id}
                     """, ct).ConfigureAwait(false);
                await AuditAsync(Enabled, id, actor, ct).ConfigureAwait(false);
                if (DistrictProviders.Syncs(row.Provider))
                {
                    // Its nightly sync, from tonight.
                    await RosterSync.BookNightlyAsync(db, tenant.TenantId, id, RosterSyncHandler.NextRun(clock.UtcNow, tenant.TimeZone), ct).ConfigureAwait(false);
                }

                return Result.Success();
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            // The database judges the agreement by its own date, which can be a day ahead of the county's late in the evening.
            return Result.Failure(NotReady());
        }
    }

    /// <summary>Switches a connection off. Always allowed, whatever the county's flag says.</summary>
    public Task<Result> DisableAsync(Guid id, UserId actor, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        string reason = DistrictSwitchedOff.Organiser;
        return db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct, forUpdate: true).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (!row.IsEnabled)
            {
                return Result.Success();
            }

            await db.Database.ExecuteSqlAsync(
                $"""
                 update integration.district_connection
                    set is_enabled = false, switched_off_at = {now}, switched_off_reason = {reason}
                  where id = {id}
                 """, ct).ConfigureAwait(false);
            await AuditAsync(Disabled, id, actor, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);
    }

    /// <summary>
    /// Switches every connection off, each audited: what turning the county's flag off does, so
    /// turning it on again brings none back without someone switching it on. Returns how many.
    /// </summary>
    public Task<int> SwitchAllOffAsync(UserId actor, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        string reason = DistrictSwitchedOff.Organiser;
        return db.InTransactionAsync(async ct =>
        {
            List<Guid> on = await db.Database.SqlQuery<Guid>(
                    $"select id as \"Value\" from integration.district_connection where is_enabled for update")
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (Guid id in on)
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                     update integration.district_connection
                        set is_enabled = false, switched_off_at = {now}, switched_off_reason = {reason}
                      where id = {id}
                     """, ct).ConfigureAwait(false);
                await AuditAsync(Disabled, id, actor, ct, [("county_switched_off", "true")]).ConfigureAwait(false);
            }

            return on.Count;
        }, cancellationToken);
    }

    /// <summary>
    /// Switches off every connection whose agreement has run out by <paramref name="today"/>, each
    /// audited; returns them (the night's sweep tells the county's organisers). Runs whatever the
    /// county's flag says.
    /// </summary>
    public Task<IReadOnlyList<DistrictConnectionRow>> SwitchOffLapsedAsync(DateOnly today, CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = clock.StoredNow();
        string reason = DistrictSwitchedOff.AgreementLapsed;
        return db.InTransactionAsync<IReadOnlyList<DistrictConnectionRow>>(async ct =>
        {
            List<DistrictConnectionRow> lapsed = await db.Database.SqlQueryRaw<DistrictConnectionRow>(
                Columns + " where is_enabled and dpa_expires_on <= {0} for update", today).ToListAsync(ct).ConfigureAwait(false);
            foreach (DistrictConnectionRow row in lapsed)
            {
                Guid id = row.Id;
                await db.Database.ExecuteSqlAsync(
                    $"""
                     update integration.district_connection
                        set is_enabled = false, switched_off_at = {now}, switched_off_reason = {reason}
                      where id = {id}
                     """, ct).ConfigureAwait(false);
                await AuditAsync(Lapsed, id, null, ct, [("expired_on", row.AgreementExpiresOn!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))])
                    .ConfigureAwait(false);
            }

            return lapsed;
        }, cancellationToken);
    }

    /// <summary>The connections on whose agreement runs out after <paramref name="today"/> and by <paramref name="horizon"/>.</summary>
    public Task<IReadOnlyList<DistrictConnectionRow>> ExpiringAsync(DateOnly today, DateOnly horizon, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<DistrictConnectionRow>>(async ct =>
            await db.Database.SqlQueryRaw<DistrictConnectionRow>(
                    Columns + " where is_enabled and dpa_expires_on > {0} and dpa_expires_on <= {1} order by dpa_expires_on, id", today, horizon)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    /// <summary>
    /// Asks for a OneRoster connection that's on to sync now (D160): booked for the worker, which
    /// records the run. One already waiting absorbs the request.
    /// </summary>
    public async Task<Result> RequestSyncAsync(Guid id, UserId actor, CancellationToken cancellationToken = default)
    {
        if (!await IsOnAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result.Failure(Off());
        }

        return await db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (!row.IsEnabled)
            {
                return Result.Failure(Error.Conflict("district.sync_off", "Switch the connection on before it syncs."));
            }

            if (SyncNeeds(row).Count > 0)
            {
                return Result.Failure(Error.Validation("district.sync_not_ready",
                    "Before it can sync, it needs to be a OneRoster, Ed-Fi or SFTP files connection with an address, a name for its credentials in the vault, an Ed-Fi API Profile if it's Ed-Fi, and the student's id, first and last name and a guardian's email among its fields."));
            }

            await RosterSync.BookNowAsync(db, tenant.TenantId, id, actor.Value, ct).ConfigureAwait(false);
            await AuditAsync(SyncRequested, id, actor, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks for everything a connection holds about students to be removed (D161): the students
    /// it remembers, and the grades and schools it filled in, put back to the family's own. Only
    /// for a connection that's off, so a sync can't add it straight back; always allowed, whatever
    /// the county's flag says, like switching off. Booked for the worker; audited.
    /// </summary>
    public Task<Result> RequestPurgeAsync(Guid id, UserId actor, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync(async ct =>
        {
            if (await RowAsync(id, ct).ConfigureAwait(false) is not { } row)
            {
                return Result.Failure(NotFound());
            }

            if (row.IsEnabled)
            {
                return Result.Failure(Error.Conflict("district.purge_on", "Switch the connection off before its data is removed."));
            }

            await DistrictDataRetention.BookPurgeAsync(db, tenant.TenantId, id, actor.Value, ct).ConfigureAwait(false);
            await AuditAsync(PurgeRequested, id, actor, ct).ConfigureAwait(false);
            return Result.Success();
        }, cancellationToken);

    /// <summary>Whether the connection is still on, for a sync part-way through (D161).</summary>
    internal Task<bool> StillOnAsync(Guid id, CancellationToken cancellationToken) =>
        db.InTransactionAsync(ct => db.Database.SqlQuery<int>(
                $"select 1 as \"Value\" from integration.district_connection where id = {id} and is_enabled")
            .AnyAsync(ct), cancellationToken);

    /// <summary>A connection's most recent sync runs, newest first.</summary>
    public Task<IReadOnlyList<RosterRunView>> RunsAsync(Guid id, int limit = 10, CancellationToken cancellationToken = default) =>
        db.InTransactionAsync<IReadOnlyList<RosterRunView>>(async ct =>
            await db.Database.SqlQuery<RosterRunView>(
                    $"""
                     select id as "Id", started_at as "StartedAt", completed_at as "CompletedAt", state as "State", requested_by as "RequestedBy",
                            records_read as "Read", records_matched as "Matched", records_unmatched as "Unmatched",
                            records_ambiguous as "Ambiguous", records_inactive as "Inactive", records_applied as "Applied",
                            fields_dropped as "FieldsDropped", error as "Error"
                       from integration.roster_sync_run where connection_id = {id}
                      order by started_at desc, id desc limit {limit}
                     """)
                .ToListAsync(ct).ConfigureAwait(false), cancellationToken);

    /// <summary>The connection, for the sync, inside the caller's transaction.</summary>
    internal Task<DistrictConnectionRow?> RowForSyncAsync(Guid id, CancellationToken ct) => RowAsync(id, ct);

    /// <summary>What a sync still needs (D160), whether or not the connection is on.</summary>
    public static IReadOnlyList<string> SyncNeeds(DistrictConnectionRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        List<string> needs = [];
        if (!DistrictProviders.Syncs(row.Provider))
        {
            needs.Add(SyncReadiness.Provider);
            return needs;
        }

        if (string.IsNullOrWhiteSpace(row.BaseUrl))
        {
            needs.Add(SyncReadiness.Address);
        }

        if (string.IsNullOrWhiteSpace(row.CredentialRef))
        {
            needs.Add(SyncReadiness.Credentials);
        }

        if (row.Provider == DistrictProviders.EdFi && string.IsNullOrWhiteSpace(row.ApiProfile))
        {
            needs.Add(SyncReadiness.Profile);
        }

        if (!SyncReadiness.MatchingElements.All(e => row.DataElements.Contains(e, StringComparer.Ordinal)))
        {
            needs.Add(SyncReadiness.Matching);
        }

        return needs;
    }

    /// <summary>What switching a connection on still needs, judged on the county's <paramref name="today"/>.</summary>
    public static IReadOnlyList<string> StillNeeds(DistrictConnectionRow row, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(row);
        List<string> needs = [];
        if (string.IsNullOrWhiteSpace(row.AgreementReference))
        {
            needs.Add(DistrictReadiness.Reference);
        }

        if (row.AgreementSignedOn is null)
        {
            needs.Add(DistrictReadiness.SignedOn);
        }

        if (row.AgreementExpiresOn is { } expires && expires <= today)
        {
            needs.Add(DistrictReadiness.Expired);
        }

        if (string.IsNullOrWhiteSpace(row.Purpose))
        {
            needs.Add(DistrictReadiness.Purpose);
        }

        if (row.DataElements.Length == 0)
        {
            needs.Add(DistrictReadiness.Elements);
        }

        if (string.IsNullOrWhiteSpace(row.PrivacyContactEmail))
        {
            needs.Add(DistrictReadiness.Contact);
        }

        if (row.Provider == DistrictProviders.CsvSftp && string.IsNullOrWhiteSpace(row.HostKey))
        {
            needs.Add(DistrictReadiness.HostKey);
        }

        return needs;
    }

    private sealed record Checked(
        string Provider, Guid? DistrictId, string Name, string? BaseUrl, string? Purpose, string[] Elements,
        string? Reference, DateOnly? SignedOn, DateOnly? ExpiresOn, string? CredentialRef, string? ContactName, string? ContactEmail,
        string? ApiProfile, string? HostKey);

    private async Task<Result<Checked>> CheckAsync(DistrictConnectionInput input, CancellationToken ct)
    {
        static Result<Checked> No(string code, string message, IReadOnlyDictionary<string, object>? arguments = null) =>
            Result<Checked>.Failure(Error.Validation(code, message, arguments: arguments));

        if (input.Provider is not { } provider || !DistrictProviders.All.Contains(provider, StringComparer.Ordinal))
        {
            return No("district.provider", "Choose where the district's data would come from.");
        }

        if (input.DistrictId is { } districtId && !(await DistrictNamesAsync(ct).ConfigureAwait(false)).ContainsKey(districtId))
        {
            return No("district.district", "Choose one of the county's school districts.");
        }

        if (input.Name?.Trim() is not { Length: > 0 and <= MaxName } name)
        {
            return No("district.name", "Give the connection a name, up to 120 characters.");
        }

        string? baseUrl = input.BaseUrl?.Trim() is { Length: > 0 } u ? u : null;
        if (baseUrl is not null && !AcceptableAddress(baseUrl, provider))
        {
            return provider == DistrictProviders.CsvSftp
                ? No("district.address_sftp", "Give the district's file server as sftp://host/folder, with no user name or password in it.")
                : No("district.address", "Give the district's address as https://..., with no user name, password or query in it.");
        }

        string? purpose = input.Purpose?.Trim() is { Length: > 0 } p ? p : null;
        if (purpose is not null && purpose.Length is < MinPurpose or > MaxPurpose)
        {
            return No("district.purpose", $"Say what the district's data is for in a sentence or more: {MinPurpose} to {MaxPurpose} characters.",
                new Dictionary<string, object>(StringComparer.Ordinal) { ["min"] = MinPurpose, ["max"] = MaxPurpose });
        }

        string[] given = [.. (input.DataElements ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim())];
        if (given.Any(e => !DistrictDataElements.All.Contains(e, StringComparer.Ordinal)))
        {
            return No("district.elements", "Choose the fields from the list.");
        }

        string[] elements = [.. DistrictDataElements.All.Where(e => given.Contains(e, StringComparer.Ordinal))];

        string? reference = input.AgreementReference?.Trim() is { Length: > 0 } r ? r : null;
        if (reference is { Length: > MaxReference })
        {
            return No("district.reference", "The agreement's reference can be up to 200 characters.");
        }

        DateOnly today = Today;
        if (input.AgreementSignedOn is { } signed && signed > today)
        {
            return No("district.signed", "The agreement can't have been signed after today.");
        }

        if (input.AgreementExpiresOn is { } expires && input.AgreementSignedOn is { } from && expires <= from)
        {
            return No("district.expires", "The agreement has to run out after the day it was signed.");
        }

        string? credentialRef = input.CredentialRef?.Trim() is { Length: > 0 } cr ? cr : null;
        if (credentialRef is not null && !AcceptableCredentialRef(credentialRef))
        {
            return No("district.credential_ref", "Give the name the credentials are kept under in the vault: lower-case letters, digits, dots, dashes and underscores, up to 80. Never the secret itself.");
        }

        string? contactName = input.PrivacyContactName?.Trim() is { Length: > 0 } cn ? cn : null;
        string? contactEmail = input.PrivacyContactEmail?.Trim() is { Length: > 0 } ce ? ce : null;
        if ((contactName is null) != (contactEmail is null) || contactName is { Length: > MaxContactName }
            || (contactEmail is not null && !AcceptableEmail(contactEmail)))
        {
            return No("district.contact", "Give the name and email of the person at the district who is told of a breach, or neither for now.");
        }

        string? profile = input.ApiProfile?.Trim() is { Length: > 0 } ap ? ap : null;
        if (profile is not null && (provider != DistrictProviders.EdFi || !AcceptableApiProfile(profile)))
        {
            return No("district.api_profile", "Only an Ed-Fi connection has an API Profile: its name, in letters, digits, dots, dashes and underscores, up to 100.");
        }

        string? hostKey = null;
        if (input.HostKey?.Trim() is { Length: > 0 } hk
            && (provider != DistrictProviders.CsvSftp || (hostKey = OneRoster.HostKeys.Normalise(hk)) is null))
        {
            return No("district.host_key", "Only a connection for files over SFTP has a host key: its SHA-256 fingerprint, as ssh-keygen -l prints it, like SHA256: and 43 letters, digits, + and /.");
        }

        return Result<Checked>.Success(new Checked(
            provider, input.DistrictId, name, baseUrl, purpose, elements, reference, input.AgreementSignedOn, input.AgreementExpiresOn, credentialRef,
            contactName, contactEmail, profile, hostKey));
    }

    /// <summary>An address as <c>ck_district_privacy_contact</c> allows: something@somewhere.tld, no spaces.</summary>
    public static bool AcceptableEmail(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int at = value.IndexOf('@', StringComparison.Ordinal);
        return value.Length <= MaxContactEmail && at > 0 && at == value.LastIndexOf('@')
               && !value.Any(char.IsWhiteSpace)
               && value.IndexOf('.', at + 2) is int dot && dot > at + 1 && dot < value.Length - 1;
    }

    /// <summary>An Ed-Fi API Profile's name as <c>ck_district_api_profile</c> allows (D166).</summary>
    public static bool AcceptableApiProfile(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length is > 0 and <= MaxApiProfile
               && char.IsAsciiLetterOrDigit(value[0])
               && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');
    }

    /// <summary>A vault reference as <c>ck_district_credential_ref</c> allows: a name, not a secret.</summary>
    public static bool AcceptableCredentialRef(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length is > 0 and <= MaxCredentialRef
               && value[0] is (>= 'a' and <= 'z') or (>= '0' and <= '9')
               && value.All(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-');
    }

    /// <summary>
    /// An address the connector could use without carrying a secret: https for the APIs, sftp for a
    /// file drop; no user name or password (credentials live in the vault), and no query or fragment.
    /// </summary>
    public static bool AcceptableAddress(string address, string provider)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Length > MaxBaseUrl || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        string scheme = provider == DistrictProviders.CsvSftp ? "sftp" : Uri.UriSchemeHttps;
        return uri.Scheme == scheme && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
               && uri.Host.Length > 0 && !address.Contains('@', StringComparison.Ordinal);
    }

    private static bool Same(DistrictConnectionRow row, Checked c) =>
        SameTerms(row, c) && row.PrivacyContactName == c.ContactName && row.PrivacyContactEmail == c.ContactEmail;

    private static bool SameTerms(DistrictConnectionRow row, Checked c) =>
        row.Provider == c.Provider && row.DistrictId == c.DistrictId && row.Name == c.Name && row.BaseUrl == c.BaseUrl
        && row.Purpose == c.Purpose && row.DataElements.SequenceEqual(c.Elements, StringComparer.Ordinal)
        && row.AgreementReference == c.Reference && row.AgreementSignedOn == c.SignedOn && row.AgreementExpiresOn == c.ExpiresOn
        && row.CredentialRef == c.CredentialRef && row.ApiProfile == c.ApiProfile && row.HostKey == c.HostKey;

    private async Task<bool> TakenAsync(Checked c, Guid? except, CancellationToken ct)
    {
        Guid none = except ?? Guid.Empty;
        Guid? district = c.DistrictId;
        string provider = c.Provider;
        return await db.Database.SqlQuery<int>(
                $"""
                 select 1 as "Value" from integration.district_connection
                  where provider = {provider} and district_id is not distinct from {district} and id <> {none}
                 """)
            .AnyAsync(ct).ConfigureAwait(false);
    }

    private Task<DistrictConnectionRow?> RowAsync(Guid id, CancellationToken ct, bool forUpdate = false) =>
        db.Database.SqlQueryRaw<DistrictConnectionRow>(forUpdate ? Columns + " where id = {0} for update" : Columns + " where id = {0}", id).FirstOrDefaultAsync(ct);

    private async Task<Dictionary<Guid, string>> DistrictNamesAsync(CancellationToken ct) =>
        (await geography.GetSchoolDistrictsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id, d => d.Name);

    private static DistrictConnectionView View(DistrictConnectionRow r, Dictionary<Guid, string> districts, DateOnly today) =>
        new(r.Id, r.Provider, r.DistrictId, r.DistrictId is { } d ? districts.GetValueOrDefault(d) : null, r.Name, r.BaseUrl, r.Purpose, r.DataElements,
            r.AgreementReference, r.AgreementSignedOn, r.AgreementExpiresOn, r.IsEnabled, r.EnabledAt, r.EnabledBy, r.UpdatedBy, r.UpdatedAt,
            r.SwitchedOffAt, r.SwitchedOffReason, r.CreatedAt, StillNeeds(r, today), r.CredentialRef, r.LastSyncAt, r.LastSyncState, SyncNeeds(r),
            r.DataPurgedAt, r.Remembered, r.PrivacyContactName, r.PrivacyContactEmail, r.ApiProfile, r.HostKey);

    private static Error Off() =>
        Error.Conflict("district.off", "District connections are switched off for the county: none can be made, changed or switched on.");

    private static Error NotFound() => Error.NotFound("district.not_found", "There's no such district connection.");

    private static Error Duplicate() =>
        Error.Conflict("district.duplicate", "There's already a connection of that kind for that district.");

    private static Error NotReady() =>
        Error.Validation("district.not_ready",
            "Before it can be switched on, it needs the agreement's reference and the day it was signed, an agreement that hasn't run out, a purpose, at least one field, the district's privacy contact, and for files over SFTP the server's host key.");

    private Task AuditAsync(string action, Guid id, UserId? actor, CancellationToken ct, params (string Key, string Value)[] detail) =>
        audit.RecordInTransactionAsync(db, new AuditAccess
        {
            Action = action,
            ActorId = actor,
            SubjectKind = "district_connection",
            SubjectIds = [id],
            Detail = detail.Length == 0 ? null : detail.ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal),
        }, ct);
}
