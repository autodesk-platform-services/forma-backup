using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FormaBackup.ApiClient;
using FormaBackup.ApiClient.Entities;
using FormaBackup.Backup.Entities;
using Library.Logger;
using MailKit.Security;
using MimeKit;
using File = System.IO.File;

namespace FormaBackup.Backup;

public class Backup : IBackup
{
    private List<ProjectBackup> _projects = new();
    private DateTime? _backupStartTime;
    private DateTime? _backupEndTime;
    private TimeSpan _totalWaitTime = TimeSpan.Zero;
    private TimeSpan _totalDownloadTime = TimeSpan.Zero;
    private int _projectsProcessed = 0;
    private BackupManifest? _previousBackupManifest;
    private StringComparer _pathComparer = StringComparer.Ordinal;
    private bool _projectVisibilityIncomplete;

    public Backup(BackupConfiguration config, ILogger logger)
    {
        Config = config;
        Logger = logger;
        Logger.Debug("Building ApiClient");
        ApiClient = TwoLeggedApiClient
            .Configure()
            .WithClientId(config.ClientId)
            .AndClientSecret(config.ClientSecret)
            .ForAccount(config.AccountId)
            .WithOptions(options =>
            {
                options.Logger = Logger;
                options.DryRun = config.DryRun;
                options.VerifyLocalHashes = config.VerifyLocalHashes;
                options.HubId = config.HubId;
                options.RetryAttempts = config.RetryAttempts;
                options.InitialRetryInSeconds = config.InitialRetryInSeconds;
                options.MaxDegreeOfParallelism = config.MaxDegreeOfParallelism;
            })
            .Create();
        Logger.Trace("ApiClient created, constructor exiting.");
    }

    public BackupConfiguration Config { get; }
    public ApiClient.ApiClient ApiClient { get; }
    public ILogger Logger { get; }

    public async Task Run()
    {
        Logger.Info("=> Starting Forma Backup");
        _backupStartTime = DateTime.Now;
        var configuredBackupRoot = Config.BackupDirectory;
        if (Config.DryRun && !Config.EnumerateOnly)
            ValidateDryRunDestination(configuredBackupRoot);
        using var runLock = Config.EnumerateOnly ? null : AcquireRunLock(configuredBackupRoot);
        _pathComparer = Config.EnumerateOnly
            ? OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
            : PathSafety.GetFileSystemPathComparer(configuredBackupRoot);
        if (!Config.EnumerateOnly && !Config.DryRun && Config.BackupsToRotate == 1)
            _previousBackupManifest = LoadSyncManifestOrRequireEmptyDestination(configuredBackupRoot);
        else if (!Config.EnumerateOnly && !Config.DryRun)
            _previousBackupManifest = LoadPreviousBackupManifest(configuredBackupRoot);

        var allProjects = await ApiClient.GetProjects();
        var requiresCompleteProjectEnumeration = Config.ProjectsToBackup.Count == 0;
        if (requiresCompleteProjectEnumeration && allProjects.Count == 0)
            throw new InvalidOperationException(
                "Autodesk returned no accessible projects for a broad project backup; no backup or rotation was performed.");
        ValidateRequestedProjects(allProjects, Config.ProjectsToBackup);
        var filteredProjects = FilterProjects(allProjects);
        _projects = filteredProjects.Select(project => new ProjectBackup(ApiClient, project)).ToList();
        AssignProjectDirectoryNames(
            _projects,
            allProjects,
            _previousBackupManifest,
            preservePreviousProjectRoots: true,
            _pathComparer);
        _projectVisibilityIncomplete = HasMissingPreviouslyBackedProjects(allProjects);
        if (_projects.Count == 0)
        {
            if (_projectVisibilityIncomplete)
                throw new InvalidOperationException(
                    "Autodesk did not return one or more previously backed-up projects; no backup or rotation was performed.");
            Logger.Info("No projects found.");
            Logger.Info("=> Closing Forma Backup");
            return;
        }

        if (Config.EnumerateOnly)
        {
            await EnumerateOnlyProjects();
            return;
        }

        // Create the timestamped backup directory first (unless in sync mode)
        if (Config.BackupsToRotate != 1)
        {
            var versionedBackupDirectory = Path.Combine(
                configuredBackupRoot,
                $"{(Config.DryRun ? "dry-run-" : string.Empty)}{DateTime.Now:yyyy-MM-dd_HH-mm-ss}");
            PathSafety.ValidateWindowsPathLength(versionedBackupDirectory);
            if (Directory.Exists(versionedBackupDirectory))
                throw new InvalidOperationException(
                    $"Versioned backup destination already exists: {versionedBackupDirectory}");
            Config.BackupDirectory = versionedBackupDirectory;
        }
        else
        {
            Logger.Info("=> In-place sync mode enabled (--backupstorotate 1)");
        }

        Directory.CreateDirectory(Config.BackupDirectory);

        if (_previousBackupManifest != null && !Config.ForceFullDownload)
            ApiClient.SetPreviousBackupManifest(_previousBackupManifest);
        else if (Config.ForceFullDownload)
            Logger.Info("=> Force full download enabled; existing manifest retained only for safe sync cleanup");

        LogProjectsSelectedForBackup(_projects);

        async Task EnumerateProject(ProjectBackup project, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Logger.Info($"=> Enumerating project {project.Name} ({project.ProjectId})");
                Logger.Info("Querying for list of folders and files, this may take a while depending on project size.");
                project.BackupStartedAt = DateTime.Now;
                await project.GetContentsRecursively();
                cancellationToken.ThrowIfCancellationRequested();
                project.SyncPathPlan = SyncPathPlan.Create(project, _pathComparer);
                foreach (var path in project.SyncPathPlan.FilePaths.Concat(project.SyncPathPlan.FolderPaths))
                    PathSafety.GetContainedPath(Config.BackupDirectory, path);
                project.EnumerationSucceeded = true;
                Logger.Info($"=> Enumeration complete for {project.Name}, queuing for download");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                project.BackupStartedAt ??= DateTime.Now;
                project.BackupFinishedAt = DateTime.Now;
                project.FailureMessage = "Project enumeration failed.";
                Logger.Error(ex, $"Failed to enumerate project {project.Name} ({project.ProjectId})");
            }
        }

