using System;
using System.IO;
using System.Linq;
using FormaBackup.ApiClient;
using FormaBackup.ApiClient.Entities;
using FormaBackup.Backup.Entities;
using FluentAssertions;
using Library.Logger;
using NSubstitute;
using Xunit;
using ApiFile = FormaBackup.ApiClient.Entities.File;
using File = System.IO.File;

namespace FormaBackup.Backup.UnitTests;

public class SyncConflictQuarantineTests
{
    private const string AccountId = "7c38872a-5127-4a95-b9ee-4014256e29ad";

    [Fact]
    public void FileToFolderChange_Should_ConvergeAfterCommit()
    {
        var root = CreateTemporaryRoot();
        var destination = Path.Combine(root, "Project", "Node");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "old-file");
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project", FolderEntry("project"));
        previous.AddFile("Project/Node", FileEntry("project"));
        var project = CreateProject("Project", "Node");

        try
        {
            var plan = SyncPathPlan.Create(project, StringComparer.Ordinal);
            var quarantine = SyncConflictQuarantine.Prepare(
                plan, previous, root, StringComparer.Ordinal, Substitute.For<ILogger>());

            File.Exists(destination).Should().BeFalse();
            Directory.CreateDirectory(destination);
            quarantine.Commit();

            Directory.Exists(destination).Should().BeTrue();
            Directory.Exists(quarantine.QuarantineRoot).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void FolderToFileChange_Should_ConvergeAfterCommit()
    {
        var root = CreateTemporaryRoot();
        var destination = Path.Combine(root, "Project", "Project Files", "Node");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "old.txt"), "old");
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project", FolderEntry("project"));
        previous.AddFolder("Project/Project Files", FolderEntry("project"));
        previous.AddFolder("Project/Project Files/Node", FolderEntry("project"));
        previous.AddFile("Project/Project Files/Node/old.txt", FileEntry("project"));
        var project = CreateProject("Project", "Project Files", "Node");

        try
        {
            var plan = SyncPathPlan.Create(project, StringComparer.Ordinal);
            var quarantine = SyncConflictQuarantine.Prepare(
                plan, previous, root, StringComparer.Ordinal, Substitute.For<ILogger>());

            Directory.Exists(destination).Should().BeFalse();
            File.WriteAllText(destination, "new-file");
            quarantine.Commit();

            File.ReadAllText(destination).Should().Be("new-file");
            Directory.Exists(quarantine.QuarantineRoot).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void FailedReplacement_Should_RestorePreviousObject_AndPreserveAttemptContent()
    {
        var root = CreateTemporaryRoot();
        var destination = Path.Combine(root, "Project", "Node");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "old-file");
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project", FolderEntry("project"));
        previous.AddFile("Project/Node", FileEntry("project"));
        var project = CreateProject("Project", "Node");

        try
        {
            var plan = SyncPathPlan.Create(project, StringComparer.Ordinal);
            var quarantine = SyncConflictQuarantine.Prepare(
                plan, previous, root, StringComparer.Ordinal, Substitute.For<ILogger>());
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "partial.txt"), "partial");

            quarantine.Rollback();

            File.ReadAllText(destination).Should().Be("old-file");
            Directory.GetFiles(quarantine.QuarantineRoot, "partial.txt", SearchOption.AllDirectories)
                .Should().ContainSingle();
            previous.Files.Should().ContainKey("Project/Node");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PathPlan_Should_RejectAliasesBeforeDownload()
    {
        var project = CreateProject("Project", "Project Files", "Drawing.rvt", "drawing.rvt");

        Action act = () => SyncPathPlan.Create(project, StringComparer.OrdinalIgnoreCase);

        act.Should().Throw<InvalidDataException>().WithMessage("*alias*");
        project.FilesRecursive.Should().OnlyContain(file => !file.Downloaded);
    }

    [Fact]
    public void Prepare_Should_QuarantineUntrackedFile_AndAllowSyncToConverge()
    {
        var root = CreateTemporaryRoot();
        var destination = Path.Combine(root, "Project", "Project Files", "Drawing.rvt");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "local-only");
        var previous = new BackupManifest(StringComparer.Ordinal);
        var project = CreateProject("Project", "Project Files", "Drawing.rvt");

