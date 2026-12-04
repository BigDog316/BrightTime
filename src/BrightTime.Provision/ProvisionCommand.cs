using System.Globalization;
using BrightTime.Hosting.Tenancy;
using BrightTime.Infrastructure.Messaging;
using BrightTime.Modules.Identity.SignIn;
using BrightTime.SharedKernel.Time;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BrightTime.Provision;

/// <summary>
/// Brings a new tenant on from a tenant file (D172), and keeps it in line with the file after (D174).
/// </summary>
/// <remarks>
/// <code>
/// BrightTime.Provision check    --tenant &lt;file&gt; [--connection "&lt;connection string&gt;"]
/// BrightTime.Provision create   --tenant &lt;file&gt; --connection "…"
/// BrightTime.Provision activate --slug &lt;slug&gt;   --connection "…"
/// BrightTime.Provision invite   --slug &lt;slug&gt;   --connection "…"
/// BrightTime.Provision plan     --tenant &lt;file&gt; --connection "…"
/// BrightTime.Provision update   --tenant &lt;file&gt; --connection "…"
/// </code>
/// The connection may also come from BRIGHTTIME_PROVISION_CONNECTION, and must bypass row-level
/// security. <c>activate</c> and <c>invite</c> send mail: <c>Email__*</c> as the hosts take it,
/// and the site's address from <c>Tenancy__PublicScheme</c> and <c>Tenancy__PublicPort</c> with the
/// tenant's primary domain, or <c>Auth__PublicBaseUrl</c>.
/// Exit codes: 0 done; 1 refused or failed; 2 usage.
/// </remarks>
internal static class ProvisionCommand
{
    private const string Usage =
        """
        Usage:
          BrightTime.Provision check    --tenant <file> [--connection <connection string>]
          BrightTime.Provision create   --tenant <file> --connection <connection string>
          BrightTime.Provision activate --slug <slug>   --connection <connection string>
          BrightTime.Provision invite   --slug <slug>   --connection <connection string>
          BrightTime.Provision plan     --tenant <file> --connection <connection string>
          BrightTime.Provision update   --tenant <file> --connection <connection string>
        """;

    public static async Task<int> Main(string[] args)
    {
        using ILoggerFactory loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        ILogger logger = loggers.CreateLogger("provision");
        IConfiguration configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

        string command = args.Length > 0 ? args[0] : string.Empty;
        string? connection = Arg("--connection") ?? Environment.GetEnvironmentVariable("BRIGHTTIME_PROVISION_CONNECTION");
        string? tenantFile = Arg("--tenant");
        string? slug = Arg("--slug");

        bool usable = command switch
        {
            "check" => tenantFile is not null,
            "create" or "plan" or "update" => tenantFile is not null && !string.IsNullOrWhiteSpace(connection),
            "activate" or "invite" => slug is not null && !string.IsNullOrWhiteSpace(connection),
            _ => false,
        };
        if (!usable)
        {
            await Console.Error.WriteLineAsync(Usage);
            return 2;
        }

        using CancellationTokenSource cts = new();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            switch (command)
            {
                case "check" when string.IsNullOrWhiteSpace(connection):
                    return await ReportAsync(TenantFileRules.Problems(await ReadAsync(tenantFile!, cts.Token)), "The file is fine. (The database wasn't checked: no connection.)");
                case "check":
                    {
                        await using NpgsqlDataSource source = NpgsqlDataSource.Create(connection!);
                        return await ReportAsync(
                            await new TenantProvisioner(source).CheckAsync(await ReadAsync(tenantFile!, cts.Token), cts.Token),
                            "The file is fine, and the slug and domains are free.");
                    }

                case "create":
                    {
                        await using NpgsqlDataSource source = NpgsqlDataSource.Create(connection!);
                        ProvisionedTenant made = await new TenantProvisioner(source).CreateAsync(await ReadAsync(tenantFile!, cts.Token), cts.Token);
                        await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                            $"Created {made.Slug} ({made.Id.Value}), not yet open. Places: {made.Areas}. Districts: {made.Districts}. Schools: {made.Schools}. Taxonomy terms: {made.Terms}. Roles: {made.Roles}. Organisers: {made.Organisers}."));
                        foreach (string school in made.SchoolsWithoutNeighbourhood)
                        {
                            await Console.Out.WriteLineAsync($"  No neighbourhood covers {school}: it isn't found by neighbourhood.");
                        }

                        await Console.Out.WriteLineAsync($"Its site answers 503 until: BrightTime.Provision activate --slug {made.Slug}");
                        return 0;
                    }

