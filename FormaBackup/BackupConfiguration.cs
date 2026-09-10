using CommandLine;

namespace FormaBackup.Backup;

public class BackupConfiguration
{
    public BackupConfiguration(IEnumerable<string> args)
    {
        var result = Parser.Default.ParseArguments<CommandLineArgs>(args);
        if (result is not Parsed<CommandLineArgs> parsed)
            throw new ArgumentException("Invalid Forma Backup command-line arguments.");

        MapArgs(parsed.Value);
    }

    public BackupConfiguration(CommandLineArgs commandLineArgs) => MapArgs(commandLineArgs);

    public string BackupDirectory { get; set; } = string.Empty;
    public string ClientId { get; private set; } = string.Empty;
    public string ClientSecret { get; private set; } = string.Empty;
    public string AccountId { get; private set; } = string.Empty;
    public string HubId { get; private set; } = string.Empty;
    public int MaxDegreeOfParallelism { get; private set; }
    public int RetryAttempts { get; private set; }
    public int InitialRetryInSeconds { get; private set; }
    public bool DryRun { get; private set; }
    public int BackupsToRotate { get; private set; }
    public List<string> ProjectsToBackup { get; private set; } = new();
    public List<string> ProjectsToExclude { get; private set; } = new();
    public bool DebugLogging { get; private set; }
    public bool TraceLogging { get; private set; }
    public int SmtpPort { get; private set; } = 25;
    public string? SmtpHost { get; private set; }
    public string? SmtpFromAddress { get; private set; }
    public string? SmtpFromName { get; private set; }
    public string? SmtpToAddress { get; private set; }
    public string? SmtpUsername { get; private set; }
    public string? SmtpPassword { get; private set; }
    public bool SmtpEnableSsl { get; private set; }
    public bool ForceFullDownload { get; private set; }

