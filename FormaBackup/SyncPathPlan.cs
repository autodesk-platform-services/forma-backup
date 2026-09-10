using FormaBackup.ApiClient;
using FormaBackup.ApiClient.Entities;
using FormaBackup.Backup.Entities;
using Library.Logger;
using File = System.IO.File;

namespace FormaBackup.Backup;

internal sealed class SyncPathPlan
{
    private SyncPathPlan(HashSet<string> filePaths, HashSet<string> folderPaths)
    {
        FilePaths = filePaths;
        FolderPaths = folderPaths;
    }

    public HashSet<string> FilePaths { get; }
    public HashSet<string> FolderPaths { get; }

    public static SyncPathPlan Create(ProjectBackup project, StringComparer pathComparer)
    {
        var filePaths = new HashSet<string>(pathComparer);
        var folderPaths = new HashSet<string>(pathComparer);

        AddUnique(folderPaths, project.BackupDirectoryName, "folder");
        if (project.RootFolder is not null)
        {
            foreach (var folder in new[] { project.RootFolder }.Concat(project.SubfoldersRecursive))
                AddUnique(folderPaths, ProjectPath(project, folder.GetPath()[1..]), "folder");
        }

        foreach (var file in project.FilesRecursive)
            AddUnique(filePaths, ProjectPath(project, file.GetPath()[1..]), "file");

        if (filePaths.Overlaps(folderPaths))
            throw new InvalidDataException(
                "The Autodesk project contains file and folder paths that alias on the backup filesystem.");

        return new SyncPathPlan(filePaths, folderPaths);
    }

    private static string ProjectPath(ProjectBackup project, string childPath)
    {
        return PathSafety.NormalizeManifestPath(Path.Combine(project.BackupDirectoryName, childPath));
    }

    private static void AddUnique(HashSet<string> paths, string path, string type)
    {
        var normalizedPath = PathSafety.NormalizeManifestPath(path);
        if (!paths.Add(normalizedPath))
            throw new InvalidDataException(
                $"The Autodesk project contains {type} paths that alias on the backup filesystem.");
    }
}

internal sealed class SyncConflictQuarantine
{
    private readonly string _backupDirectory;
    private readonly string _quarantineRoot;
    private readonly BackupManifest _previousManifest;
    private readonly ILogger _logger;
    private readonly List<Conflict> _conflicts = new();
    private bool _finished;

    private SyncConflictQuarantine(
        string backupDirectory,
        BackupManifest previousManifest,
        ILogger logger)
    {
        _backupDirectory = backupDirectory;
        _previousManifest = previousManifest;
        _logger = logger;
        _quarantineRoot = PathSafety.GetContainedPath(
            backupDirectory,
            $".forma-backup-conflicts-{Guid.NewGuid():N}");
    }

    internal string QuarantineRoot => _quarantineRoot;

