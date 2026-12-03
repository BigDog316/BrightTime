using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using BrightTime.Modules.Integrations.Districts;
using BrightTime.Modules.Integrations.EdFi;
using BrightTime.Modules.Integrations.OneRoster;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// The Ed-Fi sync (D166), against an ODS/API faked in memory, over the same households as the
/// OneRoster tests. Every read asks for the connection's API Profile. A student's current school
/// enrolment gives their grade and school; a guardian is a legal guardian or a mother, father,
/// parent or guardian, never another contact; contacts (Data Standard 5) give way to parents
/// (Data Standard 4) where the API has none. Whatever arrives beyond the agreement is named as
/// <c>{resource}.{field}</c>; a profile the district hasn't set up fails the run with a code.
/// </summary>
public sealed partial class RosterSyncTests
{
    private const string EdFiRoot = "https://edfi.kcsd.example.org/api/data/v3";
    private const string Profile = "BrightTime-Roster";

    [Fact]
    public async Task An_EdFi_district_is_read_through_its_profile_and_matched_through_its_guardians()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything, DistrictProviders.EdFi, Profile, EdFiRoot);
        using FakeEdFi district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);

        RosterRunView run = (await RunAsync(worker, w))!;
        run.State.ShouldBe("succeeded", run.Error);
        run.Read.ShouldBe(5);
        run.Matched.ShouldBe(1, "José, through his mother, a legal guardian, and his day of birth");
        run.Unmatched.ShouldBe(3, "Ana's day of birth differs; Lee's guardian never confirmed; Kim's only link is a step-mother who isn't a legal guardian");
        run.Ambiguous.ShouldBe(0);
        run.Inactive.ShouldBe(1, "the José whose enrolment ended");
        run.Applied.ShouldBe(1);
        run.FieldsDropped.ShouldBe(
            ["contacts.firstName", "studentContactAssociations.emergencyContactStatus", "students.sexDescriptor"],
            "beyond the profile's fields: named, and dropped; the resources' ids and versions aren't");

        // Every read asked for the profile, and for nothing else.
        district.Accepts.Keys.Order(StringComparer.Ordinal)
            .ShouldBe(["contacts", "schools", "studentContactAssociations", "studentSchoolAssociations", "students"]);
        district.Accepts["students"].ShouldBe("application/vnd.ed-fi.student.brighttime-roster.readable+json");
        district.Accepts["studentSchoolAssociations"].ShouldBe("application/vnd.ed-fi.studentschoolassociation.brighttime-roster.readable+json");
        district.TokenForms.ShouldHaveSingleItem().ShouldBe("grant_type=client_credentials");

        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        (await Sql.ScalarAsync<string>(check, null, "select grade::text || ':' || school_id::text from enrollment.family_member where id = @m", [("m", w.Jose)]))
            .ShouldBe($"7:{w.MiddleSchool}", "his current enrolment, not last year's or next term's, and the school by its NCES id");
        (await CountAsync("select count(*) from integration.external_identity_map where tenant_id = @t", w.Tenant)).ShouldBe(1);

        // Once the district marks Kim's step-mother a legal guardian, she is a guardian: two Kims, and no day of birth to tell them apart.
        district.KimLegalGuardian = true;
        RosterRunView again = (await RunAsync(worker, w))!;
        again.Ambiguous.ShouldBe(1);
        again.Unmatched.ShouldBe(2);
        again.Applied.ShouldBe(0, "José's grade and school are already filled in");
    }

    [Fact]
    public async Task An_EdFi_district_without_contacts_is_read_through_parents_and_one_without_the_profile_fails()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(SyncReadiness.MatchingElements, DistrictProviders.EdFi, Profile, EdFiRoot);

        using FakeEdFi older = new(w) { DataStandard4 = true };
        await using (ServiceProvider worker = Worker(w.Tenant, older, withSecret: true))
        {
            RosterRunView run = (await RunAsync(worker, w))!;
            run.State.ShouldBe("succeeded", run.Error);
            run.Matched.ShouldBe(1, "Ana, the only Ana in her mother's household");
            run.Ambiguous.ShouldBe(2, "without enrolment status the José who left is another José, and without a day of birth they can't be told apart");
            run.Unmatched.ShouldBe(2);
            run.Applied.ShouldBe(0, "neither grade nor school is allowed");
            string.Join(",", older.Accepts.Keys.Order(StringComparer.Ordinal)).ShouldBe("contacts,parents,studentParentAssociations,students",
                "no enrolments or schools; contacts answered 404, so parents");
            run.FieldsDropped.ShouldBe(["parents.firstName", "studentParentAssociations.emergencyContactStatus", "students.birthDate", "students.sexDescriptor"],
                "a day of birth isn't allowed: sent anyway, named and dropped");
        }

        using FakeEdFi unready = new(w) { ProfileMissing = true };
        await using (ServiceProvider worker = Worker(w.Tenant, unready, withSecret: true))
        {
            RosterRunView run = (await RunAsync(worker, w))!;
            run.State.ShouldBe("failed");
            run.Error.ShouldBe(EdFiErrors.Profile);
            run.Read.ShouldBe(0);
        }

        using FakeEdFi quiet = new(w);
        await using (ServiceProvider worker = Worker(w.Tenant, quiet, withSecret: false))
        {
            (await RunAsync(worker, w))!.Error.ShouldBe(EdFiErrors.Credentials);
        }
    }

    [Fact]
    public async Task An_EdFi_connection_needs_its_profile_to_sync_and_only_EdFi_has_one()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        World w = await SeedAsync(Everything, DistrictProviders.EdFi, apiProfile: null, EdFiRoot);
        using FakeEdFi district = new(w);
        await using ServiceProvider worker = Worker(w.Tenant, district, withSecret: true);

        await using (AsyncServiceScope scope = Scope(worker, w.Tenant))
        {
            DistrictConnectionView view = (await scope.ServiceProvider.GetRequiredService<DistrictConnections>().FindAsync(w.Connection, Ct))!;
            view.SyncNeeds.ShouldBe([SyncReadiness.Profile]);
        }

        (await RunAsync(worker, w)).ShouldBeNull("not ready: nothing runs");
        district.Accepts.ShouldBeEmpty();

        DistrictConnections.AcceptableApiProfile("BrightTime-Roster.v2").ShouldBeTrue();
        DistrictConnections.AcceptableApiProfile("-leading").ShouldBeFalse();
        DistrictConnections.AcceptableApiProfile("has space").ShouldBeFalse();
        DistrictConnections.AcceptableApiProfile(new string('a', 101)).ShouldBeFalse();
        EdFiRoster.GradeOf("uri://ed-fi.org/GradeLevelDescriptor#Kindergarten").ShouldBe((short)0);
        EdFiRoster.GradeOf("uri://ed-fi.org/GradeLevelDescriptor#Preschool/Prekindergarten").ShouldBe((short)-1);
        EdFiRoster.GradeOf("uri://kettle.example.org/GradeLevelDescriptor#Twelfth grade").ShouldBe((short)12);
        EdFiRoster.GradeOf("uri://ed-fi.org/GradeLevelDescriptor#Postsecondary").ShouldBeNull();

        // The schema holds it too: a profile belongs only to an Ed-Fi connection.
        await using NpgsqlConnection check = await Sql.OpenAsync(Cs, Ct);
        PostgresException refused = await Should.ThrowAsync<PostgresException>(() => Sql.ExecAsync(check, null,
            "update integration.district_connection set provider = 'oneroster', api_profile = 'x' where id = @c", [("c", w.Connection)]));
        refused.ConstraintName.ShouldBe("ck_district_api_profile");
    }

    /// <summary>
    /// A district's Ed-Fi ODS/API, in memory: a token endpoint and the roster's resources, one page
    /// each, as bare JSON arrays. It records the media type each resource was asked for, and sends
    /// more than a profile would: a field or two beyond it, and every resource's id and version.
    /// </summary>
    private sealed class FakeEdFi(World w) : HttpMessageHandler
    {
        /// <summary>No contacts: Data Standard 4's parents instead.</summary>
        public bool DataStandard4 { get; init; }

        /// <summary>The district hasn't set the profile up: every read is not acceptable.</summary>
        public bool ProfileMissing { get; init; }

        public bool KimLegalGuardian { get; set; }

        public Dictionary<string, string> Accepts { get; } = new(StringComparer.Ordinal);

        public List<string> TokenForms { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == "auth.kcsd.example.org")
            {
                request.Headers.Authorization!.Scheme.ShouldBe("Basic");
                TokenForms.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return Json(new { access_token = "edfi-t0ken", token_type = "bearer", expires_in = 1800 });
            }

            request.Headers.Authorization!.Parameter.ShouldBe("edfi-t0ken");
            uri.AbsoluteUri.ShouldStartWith(EdFiRoot + "/ed-fi/");
            string resource = uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
            Accepts[resource] = request.Headers.Accept.ToString();
            if (ProfileMissing)
            {
                return new HttpResponseMessage(HttpStatusCode.NotAcceptable) { Content = new StringContent("no such profile: secret detail") };
            }

            if (!uri.Query.Contains("offset=0&", StringComparison.Ordinal))
            {
                return Json(Array.Empty<object>());
            }

            string later = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(60)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string guardianKey = DataStandard4 ? "parentUniqueId" : "contactUniqueId";
            string guardianRef = DataStandard4 ? "parentReference" : "contactReference";
            return resource switch
            {
                "contacts" or "studentContactAssociations" when DataStandard4 => new HttpResponseMessage(HttpStatusCode.NotFound),
                "parents" or "studentParentAssociations" when !DataStandard4 => new HttpResponseMessage(HttpStatusCode.NotFound),
                "students" => Json(new object[]
                {
                    Student("s-jose", "Jose", "Ortiz", "2013-04-05"),
                    Student("s-ana", "Ana", "Ortiz", "2016-01-02"),
                    Student("s-lee", "Lee", "Park", "2014-02-02"),
                    Student("s-kim", "Kim", "Chen", null),
                    Student("s-gone", "Jose", "Ortiz", "2013-04-05"),
                }),
                "studentSchoolAssociations" => Json(new object[]
                {
                    Enrolment("s-jose", "2024-09-04", "Sixth grade", "2025-06-20"),
                    Enrolment("s-jose", "2025-09-03", "Seventh grade", null),
                    Enrolment("s-jose", later, "Eighth grade", null),
                    Enrolment("s-ana", "2025-09-03", "Fourth grade", null),
                    Enrolment("s-lee", "2025-09-03", "Sixth grade", null),
                    Enrolment("s-kim", "2025-09-03", "Eighth grade", null),
                    Enrolment("s-gone", "2024-09-04", "Sixth grade", "2025-06-20"),
                }),
                "contacts" or "parents" => Json(new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["id"] = "9f1c", [guardianKey] = "g-maria", ["firstName"] = "María",
                        ["electronicMails"] = new object[]
                        {
                            new { electronicMailAddress = "maria.work@kettle-employer.example.org", electronicMailTypeDescriptor = "uri://ed-fi.org/ElectronicMailTypeDescriptor#Work" },
                            new { electronicMailAddress = w.MotherEmail.ToUpperInvariant(), electronicMailTypeDescriptor = "uri://ed-fi.org/ElectronicMailTypeDescriptor#Home/Personal" },
                        },
                    },
                    new Dictionary<string, object> { [guardianKey] = "g-lee", ["electronicMails"] = new[] { new { electronicMailAddress = w.UnconfirmedEmail } } },
                    new Dictionary<string, object> { [guardianKey] = "g-chen", ["electronicMails"] = new[] { new { electronicMailAddress = w.TwinsEmail } } },
                }),
                "studentContactAssociations" or "studentParentAssociations" => Json(new object[]
                {
                    Link("s-jose", "g-maria", "Mother", true),
                    Link("s-ana", "g-maria", "Mother", false),
                    Link("s-lee", "g-lee", "Guardian", false),
                    Link("s-kim", "g-chen", "Mother, step", KimLegalGuardian, emergency: true),
                    Link("s-gone", "g-maria", "Mother", true),
                }),
                "schools" => Json(new object[]
                {
                    new
                    {
                        id = "a1", schoolId = 255901001, nameOfInstitution = "KETTLE MIDDLE",
                        addresses = new[] { new { streetNumberName = "1 School Lane", city = "Kettle" } },
                        educationOrganizationIdentificationCodes = new[]
                        {
                            new { educationOrganizationIdentificationSystemDescriptor = "uri://ed-fi.org/EducationOrganizationIdentificationSystemDescriptor#NCES", identificationCode = "360000000001" },
                        },
                    },
                }),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };

            Dictionary<string, object> Link(string student, string guardian, string relation, bool legal, bool emergency = false)
            {
                Dictionary<string, object> link = new(StringComparer.Ordinal)
                {
                    ["id"] = student + guardian,
                    ["_etag"] = "5250168731208835753",
                    ["studentReference"] = new { studentUniqueId = student },
                    [guardianRef] = new Dictionary<string, object> { [guardianKey] = guardian },
                    ["relationDescriptor"] = "uri://ed-fi.org/RelationDescriptor#" + relation,
                    ["legalGuardian"] = legal,
                };
                if (emergency)
                {
                    link["emergencyContactStatus"] = true;
                }

                return link;
            }
        }

        private static Dictionary<string, object> Student(string id, string first, string last, string? birthDate)
        {
            Dictionary<string, object> s = new(StringComparer.Ordinal)
            {
                ["id"] = "r-" + id,
                ["_etag"] = "5250168731208835753",
                ["_lastModifiedDate"] = "2026-11-30T12:00:00Z",
                ["studentUniqueId"] = id,
                ["firstName"] = first,
                ["lastSurname"] = last,
                ["sexDescriptor"] = "uri://ed-fi.org/SexDescriptor#Male",
            };
            if (birthDate is not null)
            {
                s["birthDate"] = birthDate;
            }

            return s;
        }

        private static Dictionary<string, object> Enrolment(string student, string entry, string grade, string? exit)
        {
            Dictionary<string, object> e = new(StringComparer.Ordinal)
            {
                ["id"] = student + entry,
                ["studentReference"] = new { studentUniqueId = student, link = new { rel = "Student", href = "/ed-fi/students/x" } },
                ["schoolReference"] = new { schoolId = 255901001 },
                ["entryDate"] = entry,
                ["entryGradeLevelDescriptor"] = "uri://ed-fi.org/GradeLevelDescriptor#" + grade,
            };
            if (exit is not null)
            {
                e["exitWithdrawDate"] = exit;
            }

            return e;
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