    private void MapArgs(CommandLineArgs commandLineArgs)
    {
        if (string.IsNullOrWhiteSpace(commandLineArgs.BackupDirectory))
            throw new ArgumentException("Backup directory cannot be empty.");

        BackupDirectory = Path.GetFullPath(commandLineArgs.BackupDirectory.Trim());
        var filesystemRoot = Path.GetPathRoot(BackupDirectory);
        if (!string.IsNullOrEmpty(filesystemRoot) &&
            string.Equals(
                BackupDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                filesystemRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Backup directory cannot be a filesystem root.");

        BackupDirectory = BackupDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);

        ClientId = GetRequiredValue(
            commandLineArgs.ClientId,
            "FORMA_BACKUP_CLIENT_ID",
            "APS client ID");
        ClientSecret = GetRequiredValue(
            commandLineArgs.ClientSecret,
            "FORMA_BACKUP_CLIENT_SECRET",
            "APS client secret");

        var commandLineAccountId = FirstNonEmpty(commandLineArgs.AccountId);
        var commandLineHubId = FirstNonEmpty(commandLineArgs.HubId);
        var identifiers = commandLineAccountId != null || commandLineHubId != null
            ? ResolveIdentifiers(commandLineAccountId, commandLineHubId, "command line")
            : ResolveIdentifiers(
                Environment.GetEnvironmentVariable("FORMA_BACKUP_ACCOUNT_ID"),
                Environment.GetEnvironmentVariable("FORMA_BACKUP_HUB_ID"),
                "environment");

        AccountId = identifiers.AccountId;
        HubId = identifiers.HubId;
        MaxDegreeOfParallelism = commandLineArgs.MaxDegreeOfParallelism;
        RetryAttempts = commandLineArgs.RetryAttempts;
        InitialRetryInSeconds = commandLineArgs.InitialRetryInSeconds;
        DryRun = commandLineArgs.DryRun;
        BackupsToRotate = commandLineArgs.BackupsToRotate;
        if (BackupsToRotate < 1)
            throw new ArgumentOutOfRangeException(
                nameof(commandLineArgs.BackupsToRotate),
                "Backups to rotate must be 1 or greater.");
        if (commandLineArgs.MaxDegreeOfParallelism < 1)
            throw new ArgumentOutOfRangeException(
                nameof(commandLineArgs.MaxDegreeOfParallelism),
                "Maximum degree of parallelism must be 1 or greater.");
        if (commandLineArgs.RetryAttempts < 0 || commandLineArgs.InitialRetryInSeconds < 0)
            throw new ArgumentOutOfRangeException(
                nameof(commandLineArgs.RetryAttempts),
                "Retry attempts and initial retry seconds cannot be negative.");
        ProjectsToBackup = commandLineArgs.ProjectsToBackup.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        ProjectsToExclude = commandLineArgs.ProjectsToExclude.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        DebugLogging = commandLineArgs.DebugLogging;
        TraceLogging = commandLineArgs.TraceLogging;
        SmtpPort = commandLineArgs.SmtpPort;
        SmtpHost = commandLineArgs.SmtpHost;
        SmtpFromAddress = commandLineArgs.SmtpFromAddress;
        SmtpFromName = commandLineArgs.SmtpFromName;
        SmtpToAddress = commandLineArgs.SmtpToAddress;
        SmtpUsername = commandLineArgs.SmtpUsername;
        SmtpPassword = FirstNonEmpty(
            commandLineArgs.SmtpPassword,
            Environment.GetEnvironmentVariable("FORMA_BACKUP_SMTP_PASSWORD"));
        SmtpEnableSsl = commandLineArgs.SmtpEnableSsl;
        ForceFullDownload = commandLineArgs.ForceFullDownload;
    }

    private static string GetRequiredValue(string? commandLineValue, string environmentVariable, string displayName)
    {
        var value = FirstNonEmpty(commandLineValue, Environment.GetEnvironmentVariable(environmentVariable));
        if (!string.IsNullOrWhiteSpace(value)) return value;

        throw new ArgumentException(
            $"Missing {displayName}. Supply the matching command-line option or set {environmentVariable}.");
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
    }

    private static string NormalizeHubId(string hubId)
    {
        var value = hubId.Trim();
        if (value.StartsWith("b.", StringComparison.OrdinalIgnoreCase))
            return $"b.{value[2..]}";
        if (value.Contains('.'))
            throw new ArgumentException("Forma/ACC Data Management hub IDs must use the b. prefix.");
        return $"b.{value}";
    }

    private static string RemoveHubPrefix(string hubId)
    {
        var value = hubId.Trim();
        return value.StartsWith("b.", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
    }

    private static (string AccountId, string HubId) ResolveIdentifiers(
        string? accountId,
        string? hubId,
        string source)
    {
        var normalizedAccountId = FirstNonEmpty(accountId) is { } accountValue
            ? RemoveHubPrefix(accountValue)
            : null;
        var normalizedHubId = FirstNonEmpty(hubId) is { } hubValue
            ? NormalizeHubId(hubValue)
            : null;

        if (normalizedAccountId == null && normalizedHubId == null)
            throw new ArgumentException(
                "Missing Forma/ACC account identifier. Supply --accountid or --hubid, or set " +
                "FORMA_BACKUP_ACCOUNT_ID or FORMA_BACKUP_HUB_ID.");

        normalizedAccountId ??= RemoveHubPrefix(normalizedHubId!);
        normalizedHubId ??= $"b.{normalizedAccountId}";

        if (string.IsNullOrWhiteSpace(normalizedAccountId) ||
            string.Equals(normalizedHubId, "b.", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Forma/ACC account and hub identifiers cannot be empty.");

        if (!Guid.TryParse(normalizedAccountId, out var accountGuid))
            throw new ArgumentException(
                "Forma/ACC account identifiers must be GUIDs; Data Management hub IDs must be b.<account-guid>.");

        if (!string.Equals(
                normalizedAccountId,
                RemoveHubPrefix(normalizedHubId),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"The {source} account ID and Data Management hub ID refer to different accounts.");

        var canonicalAccountId = accountGuid.ToString("D");
        return (canonicalAccountId, $"b.{canonicalAccountId}");
    }
}
