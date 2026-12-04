using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BrightTime.Migrate;

/// <summary>
/// Brings a database up to date with <c>db/migrations</c> (D171).
/// </summary>
/// <remarks>
/// <code>
/// BrightTime.Migrate --connection "&lt;connection string&gt;" [--migrations &lt;folder&gt;] [--status]
///                    [--lock-timeout &lt;seconds&gt;] [--allow-other-user]
/// </code>
/// The connection may also come from BRIGHTTIME_MIGRATE_CONNECTION. The first migration, the
/// baseline, needs a superuser: it creates extensions and roles. Every later one runs as the
/// same role, since tables belong to the role that made them. The migrations default to the
/// folder beside the program, which the build copies from <c>db/migrations</c>.
/// Exit codes: 0 up to date; 1 refused or failed; 2 usage; 3 (with --status) migrations to run.
/// </remarks>
internal static class MigrateCommand
{
    private const string Usage =
        "Usage: BrightTime.Migrate --connection <connection string> [--migrations <folder>] [--status] [--lock-timeout <seconds>] [--allow-other-user]";

    public static async Task<int> Main(string[] args)
    {
        using ILoggerFactory loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        ILogger logger = loggers.CreateLogger("migrate");

        string? connection = Arg("--connection") ?? Environment.GetEnvironmentVariable("BRIGHTTIME_MIGRATE_CONNECTION");
        string folder = Arg("--migrations") ?? Path.Combine(AppContext.BaseDirectory, "migrations");
        MigrationOptions options = MigrationOptions.Default with { AllowOtherUser = args.Contains("--allow-other-user") };
        if (Arg("--lock-timeout") is { } seconds)
        {
            if (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out int s) || s < 1)
            {
                await Console.Error.WriteLineAsync(Usage);
                return 2;
            }

            options = options with { LockTimeout = TimeSpan.FromSeconds(s) };
        }

        if (string.IsNullOrWhiteSpace(connection))
        {
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }

        using CancellationTokenSource cts = new();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            IReadOnlyList<MigrationFile> files = MigrationFiles.Load(folder);
            Migrator migrator = new(connection, options, logger);

            if (args.Contains("--status"))
            {
                MigrationStatus status = await migrator.StatusAsync(files, cts.Token);
                foreach (AppliedMigration row in status.Applied)
                {
                    await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                        $"ran      {row.Name}  {row.AppliedAt:yyyy-MM-dd HH:mm:ss}Z by {row.AppliedBy}"));
                }

                foreach (MigrationFile file in status.Pending)
                {
                    await Console.Out.WriteLineAsync($"to run   {file.Name}{(file.InTransaction ? string.Empty : "  (no transaction)")}");
                }

                return status.Pending.Count == 0 ? 0 : 3;
            }

            await migrator.MigrateAsync(files, cts.Token);
            return 0;
        }
        catch (MigrationRefusedException ex)
        {
            MigrateLog.Refused(logger, ex.Message);
            return 1;
        }
        catch (MigrationFailedException)
        {
            // Logged with PostgreSQL's words where it happened.
            return 1;
        }
        catch (NpgsqlException ex)
        {
            MigrateLog.Refused(logger, ex.Message);
            return 1;
        }

        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