    public static SyncConflictQuarantine Prepare(
        SyncPathPlan currentPaths,
        BackupManifest previousManifest,
        string backupDirectory,
        StringComparer pathComparer,
        ILogger logger)
    {
        var transaction = new SyncConflictQuarantine(backupDirectory, previousManifest, logger);
        var candidates = transaction.GetUntrackedConflicts(currentPaths)
            .Concat(previousManifest.Files.Keys
                .Where(currentPaths.FolderPaths.Contains)
                .Select(path => new ConflictCandidate(
                    path,
                    PreviousWasDirectory: false,
                    ForcePreserve: false)))
            .Concat(previousManifest.Folders.Keys
                .Where(currentPaths.FilePaths.Contains)
                .Select(path => new ConflictCandidate(
                    path,
                    PreviousWasDirectory: true,
                    ForcePreserve: false)))
            .OrderBy(candidate => PathDepth(candidate.RelativePath))
            .ToList();

        var selected = new List<ConflictCandidate>();
        foreach (var candidate in candidates)
        {
            if (selected.Any(parent => IsSameOrAncestor(parent.RelativePath, candidate.RelativePath, pathComparer)))
                continue;
            selected.Add(candidate);
        }

        try
        {
            foreach (var candidate in selected)
                transaction.MovePreviousObject(candidate);
            return transaction;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public void Commit()
    {
        if (_finished) return;

        foreach (var conflict in _conflicts)
        {
            if (conflict.PreserveOnCommit)
            {
                _logger.Warn(
                    $"Preserved superseded or untracked local content in {conflict.QuarantinePath}");
                continue;
            }

            try
            {
                DeleteObject(conflict.QuarantinePath);
                DeleteEmptyAncestors(Path.GetDirectoryName(conflict.QuarantinePath), _quarantineRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Warn($"Unable to remove quarantined superseded content: {ex.Message}");
            }
        }

        _finished = true;
        try
        {
            DeleteRootIfEmpty(_quarantineRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"Unable to remove an empty conflict-quarantine directory: {ex.Message}");
        }
    }

    public void Rollback()
    {
        if (_finished) return;

        List<Exception> failures = new();
        foreach (var conflict in _conflicts.AsEnumerable().Reverse())
        {
            try
            {
                if (PathSafety.IsLink(conflict.OriginalPath))
                    throw new InvalidOperationException(
                        "A symbolic link appeared at a type-conflict destination during backup.");

                if (File.Exists(conflict.OriginalPath) || Directory.Exists(conflict.OriginalPath))
                {
                    var failedCurrentPath = PathSafety.GetContainedPath(
                        _quarantineRoot,
                        Path.Combine("failed-current", conflict.RelativePath));
                    Directory.CreateDirectory(Path.GetDirectoryName(failedCurrentPath)!);
                    MoveObject(conflict.OriginalPath, failedCurrentPath);
                    _logger.Warn($"Preserved incomplete replacement content in {failedCurrentPath}");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(conflict.OriginalPath)!);
                MoveObject(conflict.QuarantinePath, conflict.OriginalPath);
                DeleteEmptyAncestors(Path.GetDirectoryName(conflict.QuarantinePath), _quarantineRoot);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
                _logger.Error(ex, "Failed to restore a quarantined type-conflict path.");
            }
        }

        _finished = failures.Count == 0;
        try
        {
            DeleteRootIfEmpty(_quarantineRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"Unable to remove an empty conflict-quarantine directory: {ex.Message}");
        }
        if (failures.Count > 0)
            throw new AggregateException(
                "Forma Backup could not restore one or more quarantined paths after a failed project backup.",
                failures);
    }

    private void MovePreviousObject(ConflictCandidate candidate)
    {
        var originalPath = PathSafety.GetContainedPath(_backupDirectory, candidate.RelativePath);
        var fileExists = File.Exists(originalPath);
        var directoryExists = Directory.Exists(originalPath);
        if (!fileExists && !directoryExists) return;

        if (candidate.PreviousWasDirectory != directoryExists ||
            candidate.PreviousWasDirectory == fileExists)
            throw new InvalidOperationException(
                "A sync-conflict path changed type during preflight.");

        var preserveOnCommit = candidate.ForcePreserve ||
                               candidate.PreviousWasDirectory && ContainsUntrackedContent(originalPath);
        var quarantinePath = PathSafety.GetContainedPath(
            _quarantineRoot,
            Path.Combine("previous", candidate.RelativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(quarantinePath)!);
        MoveObject(originalPath, quarantinePath);
        _conflicts.Add(new Conflict(
            candidate.RelativePath,
            originalPath,
            quarantinePath,
            preserveOnCommit));
        _logger.Info($"Quarantined local file/folder conflict: {candidate.RelativePath}");
    }

    private IEnumerable<ConflictCandidate> GetUntrackedConflicts(SyncPathPlan currentPaths)
    {
        foreach (var relativePath in currentPaths.FilePaths)
        {
            var destination = PathSafety.GetContainedPath(_backupDirectory, relativePath);
            if (File.Exists(destination) && !_previousManifest.Files.ContainsKey(relativePath))
                yield return new ConflictCandidate(
                    relativePath,
                    PreviousWasDirectory: false,
                    ForcePreserve: true);
            else if (Directory.Exists(destination) && !_previousManifest.Folders.ContainsKey(relativePath))
                yield return new ConflictCandidate(
                    relativePath,
                    PreviousWasDirectory: true,
                    ForcePreserve: true);
        }

        foreach (var relativePath in currentPaths.FolderPaths)
        {
            var destination = PathSafety.GetContainedPath(_backupDirectory, relativePath);
            if (File.Exists(destination) && !_previousManifest.Files.ContainsKey(relativePath))
                yield return new ConflictCandidate(
                    relativePath,
                    PreviousWasDirectory: false,
                    ForcePreserve: true);
            else if (Directory.Exists(destination) && !_previousManifest.Folders.ContainsKey(relativePath))
                yield return new ConflictCandidate(
                    relativePath,
                    PreviousWasDirectory: true,
                    ForcePreserve: true);
        }
    }

    private bool ContainsUntrackedContent(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if (PathSafety.IsLink(entry))
                    throw new InvalidOperationException(
                        "A symbolic link or reparse point exists inside a tracked type-conflict folder.");

                var relativePath = PathSafety.NormalizeManifestPath(
                    Path.GetRelativePath(_backupDirectory, entry));
                if (Directory.Exists(entry))
                {
                    if (!_previousManifest.Folders.ContainsKey(relativePath)) return true;
                    pending.Push(entry);
                }
                else if (!_previousManifest.Files.ContainsKey(relativePath))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsSameOrAncestor(string parent, string candidate, StringComparer comparer)
    {
        if (comparer.Equals(parent, candidate)) return true;
        var prefix = parent.TrimEnd('/') + "/";
        return candidate.Length > prefix.Length &&
               comparer.Equals(candidate[..prefix.Length], prefix);
    }

    private static int PathDepth(string path) => path.Count(character => character == '/');

    private static void MoveObject(string source, string destination)
    {
        if (Directory.Exists(source))
            Directory.Move(source, destination);
        else
            File.Move(source, destination);
    }

    private static void DeleteObject(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    private static void DeleteEmptyAncestors(string? startDirectory, string root)
    {
        var current = startDirectory;
        while (!string.IsNullOrEmpty(current) && PathSafety.IsWithinRoot(root, current))
        {
            if (!Directory.Exists(current) || PathSafety.IsLink(current) ||
                Directory.EnumerateFileSystemEntries(current).Any())
                return;

            var isRoot = string.Equals(
                Path.GetFullPath(current),
                Path.GetFullPath(root),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var parent = Directory.GetParent(current)?.FullName;
            Directory.Delete(current);
            if (isRoot) return;
            current = parent;
        }
    }

    private static void DeleteRootIfEmpty(string root)
    {
        if (Directory.Exists(root) && !PathSafety.IsLink(root) &&
            !Directory.EnumerateFileSystemEntries(root).Any())
            Directory.Delete(root);
    }

    private sealed record ConflictCandidate(
        string RelativePath,
        bool PreviousWasDirectory,
        bool ForcePreserve);

    private sealed record Conflict(
        string RelativePath,
        string OriginalPath,
        string QuarantinePath,
        bool PreserveOnCommit);
}