                case "plan" or "update":
                    {
                        await using NpgsqlDataSource source = NpgsqlDataSource.Create(connection!);
                        bool write = command == "update";
                        TenantUpdate update = await new TenantUpdater(source).UpdateAsync(await ReadAsync(tenantFile!, cts.Token), write, cts.Token);
                        string count = update.Changes.Count.ToString(CultureInfo.InvariantCulture);
                        await Console.Out.WriteLineAsync(
                            update.Changes.Count == 0 ? $"{update.Slug} already matches the file; nothing to change."
                            : write ? $"Updated {update.Slug}. Changes made: {count}."
                            : $"{update.Slug}: changes to make: {count}. Nothing has been written; update makes them.");
                        foreach (string line in update.Changes.Concat(update.Notes))
                        {
                            await Console.Out.WriteLineAsync($"  {line}");
                        }

                        if (update.Written)
                        {
                            await Console.Out.WriteLineAsync("A host may answer with the old domains, languages and settings for up to 5 minutes.");
                        }

                        return 0;
                    }

                case "activate":
                    {
                        // Mail is checked first: an open site whose organisers can't get in helps nobody.
                        (OrganiserInvitations invitations, NpgsqlDataSource source) = Invitations(configuration, connection!, loggers);
                        await using (source)
                        {
                            ProvisionTenant opened = await new TenantActivation(source).ActivateAsync(slug!, cts.Token);
                            await Console.Out.WriteLineAsync($"{opened.Slug} is active.");
                            int code = await InviteAsync(invitations, slug!, cts.Token);
                            await Console.Out.WriteLineAsync(
                                "Restart the worker: it books each tenant's nightly jobs when it starts. " +
                                "A host that served the site while it was closed may say so for up to 5 minutes.");
                            return code;
                        }
                    }

                default:
                    {
                        (OrganiserInvitations invitations, NpgsqlDataSource source) = Invitations(configuration, connection!, loggers);
                        await using (source)
                        {
                            return await InviteAsync(invitations, slug!, cts.Token);
                        }
                    }
            }
        }
        catch (ProvisionRefusedException ex)
        {
            foreach (string problem in ex.Problems)
            {
                ProvisionLog.Refused(logger, problem);
            }

            return 1;
        }
        catch (NpgsqlException ex)
        {
            ProvisionLog.Refused(logger, ex.Message);
            return 1;
        }

        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }

    private static async Task<TenantFile> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            throw new ProvisionRefusedException($"There's no file {path}.");
        }

        return TenantFile.Parse(await File.ReadAllTextAsync(path, ct));
    }

    private static async Task<int> ReportAsync(IReadOnlyList<string> problems, string fine)
    {
        if (problems.Count == 0)
        {
            await Console.Out.WriteLineAsync(fine);
            return 0;
        }

        throw new ProvisionRefusedException(problems);
    }

    private static async Task<int> InviteAsync(OrganiserInvitations invitations, string slug, CancellationToken ct)
    {
        IReadOnlyList<InvitationOutcome> outcomes = await invitations.SendAsync(slug, ct);
        if (outcomes.Count == 0)
        {
            await Console.Out.WriteLineAsync("Every organiser has a password already; nothing was sent.");
        }

        foreach (InvitationOutcome outcome in outcomes)
        {
            await Console.Out.WriteLineAsync($"  {outcome.Email}: {outcome.Note}");
        }

        if (outcomes.Any(o => !o.Sent))
        {
            await Console.Out.WriteLineAsync($"Not everyone was sent a link (above). To try again, at least a minute later: BrightTime.Provision invite --slug {slug}");
            return 1;
        }

        return 0;
    }

    /// <summary>The sender and the site's address, refused before anything changes if either can't work.</summary>
    private static (OrganiserInvitations Invitations, NpgsqlDataSource Source) Invitations(
        IConfiguration configuration, string connection, ILoggerFactory loggers)
    {
        EmailOptions mail = configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>() ?? new();
        if (!mail.IsConfigured)
        {
            throw new ProvisionRefusedException("Email isn't configured: set Email__Host (and Email__From, Email__UserName, Email__Password) as the hosts have them.");
        }

        TenancyOptions tenancy = configuration.GetSection(TenancyOptions.SectionName).Get<TenancyOptions>() ?? new();
        Uri? configured = configuration.GetValue<Uri?>("Auth:PublicBaseUrl");
        Uri? fixedBaseUrl = configured is { IsAbsoluteUri: true } ? configured : null;
        string scheme = fixedBaseUrl is null ? tenancy.PublicScheme : fixedBaseUrl.Scheme;
        bool development = string.Equals(Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"), "Development", StringComparison.Ordinal);
        if (scheme != Uri.UriSchemeHttps && !development)
        {
            throw new ProvisionRefusedException("The site's address must be https outside Development: Tenancy__PublicScheme or Auth__PublicBaseUrl.");
        }

        NpgsqlDataSource source = NpgsqlDataSource.Create(connection);
        OrganiserInvitations invitations = new(
            source,
            new PasswordAccounts(source, new SystemClock()),
            new SmtpEmailSender(Options.Create(mail), loggers.CreateLogger<SmtpEmailSender>()),
            tenancy,
            fixedBaseUrl,
            loggers);
        return (invitations, source);
    }
}

internal static partial class ProvisionLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Refused: {Reason}")]
    public static partial void Refused(ILogger logger, string reason);
}
