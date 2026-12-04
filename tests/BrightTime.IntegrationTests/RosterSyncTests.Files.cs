using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.OneRoster;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// OneRoster files over SFTP (D170), from a file drop faked in memory, over the same households as
/// the API's tests. The newest zip is read as OneRoster 1.2 (roles in <c>roles.csv</c>) or 1.1
/// (a <c>role</c> column), matched as the API's records are, and only what the agreement allows is
/// used: a column with a value the sync doesn't use is named, as is a file about people it doesn't
/// read. A file over a week old, a delta, a broken file or a server that isn't the district's fails
/// the run with a code. A connection for files can't be switched on without its server's host key,
/// and changing the key switches it off.
/// </summary>
public sealed partial class RosterSyncTests
{
    private const string Folder = "sftp://files.kcsd.example.org/roster";

    private const string SftpSecret =
        """{"username": "brighttime", "private_key": "-----BEGIN OPENSSH PRIVATE KEY-----\nnot-a-real-key\n-----END OPENSSH PRIVATE KEY-----"}""";

    private static readonly string HostKey = "SHA256:" + Convert.ToBase64String(SHA256.HashData("kcsd-files"u8)).TrimEnd('=');

    private static readonly string OtherHostKey = "SHA256:" + Convert.ToBase64String(SHA256.HashData("someone-else"u8)).TrimEnd('=');

