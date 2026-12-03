using BrightTime.Modules.Identity.Authorization;

namespace BrightTime.Modules.Identity.Tests;

/// <summary>
/// Invariants over the role and permission matrix. These are the ones that
/// would be quiet and serious if they drifted.
/// </summary>
public sealed class RolePermissionTests
{
    [Fact]
    public void No_role_is_seeded_with_a_permission_the_code_does_not_define()
    {
        // A tenant organiser can edit role permission sets, but only from the
        // defined vocabulary. A typo would otherwise seed a claim that grants
        // nothing and fails silently.
        foreach ((string role, IReadOnlyList<string> permissions) in BrightTimeRoles.DefaultPermissions)
        {
            foreach (string permission in permissions)
            {
                Permissions.All.ShouldContain(
                    permission,
                    $"Role '{role}' is seeded with '{permission}', which is not in Permissions.All.");
            }
        }
    }

    [Fact]
    public void The_platform_admin_has_no_access_to_youth_records()
    {
        // Platform administration is tenancy, deployment and incident
        // response. It is not a licence over children's data. Break-glass is a
        // separate, dual-authorised, time-boxed grant that writes an audit
        // event with a mandatory reason.
        IReadOnlyList<string> platformAdmin = BrightTimeRoles.DefaultPermissions[BrightTimeRoles.PlatformAdmin];

        platformAdmin.ShouldNotContain(Permissions.Youth.ReadRecord);
        platformAdmin.ShouldNotContain(Permissions.Youth.ReadSupportNeeds);
    }

    [Fact]
    public void Support_needs_are_reachable_only_by_a_provider_admin()
    {
        // The highest-sensitivity field group in the system: health,
        // disability, IEP/504. Program staff do not get it by default, and it
        // additionally needs a youth-access grant and a family-profile share.
        string[] rolesWithSupportNeeds =
        [
            .. BrightTimeRoles.DefaultPermissions
                .Where(kv => kv.Value.Contains(Permissions.Youth.ReadSupportNeeds, StringComparer.Ordinal))
                .Select(kv => kv.Key),
        ];

        rolesWithSupportNeeds.ShouldBe([BrightTimeRoles.ProviderAdmin]);
    }

    [Fact]
    public void A_child_role_can_browse_and_nothing_else()
    {
        // Everything an under-13 account does beyond browsing is mediated by a
        // guardian, so the role itself carries no write permission.
        IReadOnlyList<string> child = BrightTimeRoles.DefaultPermissions[BrightTimeRoles.Child];

        child.ShouldBe(
            [Permissions.Listings.Search, Permissions.Listings.ViewPublished, Permissions.Organisations.ViewPublic],
            ignoreOrder: true);
    }

    [Fact]
    public void Only_a_network_organiser_can_publish_or_review_a_listing()
    {
        // Provider self-publication is the thing organiser review exists to
        // prevent; a provider submits, an organiser publishes.
        foreach (string permission in new[] { Permissions.Listings.Publish, Permissions.Listings.Review })
        {
            string[] holders =
            [
                .. BrightTimeRoles.DefaultPermissions
                    .Where(kv => kv.Value.Contains(permission, StringComparer.Ordinal))
                    .Select(kv => kv.Key),
            ];

            holders.ShouldBe([BrightTimeRoles.NetworkOrganiser], $"for '{permission}'");
        }
    }

    [Fact]
    public void Only_the_countys_organisers_and_moderators_decide_what_screening_held()
    {
        // docs/plan/04: moderation is county-wide, and nobody of a provider decides on what its
        // own staff wrote to a young person (D114). The platform admin has no youth data, and a
        // held message to a young person is youth data.
        foreach (string permission in new[] { Permissions.Moderation.Triage, Permissions.Moderation.Remove, Permissions.Moderation.SuspendUser })
        {
            string[] holders =
            [
                .. BrightTimeRoles.DefaultPermissions
                    .Where(kv => kv.Value.Contains(permission, StringComparer.Ordinal))
                    .Select(kv => kv.Key),
            ];

            holders.ShouldBe([BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.Moderator], ignoreOrder: true, $"for '{permission}'");
        }
    }

