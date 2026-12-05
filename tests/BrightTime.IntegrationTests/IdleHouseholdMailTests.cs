using System.Text.Json;
using BrightTime.Abstractions.Messaging;
using BrightTime.Hosting.Localisation;
using BrightTime.Hosting.Mail;
using BrightTime.Infrastructure.Auditing;
using BrightTime.Infrastructure.Jobs;
using BrightTime.Infrastructure.Persistence;
using BrightTime.Infrastructure.Tenancy;
using BrightTime.Modules.Identity.Contracts;
using BrightTime.Modules.Identity.Persistence;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// The emails an idle household's deletion books (D186), as the worker sends them: the owner told
/// the day and sent to keep the account; the other grown-up told the household's details go, not
/// their own account, and sent to sign in.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class IdleHouseholdMailTests(DatabaseFixture database)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Cs => database.ConnectionString;

    [Fact]
    public async Task The_owner_is_sent_to_keep_the_account_and_the_other_grown_up_to_sign_in()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await TestHost.EnsureLoginsAsync(Cs, Ct);
        Guid tenant = UuidV7.NewId();
        Guid owner = UuidV7.NewId();
        Guid other = UuidV7.NewId();
        Guid request = UuidV7.NewId();
        string ownerEmail = $"owner-{owner:N}@example.org";
        string otherEmail = $"other-{other:N}@example.org";
        string queue = "idle-" + tenant.ToString("N")[..8];

        await using (NpgsqlConnection connection = await Sql.OpenAsync(Cs, Ct))
        {
            await Sql.SeedTenantAsync(connection, tenant, "idle-" + tenant.ToString("N"));
            await Sql.ExecAsync(connection, null,
                """
                insert into identity.app_user (id, tenant_id, user_name, normalized_user_name, email, normalized_email, email_confirmed, security_stamp, concurrency_stamp, account_kind, status)
                values (@o, @t, @oe, upper(@oe), @oe, upper(@oe), true, 's', 'c', 'adult', 'active'),
                       (@m, @t, @me, upper(@me), @me, upper(@me), true, 's', 'c', 'adult', 'active');
                """,
                [("t", tenant), ("o", owner), ("oe", ownerEmail), ("m", other), ("me", otherEmail)]);

            foreach (IdleHouseholdNotice notice in new[] { new IdleHouseholdNotice(request, owner, true, new DateOnly(2027, 1, 4)), new IdleHouseholdNotice(request, other, false, new DateOnly(2027, 1, 4)) })
            {
                await Sql.ExecAsync(connection, null,
                    "insert into platform.job (id, tenant_id, queue, job_type, payload, unique_key) values (@id, @t, @q, @type, @p::jsonb, @k)",
                    [("id", UuidV7.NewId()), ("t", tenant), ("q", queue), ("type", IdleHouseholdNotice.JobType),
                     ("p", JsonSerializer.Serialize(notice, Web)), ("k", notice.UniqueKey)]);
            }
        }

        RecordingMail mail = new();
        await using ServiceProvider worker = TestHost.Worker(Cs, queue, services =>
        {
            string jobs = TestHost.As(Cs, TestHost.JobsLogin);
            services.AddScoped<IAuditWriter>(sp => new AuditTrail(
                sp.GetRequiredService<ITenantContext>(), NoAuditRequestInfo.Instance, sp.GetRequiredService<IClock>(), sp.GetRequiredService<NpgsqlDataSource>()));
            services.AddBrightTimeDbContext<IdentityDbContext>(jobs, IdentityDbContext.SchemaName, IdentityDbContext.MigrationsHistoryTable);
            services.AddScoped<IIdentityQueries, IdentityQueries>();
            services.AddBrightTimeText(hasDatabase: true);
            services.AddSingleton<ISiteAddress>(new FixedSite());
            services.AddSingleton<IEmailSender>(mail);
            services.AddJobHandler<IdleHouseholdMailHandler>();
        });
        await worker.GetRequiredService<JobRunner>().DrainAsync(Ct);

        mail.Sent.Count.ShouldBe(2);
        mail.Sent.ShouldAllBe(m => m.Subject == "Your household's BrightTime details will be deleted on Jan 4, 2027");
        mail.Sent.ShouldAllBe(m => !m.TextBody.Contains("email.idle_household", StringComparison.Ordinal) && !m.TextBody.Contains('{', StringComparison.Ordinal));

        EmailMessage toOwner = mail.Sent.Single(m => m.To == ownerEmail);
        toOwner.TextBody.ShouldContain("your account and your household's details will be deleted on Jan 4, 2027");
        toOwner.TextBody.ShouldContain("choose Keep my account");
        toOwner.TextBody.ShouldContain("https://kettle.test/account/delete");
        toOwner.HtmlBody.ShouldContain(">Keep my account</a>");

        EmailMessage toOther = mail.Sent.Single(m => m.To == otherEmail);
        toOther.TextBody.ShouldContain("Your own account won't be.");
        toOther.TextBody.ShouldContain("Signing in before then keeps them.");
        toOther.TextBody.ShouldContain("https://kettle.test/sign-in");
        toOther.HtmlBody.ShouldContain("household&#39;s details");
    }

    private sealed class FixedSite : ISiteAddress
    {
        public Task<Uri> BaseUrlAsync(CancellationToken cancellationToken = default) => Task.FromResult(new Uri("https://kettle.test/"));
    }

    private sealed class RecordingMail : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task<DeliveryReceipt> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            lock (Sent)
            {
                Sent.Add(message);
            }

            return Task.FromResult(new DeliveryReceipt(true, "test"));
        }
    }
}
