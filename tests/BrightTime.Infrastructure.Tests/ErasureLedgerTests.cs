using System.Globalization;
using BrightTime.Infrastructure.Privacy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BrightTime.Infrastructure.Tests;

/// <summary>D173: the erasure ledger, a folder of one file per completed deletion.</summary>
public sealed class ErasureLedgerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("brighttime-ledger-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static ErasureRecord Record(DateTimeOffset at) => new(Guid.NewGuid(), Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid(), at);

    [Fact]
    public async Task A_record_is_one_file_named_by_its_time_and_read_back_oldest_first()
    {
        FolderErasureLedger ledger = new(Path.Combine(_folder, "made-when-first-written"));
        ErasureRecord later = Record(new DateTimeOffset(2026, 12, 3, 14, 5, 6, TimeSpan.Zero));
        ErasureRecord earlier = Record(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-5)));

        await ledger.RecordAsync(later, Ct);
        await ledger.RecordAsync(earlier, Ct);

        Directory.GetFiles(ledger.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal).ShouldBe(
        [
            $"20261201T140000Z-{earlier.RequestId:N}.json",
            $"20261203T140506Z-{later.RequestId:N}.json",
        ]);
        FolderErasureLedger.Read(ledger.Path).ShouldBe([earlier, later]);
    }

    [Fact]
    public async Task A_deletion_already_recorded_is_not_written_again()
    {
        FolderErasureLedger ledger = new(_folder);
        ErasureRecord first = Record(DateTimeOffset.UtcNow);

        await ledger.RecordAsync(first, Ct);
        await ledger.RecordAsync(first with { CompletedAt = first.CompletedAt.AddMinutes(5) }, Ct);

        FolderErasureLedger.Read(_folder).ShouldBe([first]);
    }

    [Fact]
    public async Task A_half_written_file_is_ignored_but_a_broken_record_stops_the_read()
    {
        FolderErasureLedger ledger = new(_folder);
        ErasureRecord kept = Record(DateTimeOffset.UtcNow);
        await ledger.RecordAsync(kept, Ct);
        await File.WriteAllTextAsync(Path.Combine(_folder, $".20261203T000000Z-{Guid.NewGuid():N}.json.tmp"), "{ \"vers", Ct);
        await File.WriteAllTextAsync(Path.Combine(_folder, ".hidden.json"), "not json", Ct);

        FolderErasureLedger.Read(_folder).ShouldBe([kept]);

        await File.WriteAllTextAsync(Path.Combine(_folder, "broken.json"), "{ \"version\": 1 }", Ct);
        Should.Throw<ErasureLedgerException>(() => FolderErasureLedger.Read(_folder)).Message.ShouldStartWith("broken.json isn't a version 1 ledger record");

        await File.WriteAllTextAsync(Path.Combine(_folder, "broken.json"), "{ not json", Ct);
        Should.Throw<ErasureLedgerException>(() => FolderErasureLedger.Read(_folder)).Message.ShouldStartWith("broken.json isn't a ledger record");
    }

    [Fact]
    public void A_missing_folder_is_refused_rather_than_read_as_empty()
    {
        Should.Throw<ErasureLedgerException>(() => FolderErasureLedger.Read(Path.Combine(_folder, "nowhere")))
            .Message.ShouldStartWith("There's no ledger folder");
    }

    [Fact]
    public void The_worker_needs_a_ledger_outside_Development()
    {
        IConfiguration none = new ConfigurationBuilder().Build();
        IConfiguration some = new ConfigurationBuilder().AddInMemoryCollection([new(ErasureLedgerRegistration.PathKey, _folder)]).Build();

        Should.Throw<InvalidOperationException>(() => new ServiceCollection().AddErasureLedger(none, development: false))
            .Message.ShouldContain(ErasureLedgerRegistration.PathKey);
        Resolve(none, development: true).ShouldBeOfType<NoErasureLedger>();
        Resolve(some, development: false).ShouldBeOfType<FolderErasureLedger>().Path.ShouldBe(Path.GetFullPath(_folder));

        static IErasureLedger Resolve(IConfiguration configuration, bool development)
        {
            ServiceCollection services = new();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
            services.AddErasureLedger(configuration, development);
            using ServiceProvider provider = services.BuildServiceProvider();
            return provider.GetRequiredService<IErasureLedger>();
        }
    }

    [Fact]
    public async Task Records_older_than_the_ledger_keeps_them_are_forgotten_by_the_time_their_name_says()
    {
        FolderErasureLedger ledger = new(_folder, keepDays: 44);
        DateTimeOffset now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        ErasureRecord old = Record(now.AddDays(-44).AddMinutes(-1));
        ErasureRecord kept = Record(now.AddDays(-44).AddMinutes(1));
        await ledger.RecordAsync(old, Ct);
        await ledger.RecordAsync(kept, Ct);
        // A file whose name doesn't say when is kept, whatever its age: it isn't the ledger's to judge.
        string stray = Path.Combine(_folder, "notes.json");
        await File.WriteAllTextAsync(stray, "{}", Ct);
        File.SetLastWriteTimeUtc(Directory.GetFiles(_folder, $"*{kept.RequestId:N}.json").Single(), now.AddYears(-1).UtcDateTime);

        (await ledger.PruneAsync(now, Ct)).ShouldBe(1);
        // The kept file's own time, a year old, isn't what counts.
        string[] left = [.. Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];
        left.ShouldBe([string.Create(CultureInfo.InvariantCulture, $"{kept.CompletedAt.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{kept.RequestId:N}.json"), "notes.json"]);
        (await ledger.PruneAsync(now, Ct)).ShouldBe(0);
        (await new FolderErasureLedger(Path.Combine(_folder, "never-written")).PruneAsync(now, Ct)).ShouldBe(0);
    }

    [Fact]
    public void The_ledger_must_outlast_the_backups()
    {
        static IConfiguration Settings(params (string Key, string Value)[] pairs) =>
            new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();

        ErasureLedgerRegistration.KeepDays(Settings()).ShouldBe(44);
        ErasureLedgerRegistration.KeepDays(Settings((ErasureLedgerRegistration.BackupDaysKey, "30"), (ErasureLedgerRegistration.KeepDaysKey, "60"))).ShouldBe(60);
        Should.Throw<InvalidOperationException>(() => ErasureLedgerRegistration.KeepDays(Settings((ErasureLedgerRegistration.BackupDaysKey, "60"))))
            .Message.ShouldContain("must be more than Privacy:BackupRetentionDays (60)");
        Should.Throw<InvalidOperationException>(() => ErasureLedgerRegistration.KeepDays(Settings((ErasureLedgerRegistration.KeepDaysKey, "14"))));
        Should.Throw<InvalidOperationException>(() =>
            new ServiceCollection().AddErasureLedger(Settings((ErasureLedgerRegistration.PathKey, _folder), (ErasureLedgerRegistration.KeepDaysKey, "7")), development: false));
    }
}
