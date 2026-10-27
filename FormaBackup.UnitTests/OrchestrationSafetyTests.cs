using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FormaBackup.ApiClient.Entities;
using FormaBackup.Backup.Entities;
using MailKit.Security;
using Library.Logger;
using NSubstitute;
using Xunit;
using File = System.IO.File;

namespace FormaBackup.Backup.UnitTests;

public class OrchestrationSafetyTests
{
    private const string AccountId = "7c38872a-5127-4a95-b9ee-4014256e29ad";

    [Theory]
    [InlineData("starttls", SecureSocketOptions.StartTls)]
    [InlineData("ssl", SecureSocketOptions.SslOnConnect)]
    [InlineData("none", SecureSocketOptions.None)]
    public void SmtpTransport_UsesRequiredTls_NotOpportunisticFallback(string setting, SecureSocketOptions expected)
    {
        Assert.Equal(expected, Backup.GetSmtpSocketOptions(setting));
        Assert.Throws<ArgumentException>(() => Backup.GetSmtpSocketOptions("auto"));
    }

    [Fact]
    public void Summary_HandlesNullEmptyAndMissingTimestampsExplicitly()
    {
        var backup = CreateBackup(NewPath());
        Assert.Throws<ArgumentNullException>(() => backup.GetBackupSummary(null));
        Assert.Contains("0 projects", backup.GetBackupSummary(new List<ProjectBackup>()).Single());
        Assert.Contains("0 projects", backup.GetBackupSummaryHeader(new List<ProjectBackup>()));
        var unfinished = new ProjectBackup(backup.ApiClient) { ProjectId = "p", Name = "Unfinished" };
        Assert.Contains("[ERROR]", backup.GetBackupSummaryLine(unfinished));
        Assert.Contains("1 error", backup.GetBackupSummaryHeader(new List<ProjectBackup> { unfinished }));
        Assert.NotEmpty(backup.GetBackupSummary(new List<ProjectBackup> { unfinished }));
    }

    [Fact]
    public void TypedProjectCopy_PreservesSourceMetadataAndFolderWithoutReflection()
    {
        var backup = CreateBackup(NewPath());
        var source = new Project(backup.ApiClient)
        {
            ProjectId = "p", AccountId = "a", Name = "Harbor?Point", RootFolderId = "root",
            RootFolder = new Folder(backup.ApiClient) { FolderId = "root", Name = "Project Files" }
        };
        var copied = new ProjectBackup(backup.ApiClient, source);
        Assert.Equal(source.ProjectId, copied.ProjectId);
        Assert.Equal(source.AccountId, copied.AccountId);
        Assert.Equal(source.Name, copied.Name);
        Assert.Equal(source.RootFolderId, copied.RootFolderId);
        Assert.Same(source.RootFolder, copied.RootFolder);
        Assert.DoesNotContain("?", copied.BackupDirectoryName);
        Assert.Throws<ArgumentNullException>(() => new ProjectBackup(backup.ApiClient, null!));
    }

