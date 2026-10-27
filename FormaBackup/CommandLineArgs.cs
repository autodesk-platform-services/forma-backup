using CommandLine;

namespace FormaBackup.Backup;

public class CommandLineArgs
{
    [Option(Required = true, HelpText = "Backup directory.")]
    public string BackupDirectory { get; set; } = string.Empty;

    [Option(Required = false,
        HelpText = "APS client ID. Reads APS_CLIENT_ID from environment/.env.local; FORMA_BACKUP_CLIENT_ID overrides it.")]
    public string? ClientId { get; set; }

    [Option(Required = false,
        HelpText = "APS client secret. Prefer environment/.env.local APS_CLIENT_SECRET; FORMA_BACKUP_CLIENT_SECRET overrides it. Avoid process arguments.")]
    public string? ClientSecret { get; set; }

    [Option(Required = false,
        HelpText = "Forma/ACC account ID. Defaults to FORMA_BACKUP_ACCOUNT_ID, or is derived from the Hub ID when possible.")]
    public string? AccountId { get; set; }

    [Option(Required = false,
        HelpText =
            "Forma/ACC Data Management Hub ID. Reads FORMA_HUB_ID from environment/.env.local; FORMA_BACKUP_HUB_ID overrides it, then b.{AccountId}.")]
    public string? HubId { get; set; }

    [Option(Required = false, Default = 8,
        HelpText = "Number of files to download in parallel.")]
    public int MaxDegreeOfParallelism { get; set; }

    [Option(Required = false, Default = 15,
        HelpText = "Amount of times to retry when there are errors communicating with the Autodesk API.")]
    public int RetryAttempts { get; set; }

    [Option(Required = false, Default = 2,
        HelpText =
            "Each subsequent retry is RetryAttempt# * InitialRetryInSeconds. Default settings of 15 RetryAttempts with InitialRetryInSeconds 2 totals 4 minutes of retrying.")]
    public int InitialRetryInSeconds { get; set; }

    [Option(Required = false, Default = false,
        HelpText =
            "Backup will only create 0 byte placeholder files instead of downloading them, will still create full file structure.")]
    public bool DryRun { get; set; }

    [Option("enumerate-only", Required = false, Default = false,
        HelpText = "Enumerate accessible project files without creating backup directories, locks, placeholders, manifests, or downloads.")]
    public bool EnumerateOnly { get; set; }

    [Option(Required = false, Default = 1,
        HelpText =
            "Total backups to maintain, including the current backup. Default 1 enables in-place sync mode (single directory that stays in sync). Set to 2+ for timestamped versioned backups.")]
    public int BackupsToRotate { get; set; }

    [Option("projectstobackup", Required = false, Separator = ',',
        HelpText =
            "Comma separated list of project names or project ids to backup. If none given, all projects will be backed up.")]
    public IEnumerable<string> ProjectsToBackup { get; set; } = Array.Empty<string>();

    [Option("projectstoexclude", Required = false, Separator = ',',
        HelpText =
            "Comma separated list of project names or project ids to exclude from the backup.")]
    public IEnumerable<string> ProjectsToExclude { get; set; } = Array.Empty<string>();

    [Option(Required = false, Default = false, HelpText = "Enable debug logging. Verbose.")]
    public bool DebugLogging { get; set; }

    [Option(Required = false, Default = false, HelpText = "Enable trace logging. Extremely verbose.")]
    public bool TraceLogging { get; set; }

    [Option(Required = false, Default = 587, HelpText = "Backup summary notification email: SMTP port (default 587 with required STARTTLS).")]
    public int SmtpPort { get; set; } = 587;

    [Option(Required = false, Default = null, HelpText = "Backup summary notification email: SMTP server name.")]
    public string? SmtpHost { get; set; }

    [Option(Required = false, Default = null, HelpText = "Backup summary notification email: SMTP from address.")]
    public string? SmtpFromAddress { get; set; }

    [Option(Required = false, Default = null, HelpText = "Backup summary notification email: SMTP from name.")]
    public string? SmtpFromName { get; set; }

    [Option(Required = false, Default = null, HelpText = "Backup summary notification email: SMTP to address.")]
    public string? SmtpToAddress { get; set; }

    [Option(Required = false, Default = null, HelpText = "Backup summary notification email: SMTP username.")]
    public string? SmtpUsername { get; set; }

    [Option(Required = false, Default = null,
        HelpText = "Backup summary notification email: SMTP password. Defaults to FORMA_BACKUP_SMTP_PASSWORD.")]
    public string? SmtpPassword { get; set; }

    [Option(Required = false, Default = false, HelpText = "Legacy TLS alias: STARTTLS, or implicit TLS when SMTP port is 465. TLS is already required by default.")]
    public bool SmtpEnableSsl { get; set; } = false;

    [Option("smtpsecurity", Required = false, Default = "starttls",
        HelpText = "SMTP transport: starttls (required TLS, default), ssl (implicit TLS), or none (explicit unauthenticated relay only).")]
    public string SmtpSecurity { get; set; } = "starttls";

    [Option("force-full-download", Required = false, Default = false,
        HelpText = "Force full download of all files, bypassing incremental backup optimization.")]
    public bool ForceFullDownload { get; set; } = false;

    [Option("verify-local-hashes", Required = false, Default = false,
        HelpText = "Record SHA-256 hashes and verify local content before incremental reuse. Legacy entries without a hash are downloaded again.")]
    public bool VerifyLocalHashes { get; set; }
}
