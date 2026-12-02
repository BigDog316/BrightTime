using System.Buffers.Binary;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Security;
using BrightTime.SharedKernel.Ids;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace BrightTime.IntegrationTests;

/// <summary>
/// The re-encryption pass (D159), on the jobs login under row-level security, in a tenant of its
/// own. Values sealed under data-key version 1 are rewritten under 2 when 2 is added, a run out
/// of time stops and its continuation finishes, <c>updated_at</c> isn't touched, a value that
/// can't be read and a row the database refuses stay under 1 and are counted, and what's left is
/// recorded for the operator. Every encrypted column fits the convention the pass relies on.
/// </summary>
[Collection(nameof(DatabaseCollection))]
public sealed class FieldReencryptionTests(DatabaseFixture database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Batches of ten, so a run that's out of time stops part-way through a column.
    private const int Batch = 10;
    private const int Many = 15;

    private static ServiceProvider Keys(params short[] versions)
    {
        Dictionary<string, string?> settings = [];
        for (int i = 0; i < versions.Length; i++)
        {
            settings[$"Security:DataKeys:{i}:Version"] = versions[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
            settings[$"Security:DataKeys:{i}:KeyRef"] = $"reencrypt-{versions[i]}";
            settings[$"Security:Keys:reencrypt-{versions[i]}"] = Convert.ToBase64String(Enumerable.Repeat((byte)(40 + versions[i]), 32).ToArray());
        }

        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddFieldEncryption(configuration, development: false).BuildServiceProvider();
    }

    private static short VersionOf(byte[] value) => BinaryPrimitives.ReadInt16BigEndian(value.AsSpan(1, 2));

    [Fact]
    public async Task Every_encrypted_column_is_one_the_pass_can_rewrite()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(database.ConnectionString);
        IReadOnlyList<EncryptedColumn> columns = await FieldReencryptionHandler.FindColumnsAsync(source, Ct);

        columns.Where(c => !c.Rewritable).Select(c => c.Name).ShouldBeEmpty();
        string[] known =
        [
            "attendance.attendance_record.note_enc",
            "directory.organisation.ein_enc",
            "enrollment.family_contact.email_enc",
            "enrollment.family_contact.name_enc",
            "enrollment.family_contact.phone_enc",
            "enrollment.family_member.date_of_birth_enc",
            "enrollment.family_member.first_name_enc",
            "enrollment.family_member.last_name_enc",
            "enrollment.family_member_support_need.detail_enc",
            "identity.app_user.date_of_birth_enc",
            "identity.app_user.phone_enc",
            "notify.push_device.token_enc",
        ];
        known.ShouldBeSubsetOf(columns.Select(c => c.Name));
    }

    [Fact]
    public async Task Adding_a_version_moves_every_value_onto_it_and_counts_what_stays()
    {
        Assert.SkipUnless(database.IsAvailable, database.SkipReason ?? "No database.");
        string cs = database.ConnectionString;
        await TestHost.EnsureLoginsAsync(cs, Ct);
        Guid tenantId = UuidV7.NewId();
        TenantId tenant = new(tenantId);
        Guid adult = UuidV7.NewId(), child = UuidV7.NewId(), garbled = UuidV7.NewId();

        await using ServiceProvider before = Keys(1);
        await using ServiceProvider after = Keys(1, 2);
        IFieldCipher sealOld = before.GetRequiredService<IFieldCipher>();
        IFieldCipher cipher = after.GetRequiredService<IFieldCipher>();
        byte[] phone = (await sealOld.EncryptAsync(tenant, "+1 555 555 0100", Ct))!;
        byte[] birthday = (await sealOld.EncryptAsync(tenant, "2011-04-09", Ct))!;
        byte[] broken = [.. phone];
        broken[^1] ^= 0xff;

        await using NpgsqlConnection admin = await Sql.OpenAsync(cs, Ct);
        try
        {
            await Sql.SeedTenantAsync(admin, tenantId, "reencrypt-" + tenantId.ToString("N"));
            await Sql.SeedUserAsync(admin, null, adult, tenantId, "adult");
            await Sql.SeedUserAsync(admin, null, garbled, tenantId, "adult");
            await Sql.ExecAsync(admin, null,
                """
                update identity.app_user set phone_enc = @phone, phone_blind_index = '\x01', date_of_birth_enc = @birthday where id = @adult;
                update identity.app_user set phone_enc = @broken, phone_blind_index = '\x02' where id = @garbled;
                insert into identity.app_user
                  (id, tenant_id, user_name, normalized_user_name, security_stamp, concurrency_stamp, account_kind, status, phone_enc, phone_blind_index)
                select uuidv7(), @tenant, 'many-' || g || '-' || @suffix, 'many-' || g || '-' || @suffix, 'stamp', 'concurrency', 'adult', 'active', @phone, '\x03'
                  from generate_series(1, @many) g;
                """,
                [("phone", phone), ("birthday", birthday), ("adult", adult), ("broken", broken), ("garbled", garbled),
                 ("tenant", tenantId), ("suffix", tenantId.ToString("N")), ("many", Many)]);

            // An active child with no consent, as one whose consent has since run out: the
            // database's deferred check refuses any rewrite of the row.
            await using (NpgsqlTransaction quiet = await admin.BeginTransactionAsync(Ct))
            {
                await Sql.ExecAsync(admin, quiet, "set local session_replication_role = replica", []);
                await Sql.ExecAsync(admin, quiet, "update identity.app_user set updated_at = '2020-01-01T00:00:00Z' where id = @adult", [("adult", adult)]);
                await Sql.SeedUserAsync(admin, quiet, child, tenantId, "child");
                await Sql.ExecAsync(admin, quiet, "update identity.app_user set phone_enc = @phone, phone_blind_index = '\\x04' where id = @child", [("phone", phone), ("child", child)]);
                await quiet.CommitAsync(Ct);
            }

            await using NpgsqlDataSource jobs = NpgsqlDataSource.Create(TestHost.As(cs, TestHost.JobsLogin));
            var pass = new FieldReencryptionHandler(
                jobs, after.GetRequiredService<DerivedTenantDataKeyProvider>(), cipher, SystemClock.Instance, NullLogger<FieldReencryptionHandler>.Instance)
            {
                BatchSize = Batch,
            };

            // Out of time after the first full batch: it says where it stopped, and records nothing yet.
            ReencryptionRun first = await pass.RunAsync(tenant, budget: TimeSpan.Zero, cancellationToken: Ct);
            first.Finished.ShouldBeFalse();
            first.StoppedAt!.Column.ShouldBe("identity.app_user.phone_enc");
            first.Counts.ShouldBeEmpty();
            (await Sql.ScalarAsync<long>(admin, null, "select count(*) from platform.field_key_status where tenant_id = @t", [("t", tenantId)])).ShouldBe(0);

            ReencryptionRun rest = await pass.RunAsync(tenant, first.StoppedAt, cancellationToken: Ct);
            rest.Finished.ShouldBeTrue();
            (first.Rewritten + rest.Rewritten).ShouldBe(Many + 2);
            (first.Failed + rest.Failed).ShouldBe(2);
            rest.Counts.Where(c => c.Column == "identity.app_user.phone_enc").Select(c => (c.KeyVersion, c.Values))
                .ShouldBe([((short)1, 2L), ((short)2, Many + 1L)]);
            rest.Counts.Where(c => c.Column == "identity.app_user.date_of_birth_enc").Select(c => (c.KeyVersion, c.Values))
                .ShouldBe([((short)2, 1L)]);

            // The same value, under the newest key; nobody changed the row.
            byte[] moved = await Sql.ScalarAsync<byte[]>(admin, null, "select phone_enc from identity.app_user where id = @id", [("id", adult)]);
            VersionOf(moved).ShouldBe((short)2);
            (await cipher.DecryptAsync(tenant, moved, Ct)).ShouldBe("+1 555 555 0100");
            (await cipher.DecryptAsync(tenant, await Sql.ScalarAsync<byte[]>(admin, null, "select date_of_birth_enc from identity.app_user where id = @id", [("id", adult)]), Ct))
                .ShouldBe("2011-04-09");
            (await Sql.ScalarAsync<DateTime>(admin, null, "select updated_at from identity.app_user where id = @id", [("id", adult)]))
                .ShouldBe(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            VersionOf(await Sql.ScalarAsync<byte[]>(admin, null, "select phone_enc from identity.app_user where id = @id", [("id", child)])).ShouldBe((short)1);
            (await Sql.ScalarAsync<byte[]>(admin, null, "select phone_enc from identity.app_user where id = @id", [("id", garbled)])).ShouldBe(broken);

            // What the operator reads before retiring version 1: two values still hold it.
            (await Sql.ScalarAsync<string>(admin, null,
                """
                select string_agg(key_version || ':' || value_count || ' of ' || current_version, ', ' order by key_version)
                  from platform.field_key_status where tenant_id = @t and column_name = 'identity.app_user.phone_enc'
                """, [("t", tenantId)])).ShouldBe($"1:2 of 2, 2:{Many + 1} of 2");

            // Another night: nothing more to move, and the two are tried again and counted again.
            ReencryptionRun again = await pass.RunAsync(tenant, cancellationToken: Ct);
            (again.Rewritten, again.Failed, again.Finished).ShouldBe((0, 2, true));

            // The worker's start books each tenant's pass, once.
            (await FieldReencryptionScheduler.BookAsync(jobs, tenant, Ct)).ShouldBeTrue();
            (await FieldReencryptionScheduler.BookAsync(jobs, tenant, Ct)).ShouldBeFalse();
        }
        finally
        {
            await Sql.ExecAsync(admin, null, "delete from platform.job where tenant_id = @t", [("t", tenantId)]);
            await Sql.ExecAsync(admin, null, "delete from identity.app_user where tenant_id = @t", [("t", tenantId)]);
            await Sql.ExecAsync(admin, null, "delete from platform.field_key_status where tenant_id = @t", [("t", tenantId)]);
        }
    }
}