    [Fact]
    public async Task Pipeline_CompletesBoundedConcurrentProducersAndSerialConsumer()
    {
        var seen = new ConcurrentBag<int>();
        var active = 0;
        var maximum = 0;
        var consuming = 0;
        await BackupPipeline.RunAsync(Enumerable.Range(0, 30), async (_, token) =>
        {
            var count = Interlocked.Increment(ref active);
            int previous;
            do { previous = maximum; } while (count > previous && Interlocked.CompareExchange(ref maximum, count, previous) != previous);
            await Task.Delay(1, token);
            Interlocked.Decrement(ref active);
        }, async (item, token) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref consuming));
            await Task.Delay(1, token);
            seen.Add(item);
            Interlocked.Decrement(ref consuming);
        }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange(maximum, 1, 3);
        Assert.Equal(Enumerable.Range(0, 30), seen.OrderBy(value => value));
    }

    [Fact]
    public async Task Pipeline_ProducerFailureCompletesChannelAndDoesNotHangReader()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupPipeline.RunAsync(Enumerable.Range(0, 30), async (item, token) =>
        {
            if (item == 0) throw new InvalidDataException("Enumeration failed.");
            await Task.Delay(TimeSpan.FromSeconds(20), token);
        }, (_, _) => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Pipeline_ConsumerFailureCancelsBoundedWritersWithoutMaskingOriginalError()
    {
        await Assert.ThrowsAsync<IOException>(() => BackupPipeline.RunAsync(Enumerable.Range(0, 100),
            (_, _) => Task.CompletedTask,
            (_, _) => throw new IOException("Download consumer failed."))
            .WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Pipeline_EmptyInputDoesNotInvokeEitherDelegate()
    {
        await BackupPipeline.RunAsync(Array.Empty<int>(),
            (_, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException()).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Pipeline_ThrowingSourceCannotStartProducersThatOutliveResourceScope()
    {
        static IEnumerable<int> BrokenSource()
        {
            yield return 1;
            throw new InvalidDataException("Source enumeration failed.");
        }
        var started = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => BackupPipeline.RunAsync(BrokenSource(),
            (_, _) => { Interlocked.Increment(ref started); return Task.CompletedTask; },
            (_, _) => Task.CompletedTask));
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task EnumerationOnly_DiscoversRealResponseFiles_WithoutAnyDestinationWritesOrDownloads()
    {
        var root = NewPath();
        var backup = CreateBackup(root, "--enumerate-only", "--verify-local-hashes");
        var requests = ConfigureResponses(backup);
        await backup.Run();
        Assert.False(Directory.Exists(root));
        Assert.True(backup.ApiClient.Config.VerifyLocalHashes);
        Assert.Contains(requests, uri => uri.AbsolutePath.EndsWith("/contents", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, uri => uri.AbsolutePath.Contains("/oss/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnumerationOnly_LeavesExistingNonemptyDestinationAndManifestUntouched()
    {
        var root = NewPath();
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "BackupManifest.json"), "existing non-Forma manifest");
        File.WriteAllText(Path.Combine(root, "notes.txt"), "local notes");
        try
        {
            var backup = CreateBackup(root, "--enumerate-only");
            ConfigureResponses(backup);
            await backup.Run();
            Assert.Equal("existing non-Forma manifest", File.ReadAllText(Path.Combine(root, "BackupManifest.json")));
            Assert.Equal("local notes", File.ReadAllText(Path.Combine(root, "notes.txt")));
            Assert.Equal(2, Directory.GetFileSystemEntries(root).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task EnumerationOnly_ReportsInaccessibleFolderAndStillDoesNotCreateDestination()
    {
        var root = NewPath();
        var backup = CreateBackup(root, "--enumerate-only");
        ConfigureResponses(backup, failContents: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => backup.Run());
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task LegacyDryRun_StillCreatesExplicitlyDocumentedZeroBytePlaceholdersWithoutDownloads()
    {
        var root = NewPath();
        var backup = CreateBackup(root, "--dryrun");
        var requests = ConfigureResponses(backup);
        try
        {
            await backup.Run();
            Assert.True(File.Exists(Path.Combine(root, ".forma-backup.lock")));
            var placeholders = Directory.GetFiles(root, "drawing.dwg", SearchOption.AllDirectories);
            Assert.Single(placeholders);
            Assert.Equal(0, new FileInfo(placeholders[0]).Length);
            Assert.False(File.Exists(Path.Combine(root, "BackupManifest.json")));
            Assert.DoesNotContain(requests, uri => uri.AbsolutePath.Contains("/oss/", StringComparison.Ordinal));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ManifestCapture_PreservesLocalIntegrityHash()
    {
        var backup = CreateBackup(NewPath());
        var project = new ProjectBackup(backup.ApiClient)
        {
            ProjectId = "p", Name = "Project", BackupDirectoryName = "Project",
            EnumerationSucceeded = true, DownloadSucceeded = true,
            RootFolder = new Folder(backup.ApiClient) { Name = "Project Files", FolderId = "root", ParentFolderId = "parent-g" }
        };
        project.RootFolder.Files.Add(new FormaBackup.ApiClient.Entities.File
        {
            FileId = "item", Name = "drawing.dwg", StorageSize = 4, ProjectId = "p",
            ParentFolder = project.RootFolder, ContentSha256 = new string('a', 64)
        });
        var manifest = Backup.BuildBackupManifest(new[] { project }, null, false, NewPath(), StringComparer.Ordinal);
        Assert.Equal(new string('a', 64), manifest.Files.Single().Value.ContentSha256);
    }

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"forma-orchestration-{Guid.NewGuid():N}");

    private static Backup CreateBackup(string path, params string[] extra)
    {
        var args = new[] { "--backupdirectory", path, "--clientid", "test-client", "--clientsecret", "test-secret",
            "--accountid", AccountId, "--retryattempts", "0" }.Concat(extra).ToArray();
        return new Backup(new BackupConfiguration(args), Substitute.For<ILogger>());
    }

    private static ConcurrentBag<Uri> ConfigureResponses(Backup backup, bool failContents = false)
    {
        var requests = new ConcurrentBag<Uri>();
        backup.ApiClient.Config.HttpClient = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!;
            requests.Add(uri);
            var status = HttpStatusCode.OK;
            string json;
            if (uri.AbsolutePath.EndsWith("/authentication/v2/token", StringComparison.Ordinal))
                json = "{\"access_token\":\"test-token\",\"expires_in\":3600}";
            else if (uri.AbsolutePath.EndsWith("/projects", StringComparison.Ordinal))
                json = "{\"data\":[{\"type\":\"projects\",\"id\":\"project-one\",\"attributes\":{\"name\":\"Project One\"},\"relationships\":{\"rootFolder\":{\"data\":{\"id\":\"root\"}}}}]}";
            else if (uri.AbsolutePath.EndsWith("/folders/root", StringComparison.Ordinal))
                json = "{\"data\":{\"type\":\"folders\",\"id\":\"root\",\"attributes\":{\"name\":\"Project Files\"},\"relationships\":{\"parent\":{\"data\":{\"id\":\"parent-g\"}}}}}";
            else if (uri.AbsolutePath.EndsWith("/contents", StringComparison.Ordinal))
            {
                if (failContents) { status = HttpStatusCode.Forbidden; json = "{}"; }
                else json = "{\"data\":[{\"type\":\"items\",\"id\":\"item\",\"relationships\":{\"tip\":{\"data\":{\"type\":\"versions\",\"id\":\"version\"}}}}],\"included\":[{\"type\":\"versions\",\"id\":\"version\",\"attributes\":{\"name\":\"drawing.dwg\",\"storageSize\":4,\"versionNumber\":1},\"relationships\":{\"storage\":{\"meta\":{\"link\":{\"href\":\"https://developer.api.autodesk.com/oss/v2/buckets/test-bucket/objects/drawing.dwg\"}}}}}]}";
            }
            else throw new InvalidOperationException($"Unexpected test request: {uri.AbsolutePath}");
            return new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(json) };
        }));
        return requests;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_respond(request));
    }
}