    [Fact]
    public void Spaces_are_for_young_people_over_13_and_providers_staff_and_never_the_platform_admin()
    {
        // docs/plan/04 (D120): Y13 views and posts as a member; C12 neither; PS and PA for their
        // organisation; membership is managed by the organisation's staff. Under-13s are refused by
        // the schema too (set_space_member_minor, ck_youth_capability_under13).
        (string Permission, string[] Roles)[] expected =
        [
            (Permissions.Spaces.View, [BrightTimeRoles.Youth, BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            (Permissions.Spaces.Post, [BrightTimeRoles.Youth, BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            (Permissions.Spaces.ManageMembership, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            (Permissions.Submissions.GiveFeedback, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            // The showcase (D124): staff for their organisation; the county's organisers and moderators take things down.
            (Permissions.Showcase.Approve, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin, BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.Moderator]),
            // Mentors (D129): a mentor keeps their own profile; staff and the county find them.
            (Permissions.Mentors.ManageOwnProfile, [BrightTimeRoles.Mentor]),
            (Permissions.Mentors.Search, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin, BrightTimeRoles.NetworkOrganiser]),
            // Training (D130): the county writes its courses.
            (Permissions.Courses.Author, [BrightTimeRoles.NetworkOrganiser]),
            // The gig board (D131): organisations post and decide; mentors apply.
            (Permissions.Gigs.Post, [BrightTimeRoles.ProviderAdmin, BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Gigs.Apply, [BrightTimeRoles.Mentor]),
            (Permissions.Gigs.Decide, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin, BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Hours.Log, [BrightTimeRoles.Mentor]),
            (Permissions.Hours.Approve, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            // The curriculum library (D134): organisations write and adopt; the county vets.
            (Permissions.Curriculum.Submit, [BrightTimeRoles.ProviderAdmin]),
            (Permissions.Curriculum.Adopt, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            (Permissions.Curriculum.Vet, [BrightTimeRoles.NetworkOrganiser]),
            // The asset inventory (D137): the county keeps it.
            (Permissions.Assets.Manage, [BrightTimeRoles.NetworkOrganiser]),
            // Field collection (D138): the county runs campaigns and reviews what's recorded.
            (Permissions.Field.Review, [BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Surveys.Author, [BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Surveys.ViewResponses, [BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Census.Load, [BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Transit.Load, [BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Dashboards.Ecosystem, [BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.CivicViewer]),
            (Permissions.Analytics.Refresh, [BrightTimeRoles.NetworkOrganiser]),
            (Permissions.Dashboards.Provider, [BrightTimeRoles.ProgramStaff, BrightTimeRoles.ProviderAdmin]),
            (Permissions.Research.Request, [BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.Researcher]),
            (Permissions.Research.Approve, [BrightTimeRoles.NetworkOrganiser]),
            // Partner keys for the public API (D149): the county, and platform operations.
            (Permissions.ApiClients.Manage, [BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.PlatformAdmin]),
            (Permissions.Districts.Configure, [BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.PlatformAdmin]),
            (Permissions.Incidents.Manage, [BrightTimeRoles.NetworkOrganiser, BrightTimeRoles.PlatformAdmin]),
        ];
        foreach ((string permission, string[] roles) in expected)
        {
            string[] holders =
            [
                .. BrightTimeRoles.DefaultPermissions
                    .Where(kv => kv.Value.Contains(permission, StringComparer.Ordinal))
                    .Select(kv => kv.Key),
            ];

            holders.ShouldBe(roles, ignoreOrder: true, $"for '{permission}'");
        }
    }

    [Fact]
    public void A_civic_viewer_and_a_researcher_get_no_write_permission_at_all()
    {
        string[] readOnly =
        [
            Permissions.Listings.Search,
            Permissions.Listings.ViewPublished,
            Permissions.Organisations.ViewPublic,
        ];

        // A civic viewer reads the county's dashboards, aggregates only (D147), and can't set anything working.
        BrightTimeRoles.DefaultPermissions[BrightTimeRoles.CivicViewer].ShouldBe([.. readOnly, Permissions.Dashboards.Ecosystem], ignoreOrder: true);

        // A researcher may also ask for a research export (D146), which changes no one's data and
        // goes nowhere until a network organiser approves it.
        BrightTimeRoles.DefaultPermissions[BrightTimeRoles.Researcher].ShouldBe([.. readOnly, Permissions.Research.Request], ignoreOrder: true);
    }

    [Fact]
    public void Every_role_in_the_matrix_has_a_seeded_permission_set()
    {
        foreach (string role in BrightTimeRoles.All)
        {
            BrightTimeRoles.DefaultPermissions.ShouldContainKey(role);
        }
    }

    [Fact]
    public void Every_role_can_at_least_search_the_finder()
    {
        // The finder is public. No signed-in role should see less than an
        // anonymous visitor.
        foreach ((string role, IReadOnlyList<string> permissions) in BrightTimeRoles.DefaultPermissions)
        {
            permissions.ShouldContain(Permissions.Listings.Search, $"role '{role}'");
        }
    }

    [Theory]
    [InlineData(OrganisationRoles.Owner, OrganisationRoles.Admin, true)]
    [InlineData(OrganisationRoles.Admin, OrganisationRoles.Admin, true)]
    [InlineData(OrganisationRoles.Staff, OrganisationRoles.Admin, false)]
    [InlineData(OrganisationRoles.Mentor, OrganisationRoles.Staff, false)]
    [InlineData(OrganisationRoles.Viewer, OrganisationRoles.Mentor, false)]
    [InlineData(OrganisationRoles.Admin, OrganisationRoles.Viewer, true)]
    public void Organisation_roles_are_ranked(string held, string required, bool expected) =>
        OrganisationRoles.IsAtLeast(held, required).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not_a_role")]
    public void An_unknown_organisation_role_satisfies_nothing(string? held) =>
        OrganisationRoles.IsAtLeast(held, OrganisationRoles.Viewer).ShouldBeFalse();

    [Fact]
    public void A_membership_claim_round_trips()
    {
        Guid org = Guid.CreateVersion7();
        string claim = BrightTimeClaims.FormatMembership(org, OrganisationRoles.Admin);

        BrightTimeClaims.TryParseMembership(claim, out Guid parsedOrg, out string parsedRole).ShouldBeTrue();
        parsedOrg.ShouldBe(org);
        parsedRole.ShouldBe(OrganisationRoles.Admin);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-separator")]
    [InlineData("not-a-guid:admin")]
    [InlineData("0196c3e8-0000-7000-8000-00000000000a:")]
    public void A_malformed_membership_claim_is_rejected(string? claim) =>
        BrightTimeClaims.TryParseMembership(claim, out _, out _).ShouldBeFalse();
}
