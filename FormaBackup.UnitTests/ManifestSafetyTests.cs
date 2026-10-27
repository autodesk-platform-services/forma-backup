using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FormaBackup.ApiClient;
using FormaBackup.ApiClient.Entities;
using FormaBackup.Backup.Entities;
using FluentAssertions;
using Library.Logger;
using NSubstitute;
using System.Text.Json;
using Xunit;
using ApiFile = FormaBackup.ApiClient.Entities.File;
using File = System.IO.File;

namespace FormaBackup.Backup.UnitTests;

public class ManifestSafetyTests
{
    private const string AccountId = "7c38872a-5127-4a95-b9ee-4014256e29ad";

    [Fact]
    public void BuildBackupManifest_Should_ReplaceSuccess_AndPreserveFailedOrAbsentProjects()
    {
        var previous = new BackupManifest(StringComparer.Ordinal);
        AddPreviousProject(previous, "project-a", "A/old.txt", "A/old-folder");
        AddPreviousProject(previous, "project-b", "B/keep.txt", "B/keep-folder");
        AddPreviousProject(previous, "project-c", "C/gone.txt", "C/gone-folder");
        var successful = CreateProject("project-a", "A", success: true, includeFile: true);
        var failed = CreateProject("project-b", "B", success: false, includeFile: false);

        var manifest = Backup.BuildBackupManifest(
            new[] { successful, failed },
            previous,
            isSyncMode: true,
            "/backup",
            StringComparer.Ordinal);

        manifest.Files.Should().ContainKey("A/Project Files/current.txt");
        manifest.Files.Should().NotContainKey("A/old.txt");
        manifest.Files.Should().ContainKey("B/keep.txt");
        manifest.Files.Should().ContainKey("C/gone.txt");
        manifest.Folders.Should().ContainKey("A/Project Files");
        manifest.Folders.Should().ContainKey("B/keep-folder");
        manifest.Folders.Should().ContainKey("C/gone-folder");
    }

    [Fact]
    public void FailedProjectManifest_Should_Preserve_ItsExistingFileDuringCleanup()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-failed-project-{Guid.NewGuid():N}");
        var existingPath = Path.Combine(root, "B", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(existingPath)!);
        File.WriteAllText(existingPath, "keep");
        var previous = new BackupManifest(StringComparer.Ordinal);
        AddPreviousProject(previous, "project-b", "B/keep.txt", "B");
        var failed = CreateProject("project-b", "B", success: false, includeFile: false);
        var current = Backup.BuildBackupManifest(
            new[] { failed },
            previous,
            isSyncMode: true,
            root,
            StringComparer.Ordinal);