    [Fact]
    public async Task A_districts_newest_files_are_read_from_its_drop_and_matched_as_the_APIs_records_are()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything, DistrictProviders.CsvSftp, address: Folder, hostKey: HostKey);
        using NoDistrict api = new();
        FakeDrop drop = new(Export12(w));
        await using ServiceProvider worker = Worker(w.Tenant, api, withSecret: true, files: drop, secret: SftpSecret);

        RosterRunView run = (await RunAsync(worker, w))!;
        run.State.ShouldBe("succeeded", run.Error);
        run.Read.ShouldBe(5);
        run.Matched.ShouldBe(1, "José, through his mother's confirmed address and his day of birth");
        run.Unmatched.ShouldBe(2, "Ana's day of birth differs; Lee's guardian never confirmed her address");
        run.Ambiguous.ShouldBe(1, "two Kim Chens and no day of birth to tell them apart");
        run.Inactive.ShouldBe(1, "the José marked to be deleted");
        run.Applied.ShouldBe(1);
        run.FieldsDropped.ShouldBe(
            ["demographics.sex", "enrollments", "guardians.familyName", "guardians.givenName", "guardians.phone", "others.teacher",
             "students.identifier", "students.username"],
            "what carried a value the sync doesn't use, the teacher's row, and the file of class enrolments: named, and dropped");

        // It asked the district's server, as the connection says, for its newest file.
        drop.Asked.ShouldHaveSingleItem().ShouldBe((Folder, "brighttime", HostKey));

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null, "select grade::text || ':' || school_id::text from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe($"7:{w.MiddleSchool}", "grade 07, and the school of his primary student role, matched by its NCES id");
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(1);
        (await Sql.ScalarAsync<string>(check, null, "select last_sync_state from integration.district_connection where id = @c", [("c", w.Connection)]))
            .ShouldBe("succeeded");
    }

    [Fact]
    public async Task A_OneRoster_1_1_export_is_read_through_its_role_column_and_only_the_agreements_fields_are_used()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(SyncReadiness.MatchingElements, DistrictProviders.CsvSftp, address: Folder, hostKey: HostKey);
        using NoDistrict api = new();
        FakeDrop drop = new(Export11(w));
        await using ServiceProvider worker = Worker(w.Tenant, api, withSecret: true, files: drop, secret: SftpSecret);

        RosterRunView run = (await RunAsync(worker, w))!;
        run.State.ShouldBe("succeeded", run.Error);
        run.Matched.ShouldBe(1, "Ana, the only Ana in her mother's household");
        run.Ambiguous.ShouldBe(3, "without enrolment status the José who left is another José; and the Kims");
        run.Inactive.ShouldBe(0);
        run.Applied.ShouldBe(0, "neither grade nor school is allowed");
        run.FieldsDropped.ShouldBe(["demographics", "guardians.agentSourcedIds", "guardians.orgSourcedIds", "students.grades", "students.orgSourcedIds"],
            "grades and schools aren't allowed, a guardian's children and schools aren't used, and days of birth aren't allowed, so the demographics file isn't read at all");
    }

    [Fact]
    public async Task Old_delta_or_broken_files_and_a_server_that_isnt_the_districts_fail_the_run_with_a_code()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything, DistrictProviders.CsvSftp, address: Folder, hostKey: HostKey);
        using NoDistrict api = new();
        Dictionary<string, string> good = Export12(w);

        (string Why, FakeDrop Drop, string Code)[] cases =
        [
            ("over a week old", new FakeDrop(good) { Age = TimeSpan.FromDays(9) }, RosterFileErrors.Stale),
            ("a delta", new FakeDrop(With(good, "manifest.csv", Manifest("1.2", users: "delta"))), RosterFileErrors.Delta),
            ("no manifest", new FakeDrop(Without(good, "manifest.csv")), RosterFileErrors.Manifest),
            ("no users", new FakeDrop(Without(good, "users.csv")), RosterFileErrors.NoUsers),
            ("a quote out of place", new FakeDrop(With(good, "users.csv", good["users.csv"] + "s-x,,,,a\"b,,Al,Ng\n")), RosterFileErrors.Quoting),
            ("users without names", new FakeDrop(With(good, "users.csv", "sourcedId,email\nu-1,a@example.org\n")), RosterFileErrors.Columns),
            ("not a zip", new FakeDrop(good) { Raw = "PK not really"u8.ToArray() }, RosterFileErrors.NotZip),
            ("someone else's server", new FakeDrop(good) { Throws = RosterFileErrors.HostKey }, RosterFileErrors.HostKey),
        ];
        foreach ((string why, FakeDrop drop, string code) in cases)
        {
            await using ServiceProvider worker = Worker(w.Tenant, api, withSecret: true, files: drop, secret: SftpSecret);
            RosterRunView run = (await RunAsync(worker, w))!;
            run.State.ShouldBe("failed", why);
            run.Error.ShouldBe(code, why);
            run.Matched.ShouldBe(0, why);
        }

        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(0, "nothing was changed");

        // The vault has an OAuth client's secret under the name, not a user name and key.
        await using (ServiceProvider worker = Worker(w.Tenant, api, withSecret: true, files: new FakeDrop(good)))
        {
            (await RunAsync(worker, w))!.Error.ShouldBe(RosterFileErrors.Credentials);
        }

        // SSH.NET itself, against a port nothing listens on.
        RosterFileException unreachable = await Should.ThrowAsync<RosterFileException>(() =>
            new SftpRosterDrop(NullLogger<SftpRosterDrop>.Instance).FetchNewestAsync(
                new Uri("sftp://127.0.0.1:9/roster"), SftpCredentials.TryParse("""{"username": "u", "password": "p"}""")!, HostKey, Ct));
        unreachable.Message.ShouldBe(RosterFileErrors.Unreachable);
    }

    [Fact]
    public async Task A_connection_for_files_needs_its_servers_host_key_and_changing_it_switches_the_connection_off()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything, DistrictProviders.CsvSftp, address: Folder, hostKey: HostKey);
        using NoDistrict api = new();
        await using ServiceProvider worker = Worker(w.Tenant, api, withSecret: true, files: new FakeDrop([]), secret: SftpSecret);
        UserId organiser = new(w.Organiser);

        await using (AsyncServiceScope scope = Scope(worker, w.Tenant))
        {
            DistrictConnections store = scope.ServiceProvider.GetRequiredService<DistrictConnections>();
            DistrictConnectionView view = (await store.FindAsync(w.Connection, Ct))!;
            view.HostKey.ShouldBe(HostKey);
            view.SyncNeeds.ShouldBeEmpty("it syncs");

            // A new key, pasted as ssh-keygen prints it but in lower case and padded, is kept as the fingerprint, and switches it off.
            string pasted = "sha256:" + OtherHostKey["SHA256:".Length..] + "=";
            (await store.SaveAsync(w.Connection, Input(view, pasted), organiser, Ct)).IsSuccess.ShouldBeTrue();
            DistrictConnectionView changed = (await store.FindAsync(w.Connection, Ct))!;
            changed.HostKey.ShouldBe(OtherHostKey);
            changed.IsEnabled.ShouldBeFalse();
            changed.SwitchedOffReason.ShouldBe(DistrictSwitchedOff.Changed);

            // Without a key it can't be switched on, by anyone.
            (await store.SaveAsync(w.Connection, Input(changed, null), organiser, Ct)).IsSuccess.ShouldBeTrue();
            DistrictConnectionView keyless = (await store.FindAsync(w.Connection, Ct))!;
            keyless.StillNeeds.ShouldBe([DistrictReadiness.HostKey]);
            Result on = await store.EnableAsync(w.Connection, new UserId(UuidV7.NewId()), Ct);
            on.Error!.Code.ShouldBe("district.not_ready");

            // Only a connection for files has one, and it has to be a SHA-256 fingerprint.
            (await store.SaveAsync(w.Connection, Input(keyless, "SHA256:not-a-fingerprint"), organiser, Ct)).Error!.Code.ShouldBe("district.host_key");
            (await store.SaveAsync(w.Connection,
                    Input(keyless, HostKey) with { Provider = DistrictProviders.OneRoster, BaseUrl = "https://roster.kcsd.example.org/ims/oneroster/rostering/v1p2" },
                    organiser, Ct))
                .Error!.Code.ShouldBe("district.host_key");
        }

        HostKeys.Normalise(" " + HostKey + " ").ShouldBe(HostKey);
        HostKeys.Normalise(HostKey["SHA256:".Length..]).ShouldBe(HostKey, "the prefix is optional");
        HostKeys.Normalise("SHA256:" + new string('A', 42)).ShouldBeNull();
        HostKeys.Normalise("MD5:16:27:ac:a5:76:28:2d:36:63:1b:56:4d:eb:df:a6:48").ShouldBeNull();
        HostKeys.Matches(HostKey, HostKey["SHA256:".Length..]).ShouldBeTrue("SSH.NET gives the fingerprint without its prefix");
        HostKeys.Matches(HostKey, OtherHostKey["SHA256:".Length..]).ShouldBeFalse();
        HostKeys.Matches(HostKey, null).ShouldBeFalse();

        SftpCredentials.TryParse(SftpSecret)!.UserName.ShouldBe("brighttime");
        SftpCredentials.TryParse(SftpSecret)!.ToString().ShouldNotContain("PRIVATE KEY", Case.Insensitive, "a key is never printed");
        SftpCredentials.TryParse("""{"username": "brighttime"}""").ShouldBeNull("neither a key nor a password");
        SftpCredentials.TryParse(Secret).ShouldBeNull("an OAuth client isn't a user name and key");

        // The schema holds it too.
        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Should.ThrowAsync<PostgresException>(() => Sql.ExecAsync(check, null,
                "update integration.district_connection set is_enabled = true, enabled_at = now(), enabled_by = gen_random_uuid() where id = @c",
                [("c", w.Connection)])))
            .ConstraintName.ShouldBe("ck_district_enabled_needs_host_key");
        (await Should.ThrowAsync<PostgresException>(() => Sql.ExecAsync(check, null,
                "update integration.district_connection set provider = 'oneroster', host_key = @k where id = @c", [("c", w.Connection), ("k", HostKey)])))
            .ConstraintName.ShouldBe("ck_district_host_key");
    }

    private static DistrictConnectionInput Input(DistrictConnectionView v, string? hostKey) =>
        new(v.Provider, v.DistrictId, v.Name, v.BaseUrl, v.Purpose, v.DataElements, v.AgreementReference, v.AgreementSignedOn, v.AgreementExpiresOn,
            v.CredentialRef, v.PrivacyContactName, v.PrivacyContactEmail, v.ApiProfile, hostKey);

    private static string Manifest(string version, string users = "bulk") =>
        $"""
         propertyName,value
         manifest.version,1.0
         oneroster.version,{version}
         file.users,{users}
         file.roles,bulk
         file.demographics,bulk
         file.orgs,bulk
         file.enrollments,bulk

         """.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>A OneRoster 1.2 bulk export of the same households as the API's tests.</summary>
    private static Dictionary<string, string> Export12(World w) => new(StringComparer.Ordinal)
    {
        ["manifest.csv"] = Manifest("1.2"),
        ["users.csv"] =
            "sourcedId,status,dateLastModified,enabledUser,username,userIds,givenName,familyName,middleName,identifier,email,sms,phone,agentSourcedIds,grades,password,userMasterIdentifier,resourceSourcedIds,preferredGivenName,preferredMiddleName,preferredFamilyName,primaryOrgSourcedId,pronouns\n"
            + "s-jose,,2026-11-30,true,jose.o,,Jose,Ortiz,,NY-100001,,,,u-maria,07,,,,,,,,\n"
            + "s-ana,,2026-11-30,true,ana.o,,Ana,Ortiz,,,,,,u-maria,04,,,,,,,org-ms,\n"
            + "s-lee,,2026-11-30,true,lee.p,,Lee,Park,,,,,,u-lee,06,,,,,,,org-ms,\n"
            + "s-kim,,2026-11-30,true,kim.c,,Kim,Chen,,,,,,u-chen,08,,,,,,,org-ms,\n"
            + "s-gone,tobedeleted,2026-11-30,false,jose.o2,,Jose,Ortiz,,,,,,u-maria,07,,,,,,,org-ms,\n"
            + $"u-maria,,2026-11-30,true,,,María,Ortiz,,,{w.MotherEmail.ToUpperInvariant()},,555-0100,,,,,,,,,,\n"
            + $"u-lee,,2026-11-30,true,,,Mi-rae,Park,,,{w.UnconfirmedEmail},,,,,,,,,,,,\n"
            + $"u-chen,,2026-11-30,true,,,Wei,Chen,,,{w.TwinsEmail},,,,,,,,,,,,\n"
            + $"u-teacher,,2026-11-30,true,,,Sam,Lopez,,,{w.MotherEmail},,,,,,,,,,,,\n",
        ["roles.csv"] =
            "sourcedId,status,dateLastModified,roleType,role,beginDate,endDate,orgSourcedId,userProfileSourcedId,userSourcedId\n"
            + "r-1,,2026-11-30,secondary,student,,,org-other,,s-jose\n"
            + "r-2,,2026-11-30,primary,student,,,org-ms,,s-jose\n"
            + "r-3,,2026-11-30,primary,student,,,org-ms,,s-ana\n"
            + "r-4,,2026-11-30,primary,student,,,org-ms,,s-lee\n"
            + "r-5,,2026-11-30,primary,student,,,org-ms,,s-kim\n"
            + "r-6,,2026-11-30,primary,student,,,org-ms,,s-gone\n"
            + "r-7,,2026-11-30,primary,parent,,,org-ms,,u-maria\n"
            + "r-8,,2026-11-30,primary,guardian,,,org-ms,,u-lee\n"
            + "r-9,,2026-11-30,primary,parent,,,org-ms,,u-chen\n"
            + "r-10,,2026-11-30,primary,teacher,,,org-ms,,u-teacher\n",
        ["demographics.csv"] =
            "sourcedId,status,dateLastModified,birthDate,sex,americanIndianOrAlaskaNative\n"
            + "s-jose,,2026-11-30,2013-04-05,male,\n"
            + "s-ana,,2026-11-30,2016-01-02,,\n"
            + "s-lee,,2026-11-30,2014-02-02,,\n",
        ["orgs.csv"] =
            "sourcedId,status,dateLastModified,name,type,identifier,parentSourcedId\n"
            + "org-ms,,2026-11-30,KETTLE MIDDLE,school,360000000001,org-d\n"
            + "org-d,,2026-11-30,Kettle Central,district,,\n",
        ["enrollments.csv"] =
            "sourcedId,status,dateLastModified,classSourcedId,schoolSourcedId,userSourcedId,role,primary,beginDate,endDate\n"
            + "e-1,,2026-11-30,c-1,org-ms,s-jose,student,true,,\n",
    };

    /// <summary>The same in OneRoster 1.1: a role column on each user, and organisations by list.</summary>
    private static Dictionary<string, string> Export11(World w) => new(StringComparer.Ordinal)
    {
        ["manifest.csv"] = Manifest("1.1"),
        ["users.csv"] =
            "﻿sourcedId,status,dateLastModified,enabledUser,orgSourcedIds,role,username,userIds,givenName,familyName,middleName,identifier,email,sms,phone,agentSourcedIds,grades,password\r\n"
            + "s-jose,,2026-11-30,true,org-ms,student,,,Jose,Ortiz,,,,,,u-maria,07,\r\n"
            + "s-ana,,2026-11-30,true,org-ms,student,,,Ana,Ortiz,,,,,,u-maria,04,\r\n"
            + "s-lee,,2026-11-30,true,org-ms,student,,,Lee,Park,,,,,,u-lee,06,\r\n"
            + "s-kim,,2026-11-30,true,org-ms,student,,,Kim,Chen,,,,,,u-chen,08,\r\n"
            + "s-gone,tobedeleted,2026-11-30,false,org-ms,student,,,Jose,Ortiz,,,,,,u-maria,07,\r\n"
            + $"u-maria,,2026-11-30,true,org-ms,parent,,,,,,,{w.MotherEmail},,,\"s-jose,s-ana\",,\r\n"
            + $"u-lee,,2026-11-30,true,org-ms,guardian,,,,,,,{w.UnconfirmedEmail},,,,,\r\n"
            + $"u-chen,,2026-11-30,true,org-ms,parent,,,,,,,{w.TwinsEmail},,,,,\r\n",
        ["demographics.csv"] = "sourcedId,status,dateLastModified,birthDate\r\ns-jose,,2026-11-30,2013-04-05\r\n",
    };

    private static Dictionary<string, string> With(Dictionary<string, string> files, string name, string text) =>
        new(files, StringComparer.Ordinal) { [name] = text };

    private static Dictionary<string, string> Without(Dictionary<string, string> files, string name) =>
        files.Where(f => f.Key != name).ToDictionary(StringComparer.Ordinal);

    /// <summary>A district's file drop, in memory: one zip of the files given, as new as <see cref="Age"/> says.</summary>
    private sealed class FakeDrop(Dictionary<string, string> files) : IRosterFileDrop
    {
        public TimeSpan Age { get; init; } = TimeSpan.FromHours(3);

        /// <summary>Bytes to hand back instead of a zip.</summary>
        public byte[]? Raw { get; init; }

        /// <summary>A code to fail with, as the real drop would.</summary>
        public string? Throws { get; init; }

        public List<(string Folder, string UserName, string HostKey)> Asked { get; } = [];

        public async Task<RosterDropFile> FetchNewestAsync(Uri folder, SftpCredentials credentials, string hostKey, CancellationToken cancellationToken)
        {
            Asked.Add((folder.ToString(), credentials.UserName, hostKey));
            if (Throws is { } code)
            {
                throw new RosterFileException(code);
            }

            MemoryStream content = new();
            if (Raw is { } raw)
            {
                await content.WriteAsync(raw, cancellationToken);
            }
            else
            {
                await using ZipArchive zip = new(content, ZipArchiveMode.Create, leaveOpen: true);
                foreach ((string name, string text) in files)
                {
                    await using Stream entry = await zip.CreateEntry(name).OpenAsync(cancellationToken);
                    await entry.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
                }
            }

            content.Position = 0;
            return new RosterDropFile("kcsd-roster-2026-12-03.zip", DateTimeOffset.UtcNow - Age, content);
        }
    }

    /// <summary>No district's API is asked anything when the roster comes as files.</summary>
    private sealed class NoDistrict : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A sync of files called " + request.RequestUri);
    }
}
