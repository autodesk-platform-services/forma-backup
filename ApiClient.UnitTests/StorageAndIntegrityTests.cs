using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FormaBackup.ApiClient.Entities;
using FluentAssertions;
using Xunit;
using ApiFile = FormaBackup.ApiClient.Entities.File;

namespace FormaBackup.ApiClient.UnitTests;

public class StorageAndIntegrityTests
{
    [Theory]
    [InlineData("plan.rvt", "plan.rvt", "plan.rvt")]
    [InlineData("nested/folder/plan.rvt", "nested/folder/plan.rvt", "nested%2Ffolder%2Fplan.rvt")]
    [InlineData("nested%2Fplan%20%231%3F.rvt", "nested/plan #1?.rvt", "nested%2Fplan%20%231%3F.rvt")]
    [InlineData("literal%252Fkey%25.rvt", "literal%2Fkey%.rvt", "literal%252Fkey%25.rvt")]
    [InlineData("caf%C3%A9.rvt", "caf\u00e9.rvt", "caf%C3%A9.rvt")]
    public void StorageHref_Should_Decode_And_Reescape_Exactly_Once(string path, string expectedKey, string expectedEscaped)
    {
        var address = StorageAddress.Parse($"https://developer.api.autodesk.com/oss/v2/buckets/wip.dm.prod/objects/{path}?ignored=true");

        address.BucketKey.Should().Be("wip.dm.prod");
        address.ObjectKey.Should().Be(expectedKey);
        address.SignedDownloadEndpoint.Should().Be(
            $"https://developer.api.autodesk.com/oss/v2/buckets/wip.dm.prod/objects/{expectedEscaped}/signeds3download?minutesExpiration=30");
    }