        var lastPipelineActivityTime = _backupStartTime ?? DateTime.Now;
        async Task DownloadProject(ProjectBackup project, CancellationToken cancellationToken)
        {
                cancellationToken.ThrowIfCancellationRequested();
                // Track wait time (time between downloads)
                var projectReceivedTime = DateTime.Now;
                if (projectReceivedTime > lastPipelineActivityTime)
                {
                    var waitTime = projectReceivedTime - lastPipelineActivityTime;
                    _totalWaitTime = _totalWaitTime.Add(waitTime);

                    if (waitTime > TimeSpan.Zero)
                    {
                        Logger.Debug($"Waited {waitTime.TotalSeconds:F1}s for next project to be enumerated");
                    }
                }

                // Download the project and track active download time
                var downloadStartTime = DateTime.Now;

                if (!project.EnumerationSucceeded)
                {
                    Logger.Warn($"Skipping download for {project.Name} because enumeration failed.");
                    _projectsProcessed++;
                    LogBackupSummaryLine(project);
                    return;
                }

                Logger.Info($"=> Downloading project {project.Name} ({project.ProjectId})");
                Logger.Info("Backup beginning.");
                var incrementalStatsBefore = ApiClient.GetIncrementalStats();
                SyncConflictQuarantine? typeConflictQuarantine = null;
                var rollbackAttempted = false;

                try
                {
                    if (Config.BackupsToRotate == 1 && _previousBackupManifest is not null)
                        typeConflictQuarantine = SyncConflictQuarantine.Prepare(
                            project.SyncPathPlan ?? SyncPathPlan.Create(project, _pathComparer),
                            _previousBackupManifest,
                            Config.BackupDirectory,
                            _pathComparer,
                            Logger);

                    var projectDirectory = PathSafety.GetContainedPath(
                        Config.BackupDirectory,
                        project.BackupDirectoryName);
                    await project.DownloadContentsRecursively(projectDirectory, cancellationToken);
                    project.DownloadSucceeded = project.FilesRecursive.All(file =>
                        file.Downloaded && (Config.DryRun || file.FileSizeOnDisk == file.StorageSize));
                    if (!project.DownloadSucceeded)
                    {
                        project.FailureMessage = "One or more files did not pass download verification.";
                        rollbackAttempted = true;
                        typeConflictQuarantine?.Rollback();
                    }
                    else
                    {
                        typeConflictQuarantine?.Commit();
                    }
                }
                catch (Exception ex)
                {
                    if (!rollbackAttempted && typeConflictQuarantine is not null)
                    {
                        try
                        {
                            rollbackAttempted = true;
                            typeConflictQuarantine.Rollback();
                        }
                        catch (Exception rollbackException)
                        {
                            Logger.Error(rollbackException,
                                "Failed to fully restore paths quarantined for a file/folder type change.");
                        }
                    }
                    project.FailureMessage = "Project download failed.";
                    Logger.Error(ex, $"Failed to download project {project.Name} ({project.ProjectId})");
                }
                finally
                {
                    var incrementalStatsAfter = ApiClient.GetIncrementalStats();
                    project.FilesReused = incrementalStatsAfter.copied - incrementalStatsBefore.copied;
                    project.FilesDownloaded = incrementalStatsAfter.downloaded - incrementalStatsBefore.downloaded;
                    var downloadEndTime = DateTime.Now;
                    var downloadTime = downloadEndTime - downloadStartTime;
                    _totalDownloadTime = _totalDownloadTime.Add(downloadTime);
                    lastPipelineActivityTime = downloadEndTime;
                    _projectsProcessed++;

                    project.BackupFinishedAt = downloadEndTime;
                    Logger.Info($"=> Finished processing project {project.Name} ({project.ProjectId})");
                    LogBackupSummaryLine(project);
                }
        }

        await BackupPipeline.RunAsync(_projects, EnumerateProject, DownloadProject);
        _backupEndTime = DateTime.Now;
        
        var currentManifest = GenerateBackupManifest(_projects);
        var runSucceeded = !_projectVisibilityIncomplete &&
                           _projects.All(project => project.EnumerationSucceeded && project.DownloadSucceeded);

        // Clean up only entries omitted from the safely merged manifest.
        if (Config.BackupsToRotate == 1 && !Config.DryRun)
            CleanupObsoleteFiles(currentManifest);

        if (!Config.DryRun && Config.BackupsToRotate > 1 && !runSucceeded)
            MarkIncompleteVersionedBackup();

        LogBackupSummary(_projects);

        // Log incremental backup statistics
        LogIncrementalBackupStats();
        
        // Log pipeline efficiency statistics
        LogPipelineEfficiencyStats();

        if (!Config.DryRun && (Config.BackupsToRotate == 1 || runSucceeded))
        {
            try
            {
                SaveBackupManifest(currentManifest);
            }
            catch
            {
                if (Config.BackupsToRotate > 1)
                {
                    try
                    {
                        MarkIncompleteVersionedBackup();
                    }
                    catch (Exception markException)
                    {
                        Logger.Error(markException, "Failed to mark the versioned backup as incomplete.");
                    }
                }

                throw;
            }
        }
        else if (Config.DryRun)
            Logger.Info("=> Dry run complete; no production backup manifest was written");
        else
            Logger.Warn($"=> Incomplete versioned backup left at {Config.BackupDirectory} without a manifest");

        // Rotate old backups AFTER successful backup completion
        if (!Config.DryRun && runSucceeded)
            RotateBackupDirectories();

        if (Config.SmtpHost is not null && Config.SmtpFromAddress is not null && Config.SmtpToAddress is not null)
            await EmailBackupSummary(_projects);

        Logger.Info("=> Closing Forma Backup");

