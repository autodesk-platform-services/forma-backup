using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using FormaBackup.ApiClient.Entities;
using FluentAssertions;
using Xunit;
using ApiFile = FormaBackup.ApiClient.Entities.File;

namespace FormaBackup.ApiClient.UnitTests;

public class PathSafetyTests
{
    [Fact]
    public void SanitizeSegment_Should_Canonicalize_EquivalentUnicodeNames()
    {
        const string composed = "Caf\u00e9.pdf";
        var decomposed = composed.Normalize(NormalizationForm.FormD);

        PathSafety.SanitizeSegment(decomposed).Should().Be(PathSafety.SanitizeSegment(composed));
        PathSafety.SanitizeSegment(decomposed).Should().Be(composed);
    }

    [Fact]
    public void GetContainedPath_Should_Reject_Traversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "forma-backup-root");

        Action parentTraversal = () => PathSafety.GetContainedPath(root, "../outside.txt");
        Action windowsStyleTraversal = () => PathSafety.GetContainedPath(root, "..\\outside.txt");

        parentTraversal.Should().Throw<InvalidOperationException>();
        windowsStyleTraversal.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void SanitizeSegment_Should_Be_Portable_And_Deterministic()
    {
        var first = PathSafety.SanitizeSegment("../Plans:A?.pdf");
        var second = PathSafety.SanitizeSegment("../Plans:A?.pdf");

        first.Should().Be(second);
        first.Should().NotContain("/").And.NotContain("\\").And.NotContain(":").And.NotContain("?");
    }

    [Fact]
    public void StableProjectDirectoryNames_Should_Not_Collide()
    {
        var first = PathSafety.CreateStableDirectoryName("A/B", "b.project-one");
        var second = PathSafety.CreateStableDirectoryName("A\\B", "b.project-two");

        first.Should().NotBe(second);
    }

    [Theory]
    [InlineData("BackupManifest.json")]
    [InlineData(".forma-backup.lock")]
    [InlineData(".forma-backup-lock")]
    [InlineData(".forma-backup-work")]
    public void SanitizeSegment_Should_Reserve_ControlNames(string name)
    {
        PathSafety.SanitizeSegment(name).Should().NotBe(name);
    }

    [Fact]
    public void FolderGetPath_Should_Propagate_Explicit_Delimiter()
    {
        var client = TwoLeggedApiClient.Configure()
            .WithClientId("unit-test-client")
            .AndClientSecret("unit-test-secret")
            .ForAccount("unit-test-account")
            .Create();
        var root = new Folder(client)
        {
            Name = "Root",
            FolderId = "root",
            ParentFolderId = "root-g"
        };
        var child = new Folder(client)
        {
            Name = "Child",
            FolderId = "child",
            ParentFolderId = "root",
            ParentFolder = root
        };

        child.GetPath(delimiter: "/").Should().Be("/Root/Child");
    }

    [Fact]
    public async Task DryRunDownload_Should_Not_Overwrite_Existing_File()
    {
        var rootDirectory = Path.Combine(Path.GetTempPath(), $"forma-backup-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDirectory);

        try
        {
            var client = TwoLeggedApiClient.Configure()
                .WithClientId("unit-test-client")
                .AndClientSecret("unit-test-secret")
                .ForAccount("unit-test-account")
                .WithOptions(options => options.DryRun = true)
                .Create();
            var folder = new Folder(client)
            {
                Name = "Root",
                FolderId = "root",
                ParentFolderId = "root-g"
            };
            var file = new ApiFile
            {
                Name = "existing.bin",
                ParentFolder = folder,
                StorageSize = 8
            };
            var folderPath = PathSafety.GetContainedPath(rootDirectory, folder.GetPath()[1..]);
            Directory.CreateDirectory(folderPath);
            var existingPath = Path.Combine(folderPath, file.Name);
            await System.IO.File.WriteAllTextAsync(existingPath, "preserve");

            Func<Task> act = () => client.DownloadFile(file, rootDirectory);

            await act.Should().ThrowAsync<IOException>();
            (await System.IO.File.ReadAllTextAsync(existingPath)).Should().Be("preserve");
        }
        finally
        {
            Directory.Delete(rootDirectory, true);
        }
    }

    [Fact]
    public void GetContainedPath_Should_Reject_SymlinkRoot()
    {
        if (OperatingSystem.IsWindows()) return;

        var container = Path.Combine(Path.GetTempPath(), $"forma-backup-link-test-{Guid.NewGuid():N}");
        var target = Path.Combine(container, "target");
        var link = Path.Combine(container, "link");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(link, target);

        try
        {
            Action act = () => PathSafety.GetContainedPath(link, "file.bin");
            act.Should().Throw<InvalidOperationException>().WithMessage("*root*");
        }
        finally
        {
            Directory.Delete(link);
            Directory.Delete(container, true);
        }
    }

    [Fact]
    public void PrepareDownloadWorkDirectory_Should_Remove_Only_Expected_Partials()
    {
        var rootDirectory = Path.Combine(Path.GetTempPath(), $"forma-backup-work-test-{Guid.NewGuid():N}");
        var workDirectory = Path.Combine(rootDirectory, ".forma-backup-work");
        Directory.CreateDirectory(workDirectory);
        System.IO.File.WriteAllText(Path.Combine(workDirectory, $"{new string('a', 32)}.part"), "partial");
        var userFile = Path.Combine(rootDirectory, "keep-me.txt");
        System.IO.File.WriteAllText(userFile, "preserve");

        try
        {
            ApiClient.PrepareDownloadWorkDirectory(rootDirectory);

            Directory.EnumerateFileSystemEntries(workDirectory).Should().BeEmpty();
            System.IO.File.ReadAllText(userFile).Should().Be("preserve");
            ApiClient.CleanupDownloadWorkDirectory(rootDirectory);
        }
        finally
        {
            if (Directory.Exists(rootDirectory))
                Directory.Delete(rootDirectory, true);
        }
    }
}