        try
        {
            Backup.CleanupObsoleteEntries(root, previous, current, Substitute.For<ILogger>());

            File.ReadAllText(existingPath).Should().Be("keep");
            current.Files.Should().ContainKey("B/keep.txt");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void BuildBackupManifest_FilteredRun_Should_Preserve_UnselectedProjects()
    {
        var previous = new BackupManifest(StringComparer.Ordinal);
        AddPreviousProject(previous, "project-b", "B/keep.txt", "B/keep-folder");
        var selected = CreateProject("project-a", "A", success: true, includeFile: false);

        var manifest = Backup.BuildBackupManifest(
            new[] { selected },
            previous,
            isSyncMode: true,
            "/backup",
            StringComparer.Ordinal);

        manifest.Files.Should().ContainKey("B/keep.txt");
        manifest.Folders.Should().ContainKey("B/keep-folder");
    }

    [Fact]
    public void ProjectDirectoryAssignment_Should_NotReuse_PreservedOtherProjectRoot()
    {
        var previous = new BackupManifest(StringComparer.OrdinalIgnoreCase);
        previous.AddFolder("Old", FolderEntry("project-a"));
        previous.AddFile("Old/keep.txt", new FileManifestEntry
        {
            FileId = "old-file",
            ProjectId = "project-a",
            Name = "keep.txt"
        });
        var selected = CreateProject("project-b", "Old", success: false, includeFile: false);

        Backup.AssignProjectDirectoryNames(
            new[] { selected },
            new Project[] { selected },
            previous,
            preservePreviousProjectRoots: true,
            StringComparer.OrdinalIgnoreCase);

        selected.BackupDirectoryName.Should().NotBe("Old");
        previous.Files.Should().ContainKey("Old/keep.txt");
    }

    [Fact]
    public void ProjectDirectoryAssignment_Should_ResolveGeneratedAndNaturalNameCollision()
    {
        var first = CreateProject("project-a", "Foo", success: false, includeFile: false);
        var second = CreateProject("project-b", "Foo", success: false, includeFile: false);
        var generatedName = PathSafety.CreateStableDirectoryName(first.Name, first.ProjectId);
        var crafted = CreateProject("project-c", generatedName, success: false, includeFile: false);
        var selected = new[] { first, second, crafted };

        Backup.AssignProjectDirectoryNames(
            selected,
            selected.Cast<Project>(),
            previousManifest: null,
            preservePreviousProjectRoots: false,
            StringComparer.OrdinalIgnoreCase);

        var assignedNames = selected.Select(project => project.BackupDirectoryName).ToList();
        assignedNames.Distinct(StringComparer.OrdinalIgnoreCase)
            .Should().HaveCount(assignedNames.Count);
    }

    [Fact]
    public void CleanupObsoleteEntries_Should_Delete_Only_Tracked_ObsoleteEmptyFolders()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-folder-cleanup-{Guid.NewGuid():N}");
        var liveFolder = Path.Combine(root, "Project", "Live Empty");
        var obsoleteFolder = Path.Combine(root, "Project", "Deleted Empty");
        Directory.CreateDirectory(liveFolder);
        Directory.CreateDirectory(obsoleteFolder);
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project", FolderEntry("project"));
        previous.AddFolder("Project/Live Empty", FolderEntry("project"));
        previous.AddFolder("Project/Deleted Empty", FolderEntry("project"));
        var current = new BackupManifest(StringComparer.Ordinal);
        current.AddFolder("Project", FolderEntry("project"));
        current.AddFolder("Project/Live Empty", FolderEntry("project"));

        try
        {
            Backup.CleanupObsoleteEntries(root, previous, current, Substitute.For<ILogger>());

            Directory.Exists(liveFolder).Should().BeTrue();
            Directory.Exists(obsoleteFolder).Should().BeFalse();
            Directory.Exists(Path.Combine(root, "Project")).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CleanupObsoleteEntries_Should_Preserve_Untracked_LocalContent()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-folder-preserve-{Guid.NewGuid():N}");
        var obsoleteFolder = Path.Combine(root, "Project", "Obsolete");
        Directory.CreateDirectory(obsoleteFolder);
        File.WriteAllText(Path.Combine(obsoleteFolder, "local-note.txt"), "keep");
        var previous = new BackupManifest(StringComparer.Ordinal);
        previous.AddFolder("Project/Obsolete", FolderEntry("project"));
        var current = new BackupManifest(StringComparer.Ordinal);

        try
        {
            Backup.CleanupObsoleteEntries(root, previous, current, Substitute.For<ILogger>());

            File.ReadAllText(Path.Combine(obsoleteFolder, "local-note.txt")).Should().Be("keep");
            current.Folders.Should().ContainKey("Project/Obsolete");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Rotation_Should_Count_Only_ValidVersionedBackups()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-rotation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var oldest = CreateVersion(root, "2026-01-01_00-00-00", validManifest: true);
        var newer = CreateVersion(root, "2026-01-02_00-00-00", validManifest: true);
        var corrupt = CreateVersion(root, "2026-01-03_00-00-00", validManifest: false);
        var wrongAccount = CreateVersion(
            root,
            "2026-01-03_12-00-00",
            validManifest: true,
            accountId: "0f2883a5-6117-4224-9c80-c9310b6af111");
        var current = CreateVersion(root, "2026-01-04_00-00-00", validManifest: true);
        var backup = CreateBackup(root, backupsToRotate: 2);
        backup.Config.BackupDirectory = current;

        try
        {
            backup.RotateBackupDirectories();

            Directory.Exists(oldest).Should().BeFalse();
            Directory.Exists(newer).Should().BeTrue();
            Directory.Exists(current).Should().BeTrue();
            Directory.Exists(corrupt).Should().BeTrue();
            Directory.Exists(wrongAccount).Should().BeTrue();
            backup.GetValidBackupDirectories(root).Should().HaveCount(2);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MarkingIncompleteBackup_Should_NotPrune_OtherIncompleteDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-incomplete-boundary-{Guid.NewGuid():N}");
        var otherAccountFailure = Path.Combine(root, "failed-2026-01-01_00-00-00");
        var current = Path.Combine(root, "2026-01-02_00-00-00");
        Directory.CreateDirectory(otherAccountFailure);
        Directory.CreateDirectory(current);
        File.WriteAllText(
            Path.Combine(otherAccountFailure, ".forma-backup-incomplete"),
            "legacy or another account");
        var backup = CreateBackup(root, backupsToRotate: 2);
        backup.Config.BackupDirectory = current;

        try
        {
            backup.MarkIncompleteVersionedBackup();

            Directory.Exists(otherAccountFailure).Should().BeTrue();
            Directory.Exists(Path.Combine(root, "failed-2026-01-02_00-00-00")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void SaveToFile_Failure_Should_Not_Leave_A_TemporaryManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-manifest-failure-{Guid.NewGuid():N}");
        var destinationDirectory = Path.Combine(root, "BackupManifest.json");
        Directory.CreateDirectory(destinationDirectory);

        try
        {
            var manifest = new BackupManifest();
            manifest.BindToSource(AccountId, $"b.{AccountId}");
            Action act = () => manifest.SaveToFile(destinationDirectory);
            act.Should().Throw<Exception>().Where(exception => exception is IOException || exception is UnauthorizedAccessException);
            Directory.GetFileSystemEntries(root, "BackupManifest.json.tmp-*").Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManifestLoad_Should_Normalize_LegacyUnicodeKeys_AndPreventFalseCleanup()
    {
        const string composedRelativePath = "Project/Caf\u00e9.pdf";
        var decomposedRelativePath = composedRelativePath.Normalize(NormalizationForm.FormD);
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-unicode-{Guid.NewGuid():N}");
        var manifestPath = Path.Combine(root, "BackupManifest.json");
        var physicalFile = Path.Combine(root, "Project", "Caf\u00e9.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(physicalFile)!);
        File.WriteAllText(physicalFile, "keep");
        var serialized = new BackupManifest(StringComparer.Ordinal)
        {
            Files = new Dictionary<string, FileManifestEntry>(StringComparer.Ordinal)
            {
                [decomposedRelativePath] = new()
                {
                    FileId = "file-1",
                    ProjectId = "project-1",
                    Name = "Caf\u00e9.pdf",
                    StorageSize = 4,
                    VersionNumber = 1
                }
            }
        };
        serialized.BindToSource(AccountId, $"b.{AccountId}");
        serialized.SaveToFile(manifestPath);

        try
        {
            var previous = BackupManifest.LoadFromFile(manifestPath, StringComparer.Ordinal)!;
            var current = new BackupManifest(StringComparer.Ordinal);
            current.AddFile(composedRelativePath, previous.Files[composedRelativePath]);

            Backup.CleanupObsoleteEntries(root, previous, current, Substitute.For<ILogger>());

            File.ReadAllText(physicalFile).Should().Be("keep");
            previous.Files.Keys.Should().ContainSingle().Which.Should().Be(composedRelativePath);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManifestLoad_Should_Reject_CanonicallyCollidingLegacyKeys()
    {
        const string composedRelativePath = "Project/Caf\u00e9.pdf";
        var decomposedRelativePath = composedRelativePath.Normalize(NormalizationForm.FormD);
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-unicode-collision-{Guid.NewGuid():N}");
        var manifestPath = Path.Combine(root, "BackupManifest.json");
        Directory.CreateDirectory(root);
        var serialized = new BackupManifest(StringComparer.Ordinal)
        {
            Files = new Dictionary<string, FileManifestEntry>(StringComparer.Ordinal)
            {
                [composedRelativePath] = new() { FileId = "file-1", ProjectId = "project-1", Name = "one" },
                [decomposedRelativePath] = new() { FileId = "file-2", ProjectId = "project-1", Name = "two" }
            }
        };
        serialized.BindToSource(AccountId, $"b.{AccountId}");
        serialized.SaveToFile(manifestPath);

        try
        {
            Func<BackupManifest?> act = () => BackupManifest.LoadFromFile(manifestPath, StringComparer.Ordinal);
            act.Should().Throw<JsonException>().WithMessage("*colliding canonical file paths*");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void SyncDestination_Should_Require_EmptyRootOrMatchingAccountBoundManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-source-binding-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var sameAccountBackup = CreateBackup(root, backupsToRotate: 1);
            sameAccountBackup.LoadSyncManifestOrRequireEmptyDestination(root).Should().BeNull();

            File.WriteAllText(Path.Combine(root, "untracked.txt"), "do not touch");
            Action unownedRoot = () => sameAccountBackup.LoadSyncManifestOrRequireEmptyDestination(root);
            unownedRoot.Should().Throw<InvalidOperationException>().WithMessage("*empty dedicated destination*");
            File.Delete(Path.Combine(root, "untracked.txt"));

            var manifest = new BackupManifest();
            manifest.BindToSource(AccountId, $"b.{AccountId}");
            manifest.AddFile("Project/keep.txt", new FileManifestEntry
            {
                FileId = "keep-file",
                ProjectId = "project",
                Name = "keep.txt",
                StorageSize = 4,
                VersionNumber = 1
            });
            var protectedFile = Path.Combine(root, "Project", "keep.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(protectedFile)!);
            File.WriteAllText(protectedFile, "keep");
            manifest.SaveToFile(Path.Combine(root, "BackupManifest.json"));
            sameAccountBackup.LoadSyncManifestOrRequireEmptyDestination(root).Should().NotBeNull();

            var otherAccount = "0f2883a5-6117-4224-9c80-c9310b6af111";
            var otherConfiguration = new BackupConfiguration(new[]
            {
                "--backupdirectory", root,
                "--clientid", "unit-test-client",
                "--clientsecret", "unit-test-secret",
                "--accountid", otherAccount,
                "--backupstorotate", "1"
            });
            var otherBackup = new Backup(otherConfiguration, Substitute.For<ILogger>());
            Action wrongAccount = () => otherBackup.LoadSyncManifestOrRequireEmptyDestination(root);
            wrongAccount.Should().Throw<InvalidDataException>().WithMessage("*different Forma/ACC account*");
            File.ReadAllText(protectedFile).Should().Be("keep");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ValidateRequestedProjects_Should_Fail_When_Any_Selector_Is_Unmatched()
    {
        var client = TwoLeggedApiClient.Configure()
            .WithClientId("unit-test-client")
            .AndClientSecret("unit-test-secret")
            .ForAccount(AccountId)
            .Create();
        var projects = new[]
        {
            new Project(client)
            {
                ProjectId = "b.7468066c-53e6-4acf-8086-6b5fce0048d6",
                Name = "Matched Project"
            }
        };

        Action partialMatch = () => Backup.ValidateRequestedProjects(
            projects,
            new[] { "7468066c-53e6-4acf-8086-6b5fce0048d6", "Renamed Project" });
        Action fullMatch = () => Backup.ValidateRequestedProjects(
            projects,
            new[] { "Matched Project", "b.7468066c-53e6-4acf-8086-6b5fce0048d6" });

        partialMatch.Should().Throw<InvalidOperationException>().WithMessage("*Renamed Project*");
        fullMatch.Should().NotThrow();
    }

    [Fact]
    public void FilterProjects_Should_Give_Exclusions_Priority()
    {
        var configuration = new BackupConfiguration(new[]
        {
            "--backupdirectory", Path.Combine(Path.GetTempPath(), "forma-backup-filter-test"),
            "--clientid", "unit-test-client",
            "--clientsecret", "unit-test-secret",
            "--accountid", AccountId,
            "--projectstobackup", "Matched Project",
            "--projectstoexclude", "Matched Project"
        });
        var backup = new Backup(configuration, Substitute.For<ILogger>());
        var project = new Project(backup.ApiClient)
        {
            ProjectId = "b.7468066c-53e6-4acf-8086-6b5fce0048d6",
            Name = "Matched Project"
        };

        backup.FilterProjects(new[] { project }).Should().BeEmpty();
    }

    private static ProjectBackup CreateProject(string projectId, string directoryName, bool success, bool includeFile)
    {
        var client = TwoLeggedApiClient.Configure()
            .WithClientId("unit-test-client")
            .AndClientSecret("unit-test-secret")
            .ForAccount(AccountId)
            .Create();
        var rootFolder = new Folder(client)
        {
            Name = "Project Files",
            FolderId = $"{projectId}-root",
            ParentFolderId = "root-g",
            ProjectId = projectId
        };
        if (includeFile)
            rootFolder.Files.Add(new ApiFile
            {
                Name = "current.txt",
                FileId = $"{projectId}-file",
                ProjectId = projectId,
                ParentFolder = rootFolder,
                StorageSize = 7,
                VersionNumber = 1,
                LastModifiedTime = new DateTime(2026, 1, 1)
            });

        return new ProjectBackup(client)
        {
            ProjectId = projectId,
            Name = directoryName,
            BackupDirectoryName = directoryName,
            RootFolderId = rootFolder.FolderId,
            RootFolder = rootFolder,
            EnumerationSucceeded = success,
            DownloadSucceeded = success
        };
    }

    private static void AddPreviousProject(
        BackupManifest manifest,
        string projectId,
        string filePath,
        string folderPath)
    {
        manifest.AddFile(filePath, new FileManifestEntry
        {
            FileId = $"{projectId}-old-file",
            ProjectId = projectId,
            Name = Path.GetFileName(filePath),
            StorageSize = 1,
            VersionNumber = 1
        });
        manifest.AddFolder(folderPath, FolderEntry(projectId));
    }

    private static FolderManifestEntry FolderEntry(string projectId) => new() { ProjectId = projectId };

    private static string CreateVersion(
        string root,
        string name,
        bool validManifest,
        string accountId = AccountId)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        var manifestPath = Path.Combine(directory, "BackupManifest.json");
        if (validManifest)
        {
            var manifest = new BackupManifest();
            manifest.BindToSource(accountId, $"b.{accountId}");
            manifest.SaveToFile(manifestPath);
        }
        else
            File.WriteAllText(manifestPath, "not valid json");
        return directory;
    }

    private static Backup CreateBackup(string root, int backupsToRotate)
    {
        var configuration = new BackupConfiguration(new[]
        {
            "--backupdirectory", root,
            "--clientid", "unit-test-client",
            "--clientsecret", "unit-test-secret",
            "--accountid", AccountId,
            "--backupstorotate", backupsToRotate.ToString()
        });
        return new Backup(configuration, Substitute.For<ILogger>());
    }
}
