using System.Buffers.Binary;
using BrightTime.Abstractions.Security;
using BrightTime.Infrastructure.Security;
using BrightTime.SharedKernel.Ids;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BrightTime.Infrastructure.Tests;

/// <summary>
/// Adding a data-key version (D159). New values are sealed under it, but the blind index and
/// token hashes stay keyed from the fixed <c>Security:IndexKeyVersion</c>, so every token already
/// stored still matches. Before D159 they followed the newest version, and adding one would have
/// quietly broken lookups by email and phone, pseudonyms and push-token matching.
/// </summary>
public sealed class IndexKeyVersionTests
{
    private static readonly TenantId Tenant = new(Guid.Parse("0196c3e8-0000-7000-8000-000000000b01"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Versions(params short[] versions)
    {
        Dictionary<string, string?> settings = [];
        for (int i = 0; i < versions.Length; i++)
        {
            settings[$"Security:DataKeys:{i}:Version"] = versions[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
            settings[$"Security:DataKeys:{i}:KeyRef"] = $"master-{versions[i]}";
            settings[$"Security:Keys:master-{versions[i]}"] = Convert.ToBase64String(Enumerable.Repeat((byte)versions[i], 32).ToArray());
        }

        return settings;
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddFieldEncryption(configuration, development: false).BuildServiceProvider();
    }

    [Fact]
    public async Task Adding_a_version_seals_new_values_under_it_and_leaves_every_lookup_token_as_it_was()
    {
        await using ServiceProvider before = Build(Versions(1));
        await using ServiceProvider after = Build(Versions(1, 2));

        IBlindIndexer indexBefore = before.GetRequiredService<IBlindIndexer>();
        IBlindIndexer indexAfter = after.GetRequiredService<IBlindIndexer>();
        indexAfter.KeyVersion.ShouldBe((short)1);
        (await indexAfter.ComputeAsync(Tenant, "Someone@Example.org", Ct))
            .ShouldBe(await indexBefore.ComputeAsync(Tenant, "someone@example.org", Ct));

        HmacTokenHasher hashBefore = before.GetRequiredService<HmacTokenHasher>();
        HmacTokenHasher hashAfter = after.GetRequiredService<HmacTokenHasher>();
        (await hashAfter.HashAsync(Tenant, "push", "fcm-Token", Ct)).ShouldBe(await hashBefore.HashAsync(Tenant, "push", "fcm-Token", Ct));

        // The cipher moves on: sealed under 2 now, and what 1 sealed still opens.
        IFieldCipher cipherBefore = before.GetRequiredService<IFieldCipher>();
        IFieldCipher cipherAfter = after.GetRequiredService<IFieldCipher>();
        byte[] old = (await cipherBefore.EncryptAsync(Tenant, "+1 555 555 0100", Ct))!;
        byte[] fresh = (await cipherAfter.EncryptAsync(Tenant, "+1 555 555 0100", Ct))!;
        BinaryPrimitives.ReadInt16BigEndian(old.AsSpan(1, 2)).ShouldBe((short)1);
        BinaryPrimitives.ReadInt16BigEndian(fresh.AsSpan(1, 2)).ShouldBe((short)2);
        (await cipherAfter.DecryptAsync(Tenant, old, Ct)).ShouldBe("+1 555 555 0100");
    }

    [Fact]
    public async Task The_index_version_has_to_be_held_and_can_be_named()
    {
        // Version 1 dropped while the index is still keyed from it: refused when it's first needed.
        await using ServiceProvider dropped = Build(Versions(2, 3));
        InvalidOperationException refused = Should.Throw<InvalidOperationException>(() => dropped.GetRequiredService<IBlindIndexer>());
        refused.Message.ShouldContain(DerivedTenantDataKeyProvider.IndexKeyVersionName);
        Should.Throw<InvalidOperationException>(() => dropped.GetRequiredService<HmacTokenHasher>());

        Dictionary<string, string?> named = Versions(2, 3);
        named[DerivedTenantDataKeyProvider.IndexKeyVersionName] = "2";
        await using ServiceProvider started = Build(named);
        started.GetRequiredService<IBlindIndexer>().KeyVersion.ShouldBe((short)2);
        started.GetRequiredService<HmacTokenHasher>().KeyVersion.ShouldBe((short)2);
        started.GetRequiredService<DerivedTenantDataKeyProvider>().CurrentVersion.ShouldBe((short)3);
    }

    [Fact]
    public async Task A_new_version_can_be_held_everywhere_before_anything_is_sealed_under_it()
    {
        // The first step of a rolling rotation: every host can read 2, none writes it yet.
        Dictionary<string, string?> held = Versions(1, 2);
        held[DerivedTenantDataKeyProvider.EncryptKeyVersionName] = "1";
        await using ServiceProvider first = Build(held);
        first.GetRequiredService<DerivedTenantDataKeyProvider>().CurrentVersion.ShouldBe((short)1);
        byte[] sealedValue = (await first.GetRequiredService<IFieldCipher>().EncryptAsync(Tenant, "a name", Ct))!;
        BinaryPrimitives.ReadInt16BigEndian(sealedValue.AsSpan(1, 2)).ShouldBe((short)1);

        Dictionary<string, string?> missing = Versions(1, 2);
        missing[DerivedTenantDataKeyProvider.EncryptKeyVersionName] = "3";
        await using ServiceProvider wrong = Build(missing);
        Should.Throw<InvalidOperationException>(() => wrong.GetRequiredService<IFieldCipher>())
            .Message.ShouldContain(DerivedTenantDataKeyProvider.EncryptKeyVersionName);
    }

    [Theory]
    [InlineData("2026-12-02T12:00:00Z", "2026-12-03T08:30:00Z")] // after half three in New York: tomorrow's
    [InlineData("2026-12-02T07:00:00Z", "2026-12-02T08:30:00Z")] // two in the morning there: today's
    [InlineData("2026-07-01T12:00:00Z", "2026-07-02T07:30:00Z")] // summer time
    public void The_pass_runs_at_half_past_three_in_the_countys_time(string now, string expected)
    {
        TimeZoneInfo newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        FieldReencryptionHandler.NextRun(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), newYork)
            .ShouldBe(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }
}
