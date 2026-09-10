using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FormaBackup.ApiClient.Entities;
using FluentAssertions;
using Library.Logger;
using NSubstitute;
using Xunit;
using File = System.IO.File;

namespace FormaBackup.Backup.UnitTests;

public class ProjectVisibilityTests
{
    private const string AccountId = "7c38872a-5127-4a95-b9ee-4014256e29ad";

    [Fact]
    public async Task ExcludeOnlyBackup_ShouldFailClosed_WhenAutodeskReturnsNoProjects()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-empty-visibility-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var backup = CreateBackup(root, "{\"data\":[]}");

        try
        {
            Func<Task> act = () => backup.Run();

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*no accessible projects*");
            Directory.GetDirectories(root).Should().BeEmpty();
            File.Exists(Path.Combine(root, "BackupManifest.json")).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ExcludeOnlyBackup_ShouldPreserveKnownGoodVersion_WhenPriorProjectIsMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-backup-partial-visibility-{Guid.NewGuid():N}");
        var previousDirectory = Path.Combine(root, "2026-01-01_00-00-00");
        Directory.CreateDirectory(previousDirectory);
        var previousManifest = new BackupManifest(StringComparer.Ordinal);
        previousManifest.BindToSource(AccountId, $"b.{AccountId}");
        previousManifest.BackupDirectory = previousDirectory;
        previousManifest.AddFolder("Missing Project", new FolderManifestEntry
        {
            FolderId = "folder-missing",
            ProjectId = "project-missing"
        });
        previousManifest.SaveToFile(Path.Combine(previousDirectory, "BackupManifest.json"));

        const string projectsResponse =
            "{\"data\":[{\"type\":\"projects\",\"id\":\"project-current\"," +
            "\"attributes\":{\"name\":\"Excluded Project\"}," +
            "\"relationships\":{\"rootFolder\":{\"data\":{\"id\":\"folder-current\"}}}}]}";
        var backup = CreateBackup(root, projectsResponse);

        try
        {
            Func<Task> act = () => backup.Run();

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*previously backed-up projects*");
            Directory.GetDirectories(root).Should().ContainSingle();
            Directory.Exists(previousDirectory).Should().BeTrue();
            File.Exists(Path.Combine(previousDirectory, "BackupManifest.json")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static Backup CreateBackup(string root, string projectsResponse)
    {
        var config = new BackupConfiguration(new[]
        {
            "--backupdirectory", root,
            "--clientid", "unit-test-client",
            "--clientsecret", "unit-test-secret",
            "--accountid", AccountId,
            "--backupstorotate", "2",
            "--projectstoexclude", "project-current",
            "--retryattempts", "0"
        });
        var backup = new Backup(config, Substitute.For<ILogger>());
        backup.ApiClient.Config.HttpClient = new HttpClient(new StubHandler(request =>
            request.RequestUri?.AbsolutePath.EndsWith("/authentication/v2/token", StringComparison.Ordinal) == true
                ? Response(request, "{\"access_token\":\"unit-test-token\",\"expires_in\":3600}")
                : Response(request, projectsResponse)));
        return backup;
    }

    private static HttpResponseMessage Response(HttpRequestMessage request, string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(body)
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            _responseFactory = responseFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_responseFactory(request));
        }
    }
}