        if (!runSucceeded)
            throw new InvalidOperationException("One or more projects did not complete successfully.");
    }

    private async Task EnumerateOnlyProjects()
    {
        Logger.Info("=> Enumeration-only mode: no backup directories, locks, placeholders, manifests, or downloads will be created.");
        await BackupPipeline.RunAsync(_projects, async (project, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            project.BackupStartedAt = DateTime.Now;
            try
            {
                await project.GetContentsRecursively();
                project.SyncPathPlan = SyncPathPlan.Create(project, _pathComparer);
                project.EnumerationSucceeded = true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                project.FailureMessage = "Project enumeration failed.";
                Logger.Error(exception, $"Failed to enumerate project {project.Name} ({project.ProjectId})");
            }
            finally { project.BackupFinishedAt = DateTime.Now; }
        }, (project, _) =>
        {
            LogBackupSummaryLine(project);
            return Task.CompletedTask;
        });
        _backupEndTime = DateTime.Now;
        LogBackupSummary(_projects);
        Logger.Info("=> Closing Forma Backup");
        if (_projects.Any(project => !project.EnumerationSucceeded))
            throw new InvalidOperationException("One or more projects could not be completely enumerated.");
    }

    internal static void AssignProjectDirectoryNames(
        IEnumerable<ProjectBackup> projects,
        IEnumerable<Project> allAccessibleProjects,
        BackupManifest? previousManifest,
        bool preservePreviousProjectRoots,
        StringComparer pathComparer)
    {
        var selectedProjects = projects.ToList();
        var collidingProjectIds = allAccessibleProjects
            .GroupBy(
                project => PathSafety.SanitizeSegment(project.Name),
                StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(project => project.ProjectId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var reservedPreviousRoots = new Dictionary<string, HashSet<string>>(pathComparer);
        if (preservePreviousProjectRoots && previousManifest is not null)
        {
            foreach (var entry in previousManifest.Folders
                         .Where(entry => !entry.Key.Contains('/')))
                AddReservedRoot(reservedPreviousRoots, entry.Key, entry.Value.ProjectId);

            foreach (var entry in previousManifest.Files)
                AddReservedRoot(
                    reservedPreviousRoots,
                    entry.Key.Split('/', 2)[0],
                    entry.Value.ProjectId);
        }

        var assignedNames = new HashSet<string>(pathComparer);
        foreach (var project in selectedProjects.OrderBy(project => project.ProjectId, StringComparer.Ordinal))
        {
            var candidate = collidingProjectIds.Contains(project.ProjectId)
                ? PathSafety.CreateStableDirectoryName(project.Name, project.ProjectId)
                : PathSafety.SanitizeSegment(project.Name);
            var attempt = 0;
            while (assignedNames.Contains(candidate) ||
                   IsReservedByAnotherProject(reservedPreviousRoots, candidate, project.ProjectId))
            {
                attempt++;
                if (attempt > 100)
                    throw new InvalidDataException(
                        "Unable to allocate a unique portable directory for an Autodesk project.");
                candidate = PathSafety.CreateStableDirectoryName(
                    candidate,
                    $"{project.ProjectId}:{attempt}");
            }

            project.BackupDirectoryName = candidate;
            assignedNames.Add(candidate);
        }
    }

    private static void AddReservedRoot(
        IDictionary<string, HashSet<string>> reservedRoots,
        string root,
        string projectId)
    {
        var normalizedRoot = PathSafety.NormalizeManifestPath(root);
        if (!reservedRoots.TryGetValue(normalizedRoot, out var owners))
        {
            owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            reservedRoots.Add(normalizedRoot, owners);
        }

        owners.Add(projectId ?? string.Empty);
    }

    private static bool IsReservedByAnotherProject(
        IReadOnlyDictionary<string, HashSet<string>> reservedRoots,
        string candidate,
        string projectId)
    {
        return reservedRoots.TryGetValue(candidate, out var owners) &&
               (owners.Count != 1 || !owners.Contains(projectId));
    }

    private bool HasMissingPreviouslyBackedProjects(IReadOnlyCollection<Project> currentProjects)
    {
        if (_previousBackupManifest is null || Config.ProjectsToBackup.Count > 0)
            return false;

        var currentProjectIds = currentProjects
            .Select(project => project.ProjectId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingCount = _previousBackupManifest.Files.Values
            .Select(entry => entry.ProjectId)
            .Concat(_previousBackupManifest.Folders.Values.Select(entry => entry.ProjectId))
            .Where(projectId => !string.IsNullOrWhiteSpace(projectId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(projectId => !currentProjectIds.Contains(projectId));
        if (missingCount > 0)
            Logger.Warn(
                $"Autodesk did not return {missingCount} previously backed-up project(s); " +
                "their existing data will be preserved and this run will be marked incomplete.");
        return missingCount > 0;
    }

    internal static FileStream AcquireRunLock(string backupRoot)
    {
        var lockPath = PathSafety.GetContainedPath(backupRoot, ".forma-backup.lock");
        Directory.CreateDirectory(backupRoot);
        try
        {
            return new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException(
                $"Another Forma Backup run is already using {backupRoot}.",
                exception);
        }
    }

    private void LogBackupSummary(List<ProjectBackup> projects)
    {
        var summary = new List<string>
        {
            "=================================================================================",
            " => BACKUP SUMMARY",
            "================================================================================="
        };
        summary.AddRange(GetBackupSummary(projects));
        summary.Add("=================================================================================");
        foreach (var s in summary) Logger.Info(s);
    }

    private async Task EmailBackupSummary(List<ProjectBackup> projects)
    {
        Logger.Trace("Top");
        if (Config.SmtpHost is null || Config.SmtpFromAddress is null || Config.SmtpToAddress is null)
        {
            Logger.Debug(
                "Returning early as one of Config.SmtpHost, Config.SmtpFromAddress or Config.SmtpToAddress is null.");
            return;
        }

        var htmlSummary = new List<string> { "<h2>Forma Backup Summary</h2>" };
        htmlSummary.AddRange(GetBackupSummary(projects)
            .Select(summaryLine => $"<p>{WebUtility.HtmlEncode(summaryLine)}</p>"));
        
        // Add incremental backup statistics to email
        var incrementalStatsHtml = GetIncrementalBackupStatsHtml();
        if (!string.IsNullOrEmpty(incrementalStatsHtml))
        {
            htmlSummary.Add(incrementalStatsHtml);
        }
        
        // Add pipeline efficiency statistics to email
        var pipelineStatsHtml = GetPipelineEfficiencyHtml();
        if (!string.IsNullOrEmpty(pipelineStatsHtml))
        {
            htmlSummary.Add(pipelineStatsHtml);
        }

        try
        {
            using var message = new MimeMessage();
            message.From.Add(new MailboxAddress(Config.SmtpFromName ?? string.Empty, Config.SmtpFromAddress));
            message.To.Add(MailboxAddress.Parse(Config.SmtpToAddress));
            message.Subject = GetBackupSummaryHeader(projects);
            message.Body = new TextPart("html") { Text = string.Join("", htmlSummary) };
            using var smtp = new MailKit.Net.Smtp.SmtpClient { Timeout = 30000 };
            await smtp.ConnectAsync(Config.SmtpHost, Config.SmtpPort, GetSmtpSocketOptions(Config.SmtpSecurity));
            if (Config.SmtpUsername is not null && Config.SmtpPassword is not null)
            {
                if (!smtp.IsSecure)
                    throw new InvalidOperationException("SMTP authentication requires an encrypted connection.");
                await smtp.AuthenticateAsync(Config.SmtpUsername, Config.SmtpPassword);
            }
            await smtp.SendAsync(message);
            await smtp.DisconnectAsync(true);
        }
        catch (Exception ex)
        {
            // SMTP server replies can echo recipient addresses or credentials.
            Logger.Error($"Error emailing backup summary ({ex.GetType().Name}). Check SMTP host, TLS, and sender permissions.");
        }
    }

    internal static SecureSocketOptions GetSmtpSocketOptions(string security) => security switch
    {
        "starttls" => SecureSocketOptions.StartTls,
        "ssl" => SecureSocketOptions.SslOnConnect,
        "none" => SecureSocketOptions.None,
        _ => throw new ArgumentException("SMTP security must be starttls, ssl, or none.", nameof(security))
    };

    private static string BackupDuration(IEnumerable<ProjectBackup> projects)
    {
        var completed = projects.Where(project => project.BackupStartedAt.HasValue && project.BackupFinishedAt.HasValue).ToList();
        if (completed.Count == 0) return "00:00:00";
        var duration = completed.Max(project => project.BackupFinishedAt!.Value) -
                       completed.Min(project => project.BackupStartedAt!.Value);
        return (duration < TimeSpan.Zero ? TimeSpan.Zero : duration).ToString(@"hh\:mm\:ss");
    }

    internal IEnumerable<string> GetBackupSummary(List<ProjectBackup>? projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        if (projects.Count == 0) return new[] { "  => Forma Backup: 0 projects (no projects selected)." };

        var summary = new List<string> { $"  => {GetBackupSummaryHeader(projects)}" };
        summary.AddRange(projects.Select(GetBackupSummaryLine));
        var totalApiReportedStorageSizeInMb =
            projects.SelectMany(p => p.FilesRecursive).Select(f => f.ApiReportedStorageSizeInMb).Sum();
        var totalFileSizeOnDiskInMb =
            projects.SelectMany(p => p.FilesRecursive).Select(f => f.FileSizeOnDiskInMb).Sum();
        var totalFileCount = projects.SelectMany(p => p.FilesRecursive).Count();
        var totalFolderCount = projects.SelectMany(p => p.SubfoldersRecursive).Count();
        var backupDuration = BackupDuration(projects);
        if (Config.EnumerateOnly)
        {
            summary.Add($"  => Enumeration only: {totalFileCount} files ({totalApiReportedStorageSizeInMb} MB reported) across {totalFolderCount} folders in {backupDuration}; no destination writes or downloads.");
        }
        else if (Config.DryRun)
        {
            summary.Add(
                @$"  => Dry run: Enumerated {totalFileCount} files ({totalApiReportedStorageSizeInMb} MB reported) across {totalFolderCount} folders in {backupDuration}; placeholders created in {Config.BackupDirectory}");
            summary.Add("  => Note: Dry run mode writes 0-byte placeholders instead of downloading files.");
        }
        else
        {
            summary.Add(
                @$"  => Backed up {totalFileSizeOnDiskInMb}/{totalApiReportedStorageSizeInMb} MB in {backupDuration} to {Config.BackupDirectory}");
        }
        return summary;
    }

    internal string GetBackupSummaryHeader(List<ProjectBackup>? projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        if (projects.Count == 0) return "Forma Backup: 0 projects (no projects selected).";

        var totalFileSizeOnDiskInMb =
            projects.SelectMany(p => p.FilesRecursive).Select(f => f.FileSizeOnDiskInMb).Sum();
        var totalApiReportedStorageSizeInMb =
            projects.SelectMany(p => p.FilesRecursive).Select(f => f.ApiReportedStorageSizeInMb).Sum();
        var backupDuration = BackupDuration(projects);
        var backupSummaryLines = projects.Select(GetBackupSummaryLine).ToList();
        var successCount = backupSummaryLines.Count(s => s.Contains("[SUCCESS]"));
        var partialFailCount = backupSummaryLines.Count(s => s.Contains("[PARTIAL FAIL]"));
        var errorCount = backupSummaryLines.Count(s => s.Contains("[ERROR]"));
        var headerPrefix = Config.EnumerateOnly ? "Forma Backup (Enumeration Only)" : Config.DryRun ? "Forma Backup (Dry Run)" : "Forma Backup";
        var sizeSummary = Config.EnumerateOnly ? $"{totalApiReportedStorageSizeInMb} MB reported" : Config.DryRun
            ? $"{totalFileSizeOnDiskInMb}/{totalApiReportedStorageSizeInMb} MB placeholders"
            : $"{totalFileSizeOnDiskInMb} MB";

        return
            @$"{headerPrefix}: {projects.Count} projects ({successCount} success, {partialFailCount} partial fail, {errorCount} error) - {sizeSummary} in {backupDuration} ";
    }

    internal string GetBackupSummaryLine(ProjectBackup project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.BackupStartedAt is null || project.BackupFinishedAt is null)
            return $"  + [ERROR] {project.Name} ({project.ProjectId}) - processing did not finish; timestamps are unavailable.";

        var totalApiReportedStorageSizeInMb =
            project.FilesRecursive.Select(f => f.ApiReportedStorageSizeInMb).Sum();
        var totalFileSizeOnDiskInMb = project.FilesRecursive.Select(f => f.FileSizeOnDiskInMb).Sum();
        var ts = (TimeSpan)(project.BackupFinishedAt - project.BackupStartedAt);
        var backupDuration = ts.ToString(@"hh\:mm\:ss");
        var totalFiles = project.FilesRecursive.Count();
        var filesWithInfo = project.FilesRecursive.Where(f => f.Downloaded).Count();
        var totalFolders = project.SubfoldersRecursive.Count();
        var foldersCreated = project.SubfoldersRecursive.Count(f => f.Created);
        var allFilesProcessed = project.FilesRecursive.All(f => f.Downloaded);
        var allFoldersCreated = project.SubfoldersRecursive.All(f => f.Created);
        var totalFileSizeOnDiskMatchesFileSizeReportedByApi =
            totalFileSizeOnDiskInMb == totalApiReportedStorageSizeInMb;

        var isDryRun = Config.DryRun;

        var isInSyncMode = Config.BackupsToRotate == 1;

        if (!project.EnumerationSucceeded)
            return $"  + [ERROR] {project.Name} ({project.ProjectId}) - project enumeration failed in {backupDuration}";

        if (Config.EnumerateOnly)
            return $"  + [SUCCESS] {project.Name} ({project.ProjectId}) - enumeration only - {totalFiles} files across {totalFolders} folders ({totalApiReportedStorageSizeInMb} MB reported); no destination writes.";

        var summary = string.Empty;
        if (isDryRun && project.DownloadSucceeded && allFilesProcessed && allFoldersCreated)
        {
            summary +=
                $"  + [SUCCESS] {project.Name} ({project.ProjectId}) - dry run (no files downloaded) - {filesWithInfo}/{totalFiles} files across {foldersCreated}/{totalFolders} folders ({totalApiReportedStorageSizeInMb} MB reported)";
        }
        else if (project.DownloadSucceeded && allFilesProcessed && allFoldersCreated &&
                 totalFileSizeOnDiskMatchesFileSizeReportedByApi)
        {
            summary += $"  + [SUCCESS] {project.Name} ({project.ProjectId}) - {totalFileSizeOnDiskInMb} MB in {backupDuration} - ";

            // Format differently based on mode
            if (isInSyncMode && (project.FilesReused > 0 || project.FilesDownloaded > 0))
            {
                // In sync mode, "copied" means unchanged files that were verified
                summary += $"{project.FilesReused} unchanged, {project.FilesDownloaded} downloaded, {filesWithInfo} total files in {foldersCreated} folders";
            }
            else if (!isInSyncMode && (project.FilesReused > 0 || project.FilesDownloaded > 0))
            {
                // In versioned mode, "copied" means files copied from previous backup
                summary += $"{project.FilesReused} copied, {project.FilesDownloaded} downloaded, {filesWithInfo} total files in {foldersCreated} folders";
            }
            else
            {
                // Fallback to original format if no incremental stats
                summary += $"{filesWithInfo} files backed up in {foldersCreated} folders";
            }
        }
        else
        {
            if (filesWithInfo > 0)
                summary += "  + [PARTIAL FAIL] ";
            else
                summary += "  + [ERROR] ";

            summary += $"{project.Name} ({project.ProjectId}) - {totalFileSizeOnDiskInMb}/{totalApiReportedStorageSizeInMb} MB in {backupDuration} - ";
            
            if (isInSyncMode && (project.FilesReused > 0 || project.FilesDownloaded > 0))
            {
                summary += $"{project.FilesReused} unchanged, {project.FilesDownloaded} downloaded, {filesWithInfo}/{totalFiles} total files in {foldersCreated}/{totalFolders} folders";
            }
            else if (!isInSyncMode && (project.FilesReused > 0 || project.FilesDownloaded > 0))
            {
                summary += $"{project.FilesReused} copied, {project.FilesDownloaded} downloaded, {filesWithInfo}/{totalFiles} total files in {foldersCreated}/{totalFolders} folders";
            }
            else
            {
                summary += $"{filesWithInfo}/{totalFiles} files backed up in {foldersCreated}/{totalFolders} folders";
            }

            if (!string.IsNullOrWhiteSpace(project.FailureMessage))
                summary += $" - {project.FailureMessage}";
        }

        return summary;
    }


    private void LogBackupSummaryLine(ProjectBackup project)
    {
        var summary = GetBackupSummaryLine(project);
        if (summary.Contains("[SUCCESS]"))
            Logger.Info(summary);
        else if (summary.Contains("[PARTIAL FAIL]"))
            Logger.Warn(summary);
        else
            Logger.Error(summary);
    }

    private void LogProjectsSelectedForBackup(List<ProjectBackup> projects)
    {
        if (Config.DryRun)
        {
            Logger.Info("=> Dry run mode enabled (files will not be downloaded)");
        }
        Logger.Info("=================================================================================");
        Logger.Info($"=> Found {projects.Count} projects to backup:");
        foreach (var project in projects) Logger.Info($"    - {project.Name} ({project.ProjectId})");

        Logger.Info("=================================================================================");
    }

    internal void RotateBackupDirectories()
    {
        // Skip rotation in sync mode
        if (Config.BackupsToRotate == 1)
        {
            Logger.Debug("In-place sync mode enabled, skipping directory rotation");
            return;
        }
        
        Logger.Debug("Rotating backup directories.");

        // Get the executable's directory to ensure we never try to delete it
        var executablePath = System.Reflection.Assembly.GetExecutingAssembly().Location;
        var executableDirectory = Path.GetDirectoryName(executablePath) ?? "";

        // Get the parent directory and current backup directory
        var currentBackupDir = Config.BackupDirectory.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        var parentDir = Directory.GetParent(currentBackupDir)?.FullName;

        if (string.IsNullOrEmpty(parentDir))
        {
            Logger.Debug("No parent directory found, skipping rotation");
            return;
        }

        do
        {
            // Get all backup directories except the current one
            var backupDirectories = GetValidBackupDirectories(parentDir)
                .Where(d => !d.FullName.Equals(currentBackupDir, StringComparison.OrdinalIgnoreCase))
                .ToList();

            Logger.Trace(
                $"Root backup directory ({parentDir}) contains {backupDirectories.Count + 1} backup directories (including current), keeping {Config.BackupsToRotate} total");

            // Keep the requested total number, including the current backup.
            if (backupDirectories.Count <= Config.BackupsToRotate - 1) break;

            var oldestDirectory = backupDirectories
                .OrderBy(directory => directory.Name, StringComparer.Ordinal)
                .First();

            if (PathSafety.IsLink(oldestDirectory.FullName))
            {
                Logger.Warn($"Skipping rotation of symbolic link or reparse point {oldestDirectory.FullName}");
                break;
            }

            // Additional safety check: never delete the directory containing the executable
            if (PathSafety.IsWithinRoot(oldestDirectory.FullName, executableDirectory))
            {
                Logger.Warn($"Skipping deletion of {oldestDirectory.FullName} as it contains the running executable");
                break;
            }

            Logger.Info($"=> Deleting old backup directory {oldestDirectory.Name} to maintain rotation limit");
            oldestDirectory.Delete(true);
        } while (true);

        Logger.Trace("Backup rotation complete.");
    }

    private static List<DirectoryInfo> GetDirectories(string path)
    {
        PathSafety.ValidateWindowsPathLength(Path.GetFullPath(path));
        if (!Directory.Exists(path)) Directory.CreateDirectory(path);

        // Only return directories that match the backup timestamp pattern (yyyy-MM-dd_HH-mm)
        // This prevents attempting to delete non-backup directories like the executable's folder
        var backupDirPattern = new Regex(@"^\d{4}-\d{2}-\d{2}_\d{2}-\d{2}(?:-\d{2})?$");

        var allDirectories = Directory.GetDirectories(path);
        return allDirectories
            .Select(p => new DirectoryInfo(p))
            .Where(dir => backupDirPattern.IsMatch(dir.Name) &&
                          File.Exists(Path.Combine(dir.FullName, "BackupManifest.json")))
            .ToList();
    }

    internal List<DirectoryInfo> GetValidBackupDirectories(string path)
    {
        return GetDirectories(path)
            .Where(directory => TryLoadValidVersionedManifest(directory, out _))
            .ToList();
    }

    private bool TryLoadValidVersionedManifest(DirectoryInfo directory, out BackupManifest? manifest)
    {
        manifest = null;
        try
        {
            manifest = BackupManifest.LoadFromFile(
                Path.Combine(directory.FullName, "BackupManifest.json"),
                _pathComparer);
            if (manifest is null) return false;
            manifest.EnsureMatchesSource(Config.AccountId, Config.HubId);
            if (manifest.Files.Count == 0) return true;

            foreach (var entry in manifest.Files.Take(10))
            {
                var filePath = PathSafety.GetContainedPath(directory.FullName, entry.Key);
                var fileInfo = new FileInfo(filePath);
                if (!fileInfo.Exists || fileInfo.Length != entry.Value.StorageSize)
                {
                    Logger.Warn($"Ignoring invalid versioned backup {directory.Name}: sampled file missing or wrong size.");
                    manifest = null;
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
                                   ArgumentException or InvalidOperationException)
        {
            Logger.Warn($"Ignoring invalid versioned backup {directory.Name}: {ex.Message}");
            manifest = null;
            return false;
        }
    }

    internal void MarkIncompleteVersionedBackup()
    {
        if (!Directory.Exists(Config.BackupDirectory)) return;

        var currentDirectory = new DirectoryInfo(Config.BackupDirectory);
        var parentDirectory = currentDirectory.Parent?.FullName;
        if (parentDirectory == null) return;

        var failedName = $"failed-{currentDirectory.Name}";
        var failedPath = PathSafety.GetContainedPath(parentDirectory, failedName);
        if (Directory.Exists(failedPath))
            failedPath = PathSafety.GetContainedPath(parentDirectory, $"{failedName}-{Guid.NewGuid():N}");

        var incompleteMarker = PathSafety.GetContainedPath(failedPath, ".forma-backup-incomplete");

        Directory.Move(currentDirectory.FullName, failedPath);
        Config.BackupDirectory = failedPath;
        Logger.Warn($"=> Marked incomplete versioned backup as {failedPath}");
        try
        {
            File.WriteAllText(incompleteMarker, "Forma Backup incomplete versioned backup");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Unable to mark the incomplete backup directory: {ex.Message}");
        }
    }
    
    private void CleanupObsoleteFiles(BackupManifest currentManifest)
    {
        // Only cleanup in sync mode with an existing manifest
        if (Config.BackupsToRotate != 1 || _previousBackupManifest == null)
            return;

        CleanupObsoleteEntries(Config.BackupDirectory, _previousBackupManifest, currentManifest, Logger);
    }

    internal static void CleanupObsoleteEntries(
        string backupDirectory,
        BackupManifest previousBackupManifest,
        BackupManifest currentManifest,
        ILogger logger)
    {
        logger.Info("=> Checking for obsolete files to remove");
        var filesToDelete = previousBackupManifest.Files
            .Where(entry => !currentManifest.Files.ContainsKey(entry.Key))
            .ToList();
        
        if (filesToDelete.Count == 0)
            logger.Info("=> No obsolete files found");

        // Delete obsolete files
        var deletedCount = 0;
        foreach (var entry in filesToDelete)
        {
            var relativePath = entry.Key;
            string fullPath;
            try
            {
                fullPath = PathSafety.GetContainedPath(backupDirectory, relativePath);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
            {
                logger.Warn($"Ignoring unsafe obsolete manifest path '{relativePath}': {ex.Message}");
                continue;
            }

            if (File.Exists(fullPath))
            {
                try
                {
                    File.Delete(fullPath);
                    deletedCount++;
                    logger.Info($"[DELETED] Removed obsolete file: {relativePath}");
                }
                catch (Exception ex)
                {
                    logger.Warn($"Failed to delete obsolete file {fullPath}: {ex.Message}");
                    currentManifest.AddFile(relativePath, entry.Value);
                }
            }
        }
        
        if (deletedCount > 0)
            logger.Info($"=> Removed {deletedCount} obsolete file(s)");

        var foldersToDelete = previousBackupManifest.Folders
            .Where(entry => !currentManifest.Folders.ContainsKey(entry.Key))
            .OrderByDescending(entry => entry.Key.Count(character => character is '/' or '\\'))
            .ToList();
        var deletedFolderCount = 0;
        foreach (var entry in foldersToDelete)
        {
            string fullPath;
            try
            {
                fullPath = PathSafety.GetContainedPath(backupDirectory, entry.Key);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
            {
                logger.Warn($"Ignoring unsafe obsolete manifest folder '{entry.Key}': {ex.Message}");
                continue;
            }

            if (!Directory.Exists(fullPath)) continue;

            try
            {
                // Never recurse here: unexpected local content must be preserved.
                Directory.Delete(fullPath, false);
                deletedFolderCount++;
                logger.Info($"[DELETED] Removed obsolete empty folder: {entry.Key}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warn($"Preserving non-empty or inaccessible obsolete folder {fullPath}: {ex.Message}");
                currentManifest.AddFolder(entry.Key, entry.Value);
            }
        }

        if (deletedFolderCount > 0)
            logger.Info($"=> Removed {deletedFolderCount} obsolete empty folder(s)");
    }


    /*
     * Filters down ApiClient.GetProjects() (all projects) based on commandline parameters --projectstobackup
     * and --projectstoexclude. Will filter based on either project name or project id. As project name can change
     * the project id is the recommended way.
     */
    internal List<Project> FilterProjects(IEnumerable<Project> projects)
    {
        var filteredProjects = new List<Project>();
        foreach (var project in projects)
        {
            if (Config.ProjectsToExclude.Any(selector => ProjectMatchesSelector(project, selector)))
                continue;

            if (Config.ProjectsToBackup.Count == 0 ||
                Config.ProjectsToBackup.Any(selector => ProjectMatchesSelector(project, selector)))
                filteredProjects.Add(project);
        }

        return filteredProjects;
    }

    internal static void ValidateRequestedProjects(
        IReadOnlyCollection<Project> accessibleProjects,
        IReadOnlyCollection<string> requestedSelectors)
    {
        var unmatched = requestedSelectors
            .Where(selector => !accessibleProjects.Any(project => ProjectMatchesSelector(project, selector)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unmatched.Count > 0)
            throw new InvalidOperationException(
                $"Requested project selectors did not match accessible projects: {string.Join(", ", unmatched)}");
    }

    private static bool ProjectMatchesSelector(Project project, string selector)
    {
        var value = selector.Trim();
        var bareSelector = value.StartsWith("b.", StringComparison.OrdinalIgnoreCase) ? value[2..] : value;
        var bareProjectId = project.ProjectId.StartsWith("b.", StringComparison.OrdinalIgnoreCase)
            ? project.ProjectId[2..]
            : project.ProjectId;
        return string.Equals(project.Name, value, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(project.ProjectId, value, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(bareProjectId, bareSelector, StringComparison.OrdinalIgnoreCase);
    }

    private void LogIncrementalBackupStats()
    {
        var stats = ApiClient.GetIncrementalStats();
        if (stats.copied > 0 || stats.downloaded > 0)
        {
            Logger.Info("=================================================================================");
            Logger.Info("=> Incremental Backup Statistics:");
            Logger.Info($"    Files copied from previous backup: {stats.copied} ({FormatBytes(stats.bytesCopied)})");
            Logger.Info(
                $"    Files downloaded from Autodesk: {stats.downloaded} ({FormatBytes(stats.bytesDownloaded)})");
            Logger.Info($"    Total files processed: {stats.copied + stats.downloaded}");

            if (stats.copied > 0)
            {
                var timeSaved = EstimateTimeSaved(stats.bytesCopied);
                Logger.Info($"    Estimated time saved: {timeSaved}");
                Logger.Info($"    Bandwidth saved: {FormatBytes(stats.bytesCopied)}");
                
                // Show efficiency percentage
                var totalBytes = stats.bytesCopied + stats.bytesDownloaded;
                if (totalBytes > 0)
                {
                    var efficiencyPercent = (stats.bytesCopied * 100.0) / totalBytes;
                    // If it rounds to 100% but we downloaded files, show 99.99% to be clear
                    if (Math.Round(efficiencyPercent, 2) >= 100.0 && stats.bytesDownloaded > 0)
                    {
                        efficiencyPercent = 99.99;
                    }
                    Logger.Info($"    Incremental efficiency: {efficiencyPercent:F2}% data reused from previous backup");
                }
            }

            Logger.Info("=================================================================================");
        }
    }

    private string FormatBytes(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        var order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }

        return $"{len:0.##} {sizes[order]}";
    }

    private string EstimateTimeSaved(long bytesCopied)
    {
        // Estimate based on 5 MB/s download speed (adjust based on your typical speeds)
        double estimatedDownloadSpeed = 5 * 1024 * 1024; // 5 MB/s in bytes
        var secondsSaved = bytesCopied / estimatedDownloadSpeed;
        var timeSaved = TimeSpan.FromSeconds(secondsSaved);

        if (timeSaved.TotalHours >= 1)
            return $"{timeSaved.Hours}h {timeSaved.Minutes}m";
        if (timeSaved.TotalMinutes >= 1)
            return $"{timeSaved.Minutes}m {timeSaved.Seconds}s";
        return $"{timeSaved.Seconds}s";
    }
    
    private string GetIncrementalBackupStatsHtml()
    {
        var stats = ApiClient.GetIncrementalStats();
        if (stats.copied == 0 && stats.downloaded == 0)
            return string.Empty;
        
        var html = new List<string>();
        html.Add("<hr>");
        html.Add("<h3>Incremental Backup Statistics</h3>");
        html.Add("<table style='border-collapse: collapse; margin: 10px 0;'>");
        
        // Data copied from previous backup
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Data copied from previous backup:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{stats.copied} files ({FormatBytes(stats.bytesCopied)})</td></tr>");
        
        // Data downloaded from Autodesk
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Data downloaded from Autodesk:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{stats.downloaded} files ({FormatBytes(stats.bytesDownloaded)})</td></tr>");
        
        // Total files processed
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Total files processed:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{stats.copied + stats.downloaded}</td></tr>");
        
        if (stats.copied > 0)
        {
            // Bandwidth saved
            html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Bandwidth saved:</strong></td>");
            html.Add($"<td style='padding: 5px;'>{FormatBytes(stats.bytesCopied)}</td></tr>");
            
            // Estimated time saved
            var timeSaved = EstimateTimeSaved(stats.bytesCopied);
            html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Estimated time saved:</strong></td>");
            html.Add($"<td style='padding: 5px;'>{timeSaved}</td></tr>");
            
            // Efficiency percentage
            var totalBytes = stats.bytesCopied + stats.bytesDownloaded;
            if (totalBytes > 0)
            {
                var efficiencyPercent = (stats.bytesCopied * 100.0) / totalBytes;
                // If it rounds to 100% but we downloaded files, show 99.99% to be clear
                if (Math.Round(efficiencyPercent, 2) >= 100.0 && stats.bytesDownloaded > 0)
                {
                    efficiencyPercent = 99.99;
                }
                html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Incremental efficiency:</strong></td>");
                html.Add($"<td style='padding: 5px;'>{efficiencyPercent:F2}% data reused from previous backup</td></tr>");
            }
        }
        
        html.Add("</table>");
        
        return string.Join("", html);
    }
    
    private void LogPipelineEfficiencyStats()
    {
        if (_projectsProcessed == 0)
            return;
            
        var totalPipelineTime = _totalDownloadTime + _totalWaitTime;
        if (totalPipelineTime == TimeSpan.Zero)
            return;
            
        var efficiencyPercent = (_totalDownloadTime.TotalSeconds / totalPipelineTime.TotalSeconds) * 100;
        var averageWaitTime = _projectsProcessed > 1 ? 
            TimeSpan.FromSeconds(_totalWaitTime.TotalSeconds / (_projectsProcessed - 1)) : 
            TimeSpan.Zero;
        
        Logger.Info("=================================================================================");
        Logger.Info("=> Pipeline Efficiency Statistics:");
        Logger.Info($"    Total pipeline time: {FormatTimeSpan(totalPipelineTime)}");
        Logger.Info($"    Active download time: {FormatTimeSpan(_totalDownloadTime)} ({efficiencyPercent:F1}%)");
        Logger.Info($"    Wait time (idle): {FormatTimeSpan(_totalWaitTime)} ({(100 - efficiencyPercent):F1}%)");
        Logger.Info($"    Projects processed: {_projectsProcessed}");
        
        if (_projectsProcessed > 1)
        {
            Logger.Info($"    Average wait between projects: {FormatTimeSpan(averageWaitTime)}");
        }
        
        if (_totalWaitTime.TotalMinutes > 1)
        {
            Logger.Info($"    Note: {FormatTimeSpan(_totalWaitTime)} spent waiting for project enumeration");
        }
        
        Logger.Info("=================================================================================");
    }
    
    private string GetPipelineEfficiencyHtml()
    {
        if (_projectsProcessed == 0)
            return string.Empty;
            
        var totalPipelineTime = _totalDownloadTime + _totalWaitTime;
        if (totalPipelineTime == TimeSpan.Zero)
            return string.Empty;
            
        var efficiencyPercent = (_totalDownloadTime.TotalSeconds / totalPipelineTime.TotalSeconds) * 100;
        var averageWaitTime = _projectsProcessed > 1 ? 
            TimeSpan.FromSeconds(_totalWaitTime.TotalSeconds / (_projectsProcessed - 1)) : 
            TimeSpan.Zero;
        
        var html = new List<string>();
        html.Add("<hr>");
        html.Add("<h3>Pipeline Efficiency Statistics</h3>");
        html.Add("<table style='border-collapse: collapse; margin: 10px 0;'>");
        
        // Total pipeline time
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Total pipeline time:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{FormatTimeSpan(totalPipelineTime)}</td></tr>");
        
        // Active download time
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Active download time:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{FormatTimeSpan(_totalDownloadTime)} ({efficiencyPercent:F1}%)</td></tr>");
        
        // Wait time
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Wait time (idle):</strong></td>");
        html.Add($"<td style='padding: 5px;'>{FormatTimeSpan(_totalWaitTime)} ({(100 - efficiencyPercent):F1}%)</td></tr>");
        
        // Projects processed
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Projects processed:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{_projectsProcessed}</td></tr>");
        
        if (_projectsProcessed > 1)
        {
            // Average wait time
            html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Average wait between projects:</strong></td>");
            html.Add($"<td style='padding: 5px;'>{FormatTimeSpan(averageWaitTime)}</td></tr>");
        }
        
        // Pipeline efficiency
        html.Add($"<tr><td style='padding: 5px 15px 5px 0;'><strong>Pipeline efficiency:</strong></td>");
        html.Add($"<td style='padding: 5px;'>{efficiencyPercent:F1}% time spent downloading</td></tr>");
        
        html.Add("</table>");
        
        return string.Join("", html);
    }
    
    private string FormatTimeSpan(TimeSpan timeSpan)
    {
        if (timeSpan.TotalHours >= 1)
            return $"{(int)timeSpan.TotalHours:D2}:{timeSpan.Minutes:D2}:{timeSpan.Seconds:D2}";
        if (timeSpan.TotalMinutes >= 1)
            return $"{(int)timeSpan.TotalMinutes:D2}:{timeSpan.Seconds:D2}";
        return $"{timeSpan.TotalSeconds:F1}s";
    }

    private BackupManifest? LoadPreviousBackupManifest(string backupRoot)
    {
        try
        {
            // Get all backup directories (matching timestamp pattern)
            var backupDirectories = GetValidBackupDirectories(backupRoot);

            if (backupDirectories.Count == 0)
            {
                Logger.Info("=> No previous backups found, performing full backup");
                return null;
            }

            // Timestamp names sort chronologically and survive directory copies better than creation metadata.
            var mostRecentBackup = backupDirectories
                .OrderByDescending(d => d.Name, StringComparer.Ordinal)
                .FirstOrDefault();

            if (mostRecentBackup == null)
            {
                Logger.Info("=> No previous backups found, performing full backup");
                return null;
            }

            var manifestPath = Path.Combine(mostRecentBackup.FullName, "BackupManifest.json");
            if (!File.Exists(manifestPath))
            {
                Logger.Info($"=> Previous backup at {mostRecentBackup.Name} has no manifest, performing full backup");
                return null;
            }

            var manifest = BackupManifest.LoadFromFile(manifestPath, _pathComparer);
            if (manifest != null)
            {
                // Validate the manifest by checking if at least some files exist
                var isValid = false;
                var filesToCheck = Math.Min(10, manifest.Files.Count); // Check up to 10 files
                var filesChecked = 0;

                foreach (var kvp in manifest.Files.Take(filesToCheck))
                {
                    string fullPath;
                    try
                    {
                        fullPath = PathSafety.GetContainedPath(mostRecentBackup.FullName, kvp.Key);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
                    {
                        Logger.Warn($"Ignoring unsafe path in previous manifest: {ex.Message}");
                        filesChecked++;
                        continue;
                    }

                    if (File.Exists(fullPath))
                    {
                        isValid = true;
                        break;
                    }

                    filesChecked++;
                }

                if (!isValid && filesChecked > 0)
                {
                    Logger.Warn("Previous backup manifest appears invalid (no files found), performing full backup");
                    return null;
                }

                Logger.Info($"=> Using previous backup from {mostRecentBackup.Name} for incremental sync");
                manifest.BackupDirectory = mostRecentBackup.FullName; // Update to actual directory path
            }

            return manifest;
        }
        catch (FileNotFoundException ex)
        {
            Logger.Warn($"Previous manifest file not found: {ex.Message}");
            return null;
        }
        catch (JsonException ex)
        {
            Logger.Warn($"Failed to parse previous manifest JSON: {ex.Message}");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Logger.Warn($"Access denied to previous manifest: {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Unexpected error loading previous manifest: {ex.Message}");
            return null;
        }
    }

    internal BackupManifest? LoadSyncManifestOrRequireEmptyDestination(string backupDirectory)
    {
        var syncManifestPath = PathSafety.GetContainedPath(backupDirectory, "BackupManifest.json");
        if (PathSafety.IsLink(syncManifestPath))
            throw new InvalidOperationException(
                "The in-place sync manifest cannot be a symbolic link or reparse point.");

        if (File.Exists(syncManifestPath))
        {
            var syncManifest = BackupManifest.LoadFromFile(syncManifestPath, _pathComparer) ??
                               throw new InvalidDataException(
                                   "The in-place sync manifest could not be loaded.");
            syncManifest.EnsureMatchesSource(Config.AccountId, Config.HubId);
            syncManifest.BackupDirectory = backupDirectory;
            Logger.Info("=> Using existing account-bound manifest from sync directory for incremental update");
            return syncManifest;
        }

        var hasUnexpectedContent = Directory.EnumerateFileSystemEntries(backupDirectory)
            .Any(entry =>
                !Path.GetFileName(entry).Equals(
                    ".forma-backup.lock",
                    StringComparison.OrdinalIgnoreCase));
        if (hasUnexpectedContent)
            throw new InvalidOperationException(
                "In-place sync requires an empty dedicated destination or a valid account-bound Forma Backup manifest.");

        Logger.Info("=> Empty sync directory confirmed; performing initial sync");
        return null;
    }

    public static void ValidateDryRunDestination(string backupDirectory)
    {
        if (!Directory.Exists(backupDirectory)) return;

        var containsUserContent = Directory.EnumerateFileSystemEntries(backupDirectory).Any(entry =>
            !Path.GetFileName(entry).Equals(".forma-backup.lock", StringComparison.OrdinalIgnoreCase) ||
            PathSafety.IsLink(entry) ||
            Directory.Exists(entry));
        if (containsUserContent)
            throw new InvalidOperationException(
                "Dry run requires a dedicated empty destination so it cannot overwrite or rotate an existing backup.");
    }

    private BackupManifest GenerateBackupManifest(List<ProjectBackup> projects)
    {
        var manifest = BuildBackupManifest(
            projects,
            _previousBackupManifest,
            Config.BackupsToRotate == 1,
            Config.BackupDirectory,
            _pathComparer);
        manifest.BindToSource(Config.AccountId, Config.HubId);
        return manifest;
    }

    internal static BackupManifest BuildBackupManifest(
        IReadOnlyCollection<ProjectBackup> projects,
        BackupManifest? previousBackupManifest,
        bool isSyncMode,
        string backupDirectory,
        StringComparer? pathComparer = null)
    {
        var manifest = new BackupManifest(pathComparer ?? StringComparer.Ordinal)
        {
            BackupDate = DateTime.Now,
            BackupDirectory = backupDirectory
        };

        var successfulProjectIds = projects
            .Where(project => project.EnumerationSucceeded && project.DownloadSucceeded)
            .Select(project => project.ProjectId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (isSyncMode && previousBackupManifest != null)
        {
            foreach (var previousEntry in previousBackupManifest.Files)
            {
                var projectId = previousEntry.Value.ProjectId;
                var replacedBySuccessfulRun = successfulProjectIds.Contains(projectId);

                if (!replacedBySuccessfulRun)
                    manifest.AddFile(previousEntry.Key, previousEntry.Value);
            }

            foreach (var previousEntry in previousBackupManifest.Folders)
            {
                var projectId = previousEntry.Value.ProjectId;
                var replacedBySuccessfulRun = successfulProjectIds.Contains(projectId);

                if (!replacedBySuccessfulRun)
                    manifest.AddFolder(previousEntry.Key, previousEntry.Value);
            }
        }

        foreach (var project in projects.Where(project =>
                     project.EnumerationSucceeded && project.DownloadSucceeded))
        {
            manifest.AddFolder(project.BackupDirectoryName, new FolderManifestEntry
            {
                ProjectId = project.ProjectId
            });

            if (project.RootFolder is not null)
            {
                var folders = new[] { project.RootFolder }.Concat(project.SubfoldersRecursive);
                foreach (var folder in folders)
                {
                    var folderRelativePath = Path.Combine(
                            project.BackupDirectoryName,
                            folder.GetPath()[1..])
                        .Replace('\\', '/');
                    manifest.AddFolder(folderRelativePath, new FolderManifestEntry
                    {
                        FolderId = folder.FolderId,
                        ProjectId = project.ProjectId
                    });
                }
            }

            foreach (var file in project.FilesRecursive)
            {
                // Use sanitized project name and normalize path separators for consistent manifest keys
                var relativePath = Path.Combine(project.BackupDirectoryName, file.GetPath()[1..])
                    .Replace('\\', '/');

                var entry = new FileManifestEntry
                {
                    FileId = file.FileId,
                    VersionNumber = file.VersionNumber,
                    LastModifiedTime = file.LastModifiedTime,
                    StorageSize = file.StorageSize,
                    ContentSha256 = file.ContentSha256,
                    Name = file.Name,
                    ProjectId = project.ProjectId
                };
                manifest.AddFile(relativePath, entry);
            }
        }

        return manifest;
    }

    private void SaveBackupManifest(BackupManifest manifest)
    {
        var manifestPath = Path.Combine(Config.BackupDirectory, "BackupManifest.json");
        manifest.SaveToFile(manifestPath);
        Logger.Info($"=> Backup manifest saved to {manifestPath}");
    }
}