        try
        {
            var plan = SyncPathPlan.Create(project, StringComparer.Ordinal);
            var quarantine = SyncConflictQuarantine.Prepare(
                plan, previous, root, StringComparer.Ordinal, Substitute.For<ILogger>());
            File.Exists(destination).Should().BeFalse();

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllText(destination, "remote-current");
            quarantine.Commit();

            File.ReadAllText(destination).Should().Be("remote-current");
            Directory.GetFiles(quarantine.QuarantineRoot, "*", SearchOption.AllDirectories)
                .Select(File.ReadAllText)
                .Should().Contain("local-only");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void InterruptedFileToFolderChange_Should_BeRecoverableWithOldManifest()
    {
        var root = CreateTemporaryRoot();
        var destination = Path.Combine(root, "Project", "Node");
        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "partial.txt"), "partial-folder");
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project", FolderEntry("project"));
        previous.AddFile("Project/Node", FileEntry("project"));
        var project = CreateProject("Project", "Node");

        try
        {
            var plan = SyncPathPlan.Create(project, StringComparer.Ordinal);
            var quarantine = SyncConflictQuarantine.Prepare(
                plan, previous, root, StringComparer.Ordinal, Substitute.For<ILogger>());
            Directory.CreateDirectory(destination);
            quarantine.Commit();

            Directory.Exists(destination).Should().BeTrue();
            Directory.GetFiles(quarantine.QuarantineRoot, "partial.txt", SearchOption.AllDirectories)
                .Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void InterruptedFolderToFileChange_Should_BeRecoverableWithOldManifest()
    {
        var root = CreateTemporaryRoot();
        var destination = Path.Combine(root, "Project", "Project Files", "Node");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllText(destination, "partial-file");
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project", FolderEntry("project"));
        previous.AddFolder("Project/Project Files", FolderEntry("project"));
        previous.AddFolder("Project/Project Files/Node", FolderEntry("project"));
        var project = CreateProject("Project", "Project Files", "Node");

        try
        {
            var plan = SyncPathPlan.Create(project, StringComparer.Ordinal);
            var quarantine = SyncConflictQuarantine.Prepare(
                plan, previous, root, StringComparer.Ordinal, Substitute.For<ILogger>());
            File.WriteAllText(destination, "remote-current");
            quarantine.Commit();

            File.ReadAllText(destination).Should().Be("remote-current");
            Directory.GetFiles(quarantine.QuarantineRoot, "*", SearchOption.AllDirectories)
                .Select(File.ReadAllText)
                .Should().Contain("partial-file");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string CreateTemporaryRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-conflict-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static ProjectBackup CreateProject(
        string directoryName,
        string rootFolderName,
        params string[] fileNames)
    {
        var client = TwoLeggedApiClient.Configure()
            .WithClientId("unit-test-client")
            .AndClientSecret("unit-test-secret")
            .ForAccount(AccountId)
            .Create();
        var rootFolder = new Folder(client)
        {
            Name = rootFolderName,
            FolderId = "root-folder",
            ParentFolderId = "root-g",
            ProjectId = "project"
        };
        foreach (var fileName in fileNames)
            rootFolder.Files.Add(new ApiFile
            {
                Name = fileName,
                FileId = $"file-{fileName}",
                ProjectId = "project",
                ParentFolder = rootFolder
            });

        return new ProjectBackup(client)
        {
            ProjectId = "project",
            Name = directoryName,
            BackupDirectoryName = directoryName,
            RootFolderId = rootFolder.FolderId,
            RootFolder = rootFolder,
            EnumerationSucceeded = true
        };
    }

    private static FileManifestEntry FileEntry(string projectId) => new()
    {
        FileId = $"{projectId}-file",
        ProjectId = projectId,
        Name = "entry",
        VersionNumber = 1
    };

    private static FolderManifestEntry FolderEntry(string projectId) => new() { ProjectId = projectId };
}