    [Theory]
    [InlineData("https://example.invalid/oss/v2/buckets/bucket/objects/key")]
    [InlineData("http://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/key")]
    [InlineData("https://user:password@developer.api.autodesk.com/oss/v2/buckets/bucket/objects/key")]
    [InlineData("https://developer.api.autodesk.com:8443/oss/v2/buckets/bucket/objects/key")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/key#fragment")]
    [InlineData("https://developer.api.autodesk.com/arbitrary/bucket/object")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/extra/objects/key")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/../key")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/a/%2e%2e/key")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/key%GG")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/key%0a")]
    [InlineData("https://developer.api.autodesk.com/oss/v2/buckets/bucket/objects/key%FF")]
    public void StorageHref_Should_Reject_Malformed_Or_Unsafe_Addresses(string href)
    {
        Action act = () => StorageAddress.Parse(href);
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task SignedDownload_Request_Should_Preserve_Encoded_Object_Parameter_And_Parse_Response()
    {
        using var handler = new SignedMetadataHandler();
        var client = TwoLeggedApiClient.Configure().WithClientId("test-id").AndClientSecret("test-secret")
            .ForAccount("7c38872a-5127-4a95-b9ee-4014256e29ad")
            .WithOptions(options => options.HttpClient = new HttpClient(handler)).Create();
        var signedUrl = await client.GetSignedS3DownloadUrl("wip.dm.prod", "folder/Caf\u00e9 #1?%.rvt", CancellationToken.None);
        handler.SignedEndpoint.Should().Be("https://developer.api.autodesk.com/oss/v2/buckets/wip.dm.prod/objects/folder%2FCaf%C3%A9%20%231%3F%25.rvt/signeds3download?minutesExpiration=30");
        signedUrl.Should().Be("https://bucket.s3.amazonaws.com/file?signature=test-only");
    }

    [Fact]
    public async Task SameSized_Corruption_Should_Not_Be_Trusted_When_Verification_Is_Enabled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forma-hash-{Guid.NewGuid():N}");
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("good")));
        try
        {
            await System.IO.File.WriteAllTextAsync(path, "good");
            (await ApiClient.IsReusableLocalFile(path, 4, expected, true)).Should().BeTrue();
            await System.IO.File.WriteAllTextAsync(path, "evil");
            (await ApiClient.IsReusableLocalFile(path, 4, expected, true)).Should().BeFalse();
            (await ApiClient.IsReusableLocalFile(path, 4, expected, false)).Should().BeTrue();
            (await ApiClient.IsReusableLocalFile(path, 4, null, true)).Should().BeFalse();
            (await ApiClient.IsReusableLocalFile(path, 4, "invalid", true)).Should().BeFalse();
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public async Task Incremental_Sync_Should_Reuse_Only_The_Verified_Content_And_Preserve_Hash()
    {
        var root = Path.Combine(Path.GetTempPath(), $"forma-reuse-{Guid.NewGuid():N}");
        var client = TwoLeggedApiClient.Configure().WithClientId("test-id").AndClientSecret("test-secret")
            .ForAccount("7c38872a-5127-4a95-b9ee-4014256e29ad").WithOptions(options => options.VerifyLocalHashes = true).Create();
        var folder = new Folder(client) { Name = "Files", FolderId = "folder", ParentFolderId = "root" };
        var file = new ApiFile { Name = "model.bin", FileId = "version-1", ParentFolder = folder, StorageSize = 4, VersionNumber = 1 };
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("good"))).ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(root, "Files"));
        try
        {
            await System.IO.File.WriteAllTextAsync(Path.Combine(root, "Files", "model.bin"), "good");
            var manifest = new BackupManifest { BackupDirectory = root };
            manifest.AddFile($"{new DirectoryInfo(root).Name}/Files/model.bin", new FileManifestEntry
            {
                FileId = file.FileId, VersionNumber = file.VersionNumber, LastModifiedTime = file.LastModifiedTime,
                StorageSize = 4, ContentSha256 = hash
            });
            client.SetPreviousBackupManifest(manifest);

            await client.DownloadFile(file, root);

            file.ContentSha256.Should().Be(hash);
            client.GetIncrementalStats().copied.Should().Be(1);
            client.GetIncrementalStats().downloaded.Should().Be(0);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Manifest_Should_Read_Legacy_Schema2_And_RoundTrip_Optional_Hashes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forma-manifest-{Guid.NewGuid():N}.json");
        var manifest = new BackupManifest();
        manifest.BindToSource("7c38872a-5127-4a95-b9ee-4014256e29ad", "b.7c38872a-5127-4a95-b9ee-4014256e29ad");
        manifest.AddFile("Project/legacy.bin", new FileManifestEntry { FileId = "legacy", StorageSize = 1 });
        manifest.AddFile("Project/hashed.bin", new FileManifestEntry { FileId = "hashed", StorageSize = 1, ContentSha256 = new string('a', 64) });
        try
        {
            manifest.SaveToFile(path);
            var loaded = BackupManifest.LoadFromFile(path)!;
            loaded.Files["Project/legacy.bin"].ContentSha256.Should().BeNull();
            loaded.Files["Project/hashed.bin"].ContentSha256.Should().Be(new string('a', 64));
            using var json = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            json.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(2);
            json.RootElement.GetProperty("files").GetProperty("Project/legacy.bin").TryGetProperty("sha256", out _).Should().BeFalse();
        }
        finally { System.IO.File.Delete(path); }
    }

    [Fact]
    public void Existing_Newtonsoft_Manifest_Spellings_And_Timestamps_Should_Remain_Readable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forma-legacy-json-{Guid.NewGuid():N}.json");
        const string json = """
        {
          "backupDate":"2026-10-15T02:03:04.1234567+00:00",
          "backupDirectory":"C:\\Backups\\Forma",
          "tool":"Forma Backup", "schemaVersion":2,
          "accountId":"7c38872a-5127-4a95-b9ee-4014256e29ad",
          "hubId":"b.7c38872a-5127-4a95-b9ee-4014256e29ad",
          "files":{"Project\\Plans\\Caf\u00e9.pdf":{
            "fileId":"v1", "versionNumber":1,
            "lastModifiedTime":"2026-10-14T10:11:12Z", "storageSize":4,
            "name":"Caf\u00e9.pdf", "projectId":"b.project"
          }},
          "folders":{}
        }
        """;
        try
        {
            System.IO.File.WriteAllText(path, json);
            var loaded = BackupManifest.LoadFromFile(path)!;
            var entry = loaded.Files["Project/Plans/Caf\u00e9.pdf"];
            entry.Name.Should().Be("Caf\u00e9.pdf");
            entry.ContentSha256.Should().BeNull();
            entry.LastModifiedTime.Should().Be(new DateTime(2026, 10, 14, 10, 11, 12, DateTimeKind.Utc));
            loaded.BackupDirectory.Should().Be(@"C:\Backups\Forma");
        }
        finally { System.IO.File.Delete(path); }
    }

    [Theory]
    [InlineData(259, true, false)]
    [InlineData(260, true, true)]
    [InlineData(300, false, false)]
    public void Windows_TotalPath_Preflight_Should_Enforce_MAX_PATH(int length, bool windows, bool shouldFail)
    {
        Action act = () => PathSafety.ValidateWindowsPathLength(new string('x', length), windows);
        if (shouldFail) act.Should().Throw<PathTooLongException>().WithMessage("*shorter backup root*");
        else act.Should().NotThrow();
    }

    private sealed class SignedMetadataHandler : HttpMessageHandler
    {
        public string? SignedEndpoint { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = "{\"access_token\":\"fixture-token\",\"expires_in\":3600}";
            if (request.Method == HttpMethod.Get)
            {
                SignedEndpoint = request.RequestUri!.OriginalString;
                body = "{\"url\":\"https://bucket.s3.amazonaws.com/file?signature=test-only\"}";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new StringContent(body)
            });
        }
    }
}
