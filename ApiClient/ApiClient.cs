using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using FormaBackup.ApiClient.Entities;
using FormaBackup.ApiClient.RestApiResponses;
using System.Text.Json;
using System.Text.Json.Serialization;
using File = FormaBackup.ApiClient.Entities.File;

namespace FormaBackup.ApiClient;

public class ApiClient : IApiClient
{
    private const string DownloadWorkDirectoryName = ".forma-backup-work";
    private static readonly HttpClient DownloadHttpClient = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private sealed record AccessTokenState(string Value, DateTime ExpiresAt);
    private AccessTokenState? _accessTokenState;
    private long _bytesCopied;
    private long _bytesDownloaded;
    private int _filesCopied;
    private int _filesDownloaded;
    private string? _previousBackupDirectory;
    private readonly SemaphoreSlim _accessTokenRefreshLock = new(1, 1);

    // Incremental backup support
    private BackupManifest? _previousBackupManifest;
    
    // Thread-safe directory creation lock
    private static readonly object _directoryCreationLock = new object();

    public ApiClient(ApiClientConfiguration config)
    {
        Config = config;
    }

    public ApiClientConfiguration Config { get; }

    public async Task<Project> GetProject(string projectId, bool getRootFolderContents = false)
    {
        Config.Logger?.Trace("Top");
        var projectEndpoint = $"https://developer.api.autodesk.com/project/v1/hubs/{Config.HubId}/projects/{projectId}";
        const string moreDetailsUrl =
            "https://aps.autodesk.com/en/docs/data/v2/reference/http/hubs-hub_id-projects-GET/";
        var responseString = string.Empty;
        await Config.RetryPolicy.ExecuteAsync(async () =>
        {
            Config.Logger?.Trace(
                $"Top RetryPolicy, about to call EnsureAccessToken and then folderEndpoint: {projectEndpoint}");
            using var response = await SendAuthorizedGetAsync(projectEndpoint);
            responseString = await response.Content.ReadAsStringAsync();
            HandleUnsuccessfulStatusCode(response, moreDetailsUrl);
        });
        var projectResponse = JsonSerializer.Deserialize<ProjectResponse>(responseString);
        if (projectResponse?.Data?.Attributes is null ||
            projectResponse.Data.Relationships?.RootFolder?.Data is null)
            throw new InvalidDataException("The Autodesk project response did not contain the required fields.");
        var project = new Project(this)
        {
            ProjectId = projectResponse.Data.Id,
            AccountId = Config.AccountId,
            Name = projectResponse.Data.Attributes.Name,
            RootFolderId = projectResponse.Data.Relationships.RootFolder.Data.Id,
            RootFolder = getRootFolderContents
                ? await GetFolder(projectResponse.Data.Id, projectResponse.Data.Relationships.RootFolder.Data.Id)
                : null
        };
        Config.Logger?.Debug($"Returning with project name {project.Name}");
        return project;
    }

    public async Task<List<Project>> GetProjects(bool getRootFolderContents = false)
    {
        Config.Logger?.Trace("Top");
        var projectsEndpoint = $"https://developer.api.autodesk.com/project/v1/hubs/{Config.HubId}/projects";
        const string moreDetailsUrl =
            "https://aps.autodesk.com/en/docs/data/v2/reference/http/hubs-hub_id-projects-GET/";
        var projectsResponses = new List<ProjectsResponse>();
        do
        {
            var responseString = string.Empty;
            await Config.RetryPolicy.ExecuteAsync(async () =>
            {
                Config.Logger?.Trace("Top RetryPolicy, about to call EnsureAccessToken and then projects endpoint.");
                using var response = await SendAuthorizedGetAsync(projectsEndpoint);
                responseString = await response.Content.ReadAsStringAsync();
                HandleUnsuccessfulStatusCode(response, moreDetailsUrl);
            });
            var projectsResponse = JsonSerializer.Deserialize<ProjectsResponse>(responseString);
            if (projectsResponse?.Data is null)
                throw new InvalidDataException("The Autodesk projects response did not contain a project list.");
            projectsResponses.Add(projectsResponse);
            if (projectsResponse.Links?.Next?.Href is not null)
                projectsEndpoint = projectsResponse.Links.Next.Href;
            else
                break;
        } while (true);

        var projects = new List<Project>();
        foreach (var project in projectsResponses.SelectMany(projectsResponse =>
                     projectsResponse.Data))
            projects.Add(new Project(this)
            {
                ProjectId = project.Id,
                AccountId = Config.AccountId,
                Name = project.Attributes.Name,
                RootFolderId = project.Relationships.RootFolder.Data.Id,
                RootFolder = getRootFolderContents
                    ? await GetFolder(project.Id, project.Relationships.RootFolder.Data.Id)
                    : null
            });

        Config.Logger?.Debug($"Returning {projects.Count} projects.");
        return projects;
    }

    public async Task<Folder> GetFolder(string projectId, string folderId, bool getFolderContents = false)
    {
        Config.Logger?.Trace("Top");
        var folderEndpoint =
            $"https://developer.api.autodesk.com/data/v1/projects/{projectId}/folders/{folderId}";
        const string moreDetailsUrl =
            "https://aps.autodesk.com/en/docs/data/v2/reference/http/projects-project_id-folders-folder_id-contents-GET/";
        var responseString = string.Empty;
        await Config.RetryPolicy.ExecuteAsync(async () =>
        {
            Config.Logger?.Trace(
                $"Top RetryPolicy, about to call EnsureAccessToken and then folderEndpoint: {folderEndpoint}");
            using var response = await SendAuthorizedGetAsync(folderEndpoint);
            responseString = await response.Content.ReadAsStringAsync();
            HandleUnsuccessfulStatusCode(response, moreDetailsUrl);
        });
        var folderResponse = JsonSerializer.Deserialize<FolderResponse>(responseString);
        if (folderResponse?.Data?.Relationships?.Parent?.Data is null)
            throw new InvalidDataException("The Autodesk folder response did not contain the required fields.");
        var parentFolderId = folderResponse.Data.Relationships.Parent.Data.Id;
        var folder = MapFolderFromFolderContentsResponseData(projectId, parentFolderId, folderResponse.Data);
        if (getFolderContents) await GetFolderContents(folder);

        Config.Logger?.Debug($"Returning with folderId {folder.FolderId} and name {folder.Name}");
        return folder;
    }

    public async Task GetFolderContentsRecursively(Folder folder)
    {
        Config.Logger?.Trace("Top");
        await GetFolderContents(folder);
        foreach (var folderFolder in folder.Subfolders) await GetFolderContentsRecursively(folderFolder);

        Config.Logger?.Debug($"Returning folder (id: {folder.FolderId}, name: {folder.Name}) with " +
                             $"{folder.Files.Count} files and {folder.Subfolders.Count} subfolders");
    }

    public async Task GetFolderContents(Folder folder)
    {
        Config.Logger?.Trace("Top");
        var folderContentsEndpoint =
            $"https://developer.api.autodesk.com/data/v1/projects/{folder.ProjectId}/folders/{folder.FolderId}/contents";
        const string moreDetailsUrl =
            "https://aps.autodesk.com/en/docs/data/v2/reference/http/projects-project_id-folders-folder_id-contents-GET/";
        var folderContentsResponses = new List<FolderContentsResponse>();
        do
        {
            var responseString = string.Empty;
            await Config.RetryPolicy.ExecuteAsync(async () =>
            {
                Config.Logger?.Trace(
                    $"Top RetryPolicy, about to call EnsureAccessToken and then folderContentsEndpoint: {folderContentsEndpoint}");
                using var response = await SendAuthorizedGetAsync(folderContentsEndpoint);
                responseString = await response.Content.ReadAsStringAsync();
                HandleUnsuccessfulStatusCode(response, moreDetailsUrl);
            });
            var folderContentsResponse = JsonSerializer.Deserialize<FolderContentsResponse>(responseString);
            if (folderContentsResponse?.Data is null)
                throw new InvalidDataException("The Autodesk folder-contents response did not contain an item list.");
            folderContentsResponses.Add(folderContentsResponse);
            if (folderContentsResponse.Links?.Next?.Href is not null)
                folderContentsEndpoint = folderContentsResponse.Links.Next.Href;
            else
                break;
        } while (true);

        var files = new List<File>();
        foreach (var response in folderContentsResponses)
        {
            var includedVersions = response.Included ?? new List<FolderContentsResponseIncluded>();
            foreach (var item in response.Data.Where(data =>
                         string.Equals(data.Type, "items", StringComparison.OrdinalIgnoreCase)))
            {
                var tip = item.Relationships?.Tip?.Data;
                if (!string.Equals(tip?.Type, "versions", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(tip.Id))
                    throw new InvalidDataException(
                        "An Autodesk folder item did not identify its current downloadable version.");

                var matchingVersions = includedVersions.Where(included =>
                        string.Equals(included.Type, "versions", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(included.Id, tip.Id, StringComparison.Ordinal))
                    .ToList();
                if (matchingVersions.Count != 1 ||
                    matchingVersions[0].Attributes is null ||
                    string.IsNullOrWhiteSpace(
                        matchingVersions[0].Relationships?.Storage?.Meta?.Link?.Href))
                    throw new InvalidDataException(
                        "An Autodesk folder item could not be resolved to exactly one downloadable current version.");

                files.Add(MapFileFromFolderContentsResponseIncluded(folder, matchingVersions[0]));
            }
        }

        folder.Files = files;

        folder.Subfolders = (from response in folderContentsResponses
            where response.Data is not null
            from data in response.Data
            where string.Equals(data.Type, "folders", StringComparison.OrdinalIgnoreCase)
            select MapFolderFromFolderContentsResponseData(folder, data)).ToList();

        Config.Logger?.Trace($"Returning with {folder.Files.Count} files and {folder.Subfolders.Count} folders");
    }

    public void SetPreviousBackupManifest(BackupManifest manifest)
    {
        _previousBackupManifest = manifest;

        if (manifest != null && !string.IsNullOrWhiteSpace(manifest.BackupDirectory))
        {
            _previousBackupDirectory = manifest.BackupDirectory;
        }
        else
        {
            _previousBackupDirectory = null;
        }
    }

    public (int downloaded, int copied, long bytesDownloaded, long bytesCopied) GetIncrementalStats()
    {
        return (_filesDownloaded, _filesCopied, _bytesDownloaded, _bytesCopied);
    }

    /// <summary>
    /// Creates a directory for the specified folder in a thread-safe manner.
    /// Uses double-check locking pattern to prevent race conditions during parallel operations.
    /// </summary>
    /// <param name="folder">The folder to create a directory for</param>
    /// <param name="rootDirectory">The root directory path</param>
    public static void CreateDirectory(Folder folder, string rootDirectory)
    {
        // Fast path: Check without lock first (double-check pattern)
        if (folder.DirectoryInfo is not null) return;
        
        lock (_directoryCreationLock)
        {
            // Check again inside lock to prevent race condition
            if (folder.DirectoryInfo is not null) return;
            
            var path = PathSafety.GetContainedPath(rootDirectory, folder.GetPath()[1..]);
            folder.DirectoryInfo = Directory.CreateDirectory(path);
        }
    }

    public static void CreateDirectories(IEnumerable<Folder> folders, string rootDirectory)
    {
        foreach (var folder in folders) CreateDirectory(folder, rootDirectory);
    }

    internal async Task<string> GetSignedS3DownloadUrl(string bucketKey, string objectKey, CancellationToken ct)
    {
        // Build the endpoint URL
        var signedUrlEndpoint = new StorageAddress(bucketKey, objectKey).SignedDownloadEndpoint;

        Config.Logger?.Debug($"Requesting signed S3 URL from endpoint: {signedUrlEndpoint}");

        try
        {
            Config.Logger?.Debug($"Sending request to {signedUrlEndpoint} with method GET");
            var startTime = DateTime.Now;
            using var response = await SendAuthorizedGetAsync(signedUrlEndpoint, ct);
            var duration = DateTime.Now - startTime;

            Config.Logger?.Debug(
                $"Received response in {duration.TotalMilliseconds}ms with status code: {(int)response.StatusCode} {response.StatusCode}");

            var responseString = await response.Content.ReadAsStringAsync(ct);
            Config.Logger?.Debug($"Response content length: {responseString.Length} characters");

            // Check if the response is valid JSON
            var isValidJson = false;
            try
            {
                using var document = JsonDocument.Parse(responseString);
                isValidJson = document.RootElement.ValueKind != JsonValueKind.Null;
                Config.Logger?.Debug($"Response is valid JSON: {isValidJson}");
            }
            catch
            {
                Config.Logger?.Debug("Response is not valid JSON");
            }

            // Check if the request failed
            if (!response.IsSuccessStatusCode)
            {
                Config.Logger?.Error(
                    $"Failed to generate signed S3 URL for {bucketKey}/{objectKey}. Status: {response.StatusCode}.");
                throw new HttpRequestException("Failed to generate signed S3 URL.", null,
                    response.StatusCode);
            }

            // Parse the response to get the signed URL
            Config.Logger?.Debug("Parsing response JSON to extract signed URL");
            var signedUrlResponse = JsonSerializer.Deserialize<SignedUrlResponse>(responseString);

            if (signedUrlResponse == null || string.IsNullOrEmpty(signedUrlResponse.Url))
            {
                Config.Logger?.Error(
                    $"Received empty or invalid signed URL response for {bucketKey}/{objectKey}.");
                throw new InvalidOperationException("Received an empty or invalid signed URL response.");
            }

            Config.Logger?.Debug(
                $"Successfully obtained signed S3 URL for {bucketKey}/{objectKey} with length: {signedUrlResponse.Url.Length}");

            // Return the URL exactly as received without any modifications
            return signedUrlResponse.Url;
        }
        catch (TaskCanceledException ex)
        {
            Config.Logger?.Error(
                $"Network timeout or cancellation when requesting signed URL for {bucketKey}/{objectKey}: {ex.Message}");
            throw;
        }
        catch (HttpRequestException ex)
        {
            Config.Logger?.Error(
                $"HTTP error when requesting signed URL for {bucketKey}/{objectKey}: {ex.Message}, Status: {ex.StatusCode}");
            throw;
        }
        catch (Exception ex)
        {
            Config.Logger?.Error(
                $"Unexpected error when requesting signed URL for {bucketKey}/{objectKey}: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    public async Task<FileInfo> DownloadFile(
        File file, string rootDirectory, CancellationToken ct = default)
    {
        var downloadPath = PathSafety.GetContainedPath(rootDirectory, file.GetPath()[1..]);
        CreateDirectory(file.ParentFolder, rootDirectory);
        
        // Check if we're in sync mode (rootDirectory is within the previous backup directory)
        var previousBackupDirectory = _previousBackupDirectory;
        var isInPlaceSync = !string.IsNullOrWhiteSpace(previousBackupDirectory) &&
                            PathSafety.IsWithinRoot(previousBackupDirectory!, rootDirectory);

        // Check if file exists in previous backup and can be copied/skipped instead of downloaded
        if (_previousBackupManifest != null && !Config.DryRun)
        {
            // The manifest key should match how it was created in GenerateBackupManifest
            // The rootDirectory includes the project name already (sanitized)
            var rootDirInfo = new DirectoryInfo(rootDirectory);
            var projectName = rootDirInfo.Name; // This is already sanitized from Backup.cs
            var fileRelativePath = file.GetPath()[1..];
            // Normalize path separators to forward slashes to match manifest keys
            var manifestKey = Path.Combine(projectName, fileRelativePath)
                .Replace('\\', '/');

            if (_previousBackupManifest.TryGetFile(manifestKey, out var previousEntry))
                // Check if file is unchanged
                if (previousEntry != null &&
                    previousEntry.FileId == file.FileId &&
                    previousEntry.VersionNumber == file.VersionNumber &&
                    previousEntry.LastModifiedTime == file.LastModifiedTime &&
                    previousEntry.StorageSize == file.StorageSize)
                {
                    // File is unchanged
                    if (isInPlaceSync)
                    {
                        // In sync mode, the file should already be there - just verify it
                        if (System.IO.File.Exists(downloadPath))
                        {
                            var existingFile = new FileInfo(downloadPath);
                            if (await IsReusableLocalFile(downloadPath, file.StorageSize,
                                    previousEntry.ContentSha256, Config.VerifyLocalHashes, ct))
                            {
                                file.FileInfo = existingFile;
                                file.FileSizeOnDisk = existingFile.Length;
                                file.ContentSha256 = previousEntry.ContentSha256;
                                Interlocked.Increment(ref _filesCopied);
                                Interlocked.Add(ref _bytesCopied, file.StorageSize);
                                Config.Logger?.Info(
                                    $"[UNCHANGED] {file.FileInfo.FullName} ({file.FileSizeOnDiskInMb} MB)");
                                return file.FileInfo;
                            }
                            else
                            {
                                Config.Logger?.Warn(
                                    $"File size or SHA-256 verification failed for {file.Name}; downloading a fresh copy");
                                // File exists but wrong size, will re-download below
                            }
                        }
                        // If file doesn't exist in sync mode, it will be downloaded below
                    }
                    else
                    {
                        // Not in sync mode - try to copy from previous backup
                        if (!string.IsNullOrWhiteSpace(previousBackupDirectory))
                        {
                            string sourcePath;
                            try
                            {
                                sourcePath = PathSafety.GetContainedPath(previousBackupDirectory!, manifestKey);
                            }
                            catch (InvalidOperationException ex)
                            {
                                Config.Logger?.Warn(
                                    $"Ignoring unsafe previous-manifest path for {file.Name}: {ex.Message}");
                                sourcePath = string.Empty;
                            }

                            if (System.IO.File.Exists(sourcePath))
                            {
                                if (await IsReusableLocalFile(sourcePath, file.StorageSize,
                                        previousEntry.ContentSha256, Config.VerifyLocalHashes, ct))
                                    try
                                    {
                                        // Copy file from previous backup
                                        await CopyFileAtomically(sourcePath, downloadPath, rootDirectory, file.StorageSize,
                                            previousEntry.ContentSha256, Config.VerifyLocalHashes, ct);
                                        file.FileInfo = new FileInfo(downloadPath);
                                        file.FileSizeOnDisk = file.FileInfo.Length;
                                        file.ContentSha256 = previousEntry.ContentSha256;

                                        // Verify the copy
                                        if (file.FileInfo.Length == file.StorageSize)
                                        {
                                            Interlocked.Increment(ref _filesCopied);
                                            Interlocked.Add(ref _bytesCopied, file.StorageSize);
                                            Config.Logger?.Info(
                                                $"[COPIED] {file.FileInfo.FullName} ({file.FileSizeOnDiskInMb} MB)");
                                            return file.FileInfo;
                                        }

                                        Config.Logger?.Warn(
                                            $"File size mismatch after copy for {file.Name}, downloading instead");
                                        try
                                        {
                                            System.IO.File.Delete(downloadPath);
                                        }
                                        catch (IOException ioEx)
                                        {
                                            Config.Logger?.Debug(
                                                $"Could not delete mismatched file {downloadPath}: {ioEx.Message}");
                                            // Continue anyway - will overwrite
                                        }
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                    {
                                        Config.Logger?.Warn(
                                            $"Failed to copy file from previous backup: {ex.Message}, downloading instead");
                                    }
                            }
                        }
                        else
                        {
                            Config.Logger?.Debug(
                                $"Previous backup directory unavailable for {file.Name}, downloading instead");
                        }
                    }
                }
        }

        if (Config.DryRun)
        {
            await using (var placeholder = new FileStream(
                             downloadPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1,
                             true))
            {
                await placeholder.FlushAsync(ct);
            }

            file.FileInfo = new FileInfo(downloadPath);
            file.FileSizeOnDisk = file.FileInfo.Length;
            Config.Logger?.Info($"{file.FileInfo.FullName} ({file.FileSizeOnDiskInMb} MB)");
            return file.FileInfo;
        }

        return await Config.RetryPolicy.ExecuteAsync(async () =>
        {
            try
            {
                var (bucketKey, objectKey) = StorageAddress.Parse(file.DownloadUrl);

                // Get signed S3 URL for download
                var signedUrl = await GetSignedS3DownloadUrl(bucketKey, objectKey, ct);

                // Log the signed URL (partial for security) for debugging
                if (!string.IsNullOrEmpty(signedUrl))
                {
                    var redactedUrl = signedUrl;
                    var queryIndex = signedUrl.IndexOf('?');

                    if (queryIndex > 0)
                        // Only log the base URL and not the query parameters that contain credentials
                        redactedUrl = signedUrl.Substring(0, queryIndex) + "?[QUERY_PARAMETERS_REDACTED]";

                    Config.Logger?.Debug($"Generated signed S3 URL: {redactedUrl}");
                }
                else
                {
                    Config.Logger?.Warn("Generated signed S3 URL is null or empty");
                }

                Config.Logger?.Info($"Downloading file from signed URL for {bucketKey}/{objectKey}");
                file.DownloadAttempts++;
                var temporaryDownloadPath = GetTemporaryDownloadPath(rootDirectory, downloadPath);

                if (System.IO.File.Exists(temporaryDownloadPath))
                    System.IO.File.Delete(temporaryDownloadPath);

                try
                {
                    // A dedicated shared client carries no APS bearer defaults into signed S3 requests.
                    Config.Logger?.Debug("Sending download request to S3 with method: GET");

                    using var request = new HttpRequestMessage(HttpMethod.Get, signedUrl);

                    // Use HttpCompletionOption.ResponseHeadersRead to prevent buffering the entire response
                    using var response = await DownloadHttpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        ct);

                    Config.Logger?.Debug(
                        $"Download response status code: {(int)response.StatusCode} {response.StatusCode}");

                    if (!response.IsSuccessStatusCode)
                    {
                        Config.Logger?.Error(
                            $"S3 download failed with status {(int)response.StatusCode} {response.StatusCode}.");
                        response.EnsureSuccessStatusCode();
                    }

                    await using var contentStream = await response.Content.ReadAsStreamAsync(ct);

                    long totalBytesRead = 0;
                    using var hasher = Config.VerifyLocalHashes ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                    await using (var fileStream = new FileStream(
                                     temporaryDownloadPath,
                                     FileMode.CreateNew,
                                     FileAccess.Write,
                                     FileShare.None,
                                     8192,
                                     true))
                    {
                        var buffer = new byte[8192];
                        int bytesRead;

                        Config.Logger?.Debug("Starting to stream file to a temporary file in 8KB chunks");
                        while ((bytesRead = await contentStream.ReadAsync(buffer, ct)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                            totalBytesRead += bytesRead;
                            hasher?.AppendData(buffer, 0, bytesRead);
                            if (totalBytesRead > file.StorageSize)
                                throw new HttpRequestException("The downloaded file exceeds the APS-reported size.");

                            if (totalBytesRead % (100 * 1024 * 1024) < 8192)
                                Config.Logger?.Debug($"Downloaded {totalBytesRead / (1024 * 1024)} MB so far");
                        }

                        await fileStream.FlushAsync(ct);
                    }

                    if (totalBytesRead != file.StorageSize)
                        throw new HttpRequestException(
                            $"Downloaded size for {file.Name} was {totalBytesRead} bytes; APS reported {file.StorageSize} bytes.");

                    System.IO.File.Move(temporaryDownloadPath, downloadPath, true);
                    file.FileSizeOnDisk = totalBytesRead;
                    file.FileInfo = new FileInfo(downloadPath);
                    file.ContentSha256 = hasher is null ? null : Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

                    Interlocked.Increment(ref _filesDownloaded);
                    Interlocked.Add(ref _bytesDownloaded, file.StorageSize);

                    Config.Logger?.Info(
                        $"Successfully downloaded file {bucketKey}/{objectKey}, size: {file.FileSizeOnDisk} bytes");
                    Config.Logger?.Info(
                        $"[DOWNLOADED] {file.FileInfo.FullName} ({file.FileSizeOnDiskInMb} MB)");
                    return file.FileInfo;
                }
                catch (HttpRequestException ex)
                {
                    Config.Logger?.Error(
                        $"HTTP error during download: {ex.GetType().Name}: {ex.Message}, Status: {ex.StatusCode}");
                    throw;
                }
                finally
                {
                    try
                    {
                        if (System.IO.File.Exists(temporaryDownloadPath))
                            System.IO.File.Delete(temporaryDownloadPath);
                    }
                    catch (IOException cleanupException)
                    {
                        Config.Logger?.Debug(
                            $"Could not delete temporary download file: {cleanupException.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Config.Logger?.Error($"Error in DownloadFile: {ex.GetType().Name}: {ex.Message}");
                throw;
            }
        });
    }

    internal static async Task<bool> IsReusableLocalFile(
        string path, long expectedSize, string? expectedSha256, bool verifyHashes, CancellationToken ct = default)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != expectedSize) return false;
        if (!verifyHashes) return true;
        if (expectedSha256 is null || expectedSha256.Length != 64 || !expectedSha256.All(Uri.IsHexDigit))
            return false; // A legacy entry is not a verified baseline.

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task CopyFileAtomically(
        string sourcePath, string downloadPath, string rootDirectory, long expectedSize,
        string? expectedSha256, bool verifyHashes, CancellationToken ct)
    {
        var temporaryPath = GetTemporaryDownloadPath(rootDirectory, downloadPath);
        try
        {
            await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                             65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await source.CopyToAsync(target, ct);
                await target.FlushAsync(ct);
            }
            if (!await IsReusableLocalFile(temporaryPath, expectedSize, expectedSha256, verifyHashes, ct))
                throw new IOException("The copied file failed size or SHA-256 verification.");
            System.IO.File.Move(temporaryPath, downloadPath, true);
        }
        finally
        {
            if (System.IO.File.Exists(temporaryPath)) System.IO.File.Delete(temporaryPath);
        }
    }

    public async Task<List<FileInfo>> DownloadFiles(
        IEnumerable<File> fileList, string rootDirectory, CancellationToken ct = default)
    {
        var files = fileList.ToList();
        foreach (var file in files)
        {
            var target = PathSafety.GetContainedPath(rootDirectory, file.GetPath()[1..]);
            // Check temporary/control paths before creating or cleaning a work
            // directory. A too-long source path must not trigger local cleanup.
            GetTemporaryDownloadPath(rootDirectory, target, createDirectory: false);
        }
        PrepareDownloadWorkDirectory(rootDirectory);
        ConcurrentBag<FileInfo> fileInfoBag = new();  // Thread-safe collection

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Config.MaxDegreeOfParallelism
        };

        try
        {
            await Parallel.ForEachAsync(files, parallelOptions, async (file, ctx) =>
            {
                var fileInfo = await DownloadFile(file, rootDirectory, ctx);
                fileInfoBag.Add(fileInfo);  // Safe for concurrent access
            });
        }
        finally
        {
            CleanupDownloadWorkDirectory(rootDirectory);
        }

        return fileInfoBag.ToList();
    }

    internal static void PrepareDownloadWorkDirectory(string rootDirectory)
    {
        var workDirectory = PathSafety.GetContainedPath(rootDirectory, DownloadWorkDirectoryName);
        if (Directory.Exists(workDirectory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(workDirectory))
            {
                var name = Path.GetFileName(entry);
                if (!IsExpectedPartialFile(entry))
                    throw new InvalidOperationException(
                        $"Unexpected entry found in the Forma Backup work directory: {name}");

                var containedEntry = PathSafety.GetContainedPath(rootDirectory,
                    Path.Combine(DownloadWorkDirectoryName, name));
                System.IO.File.Delete(containedEntry);
            }

            Directory.Delete(workDirectory);
        }

        Directory.CreateDirectory(workDirectory);
    }

    internal static void CleanupDownloadWorkDirectory(string rootDirectory)
    {
        var workDirectory = PathSafety.GetContainedPath(rootDirectory, DownloadWorkDirectoryName);
        if (!Directory.Exists(workDirectory)) return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(workDirectory))
        {
            var name = Path.GetFileName(entry);
            var containedEntry = PathSafety.GetContainedPath(rootDirectory,
                Path.Combine(DownloadWorkDirectoryName, name));
            if (!IsExpectedPartialFile(containedEntry))
                throw new InvalidOperationException(
                    $"Unexpected entry found in the Forma Backup work directory: {name}");
            System.IO.File.Delete(containedEntry);
        }

        Directory.Delete(workDirectory);
    }

    private static bool IsExpectedPartialFile(string path)
    {
        var name = Path.GetFileName(path);
        var stem = name.EndsWith(".part", StringComparison.Ordinal) ? name[..^5] : string.Empty;
        return System.IO.File.Exists(path) && stem.Length == 32 && stem.All(Uri.IsHexDigit);
    }

    private static string GetTemporaryDownloadPath(string rootDirectory, string downloadPath, bool createDirectory = true)
    {
        var relativeDownloadPath = Path.GetRelativePath(Path.GetFullPath(rootDirectory), downloadPath);
        var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(relativeDownloadPath.Normalize(NormalizationForm.FormC))))
            [..32]
            .ToLowerInvariant();
        var workDirectory = PathSafety.GetContainedPath(rootDirectory, DownloadWorkDirectoryName);
        var temporaryPath = PathSafety.GetContainedPath(
            rootDirectory,
            Path.Combine(DownloadWorkDirectoryName, $"{hash}.part"));
        if (createDirectory) Directory.CreateDirectory(workDirectory);
        return temporaryPath;
    }

    private Folder MapFolderFromFolderContentsResponseData(string projectId, string parentFolderId,
        FolderContentsResponseData data)
    {
        return new Folder(this)
        {
            FolderId = data.Id,
            ProjectId = projectId,
            ParentFolderId = parentFolderId,
            ParentFolder = null,
            Name = data.Attributes.Name,
            Type = data.Type,
            CreateTime = data.Attributes.CreateTime,
            CreateUserId = data.Attributes.CreateUserId,
            CreateUserName = data.Attributes.CreateUserName,
            DisplayName = data.Attributes.DisplayName,
            Hidden = data.Attributes.Hidden,
            LastModifiedTime = data.Attributes.LastModifiedTime,
            LastModifiedTimeRollup = data.Attributes.LastModifiedTimeRollup,
            LastModifiedUserId = data.Attributes.LastModifiedUserId,
            LastModifiedUserName = data.Attributes.LastModifiedUserName,
            ObjectCount = data.Attributes.ObjectCount,
            Subfolders = new List<Folder>(),
            Files = new List<File>()
        };
    }

    private Folder MapFolderFromFolderContentsResponseData(Folder parentFolder, FolderContentsResponseData data)
    {
        return new Folder(this)
        {
            FolderId = data.Id,
            ProjectId = parentFolder.ProjectId,
            ParentFolderId = parentFolder.FolderId,
            ParentFolder = parentFolder,
            Name = data.Attributes.Name,
            Type = data.Type,
            CreateTime = data.Attributes.CreateTime,
            CreateUserId = data.Attributes.CreateUserId,
            CreateUserName = data.Attributes.CreateUserName,
            DisplayName = data.Attributes.DisplayName,
            Hidden = data.Attributes.Hidden,
            LastModifiedTime = data.Attributes.LastModifiedTime,
            LastModifiedTimeRollup = data.Attributes.LastModifiedTimeRollup,
            LastModifiedUserId = data.Attributes.LastModifiedUserId,
            LastModifiedUserName = data.Attributes.LastModifiedUserName,
            ObjectCount = data.Attributes.ObjectCount,
            Subfolders = new List<Folder>(),
            Files = new List<File>()
        };
    }

    private static File MapFileFromFolderContentsResponseIncluded(Folder parentFolder,
        FolderContentsResponseIncluded included)
    {
        return new File
        {
            FileId = included.Id,
            ProjectId = parentFolder.ProjectId,
            ParentFolder = parentFolder,
            Name = included.Attributes.Name,
            Type = included.Type,
            DownloadUrl = included.Relationships.Storage.Meta.Link.Href,
            CreateTime = included.Attributes.CreateTime,
            CreateUserId = included.Attributes.CreateUserId,
            CreateUserName = included.Attributes.CreateUserName,
            DisplayName = included.Attributes.DisplayName,
            LastModifiedTime = included.Attributes.LastModifiedTime,
            LastModifiedUserId = included.Attributes.LastModifiedUserId,
            LastModifiedUserName = included.Attributes.LastModifiedUserName,
            VersionNumber = included.Attributes.VersionNumber,
            FileType = included.Attributes.FileType,
            StorageSize = included.Attributes.StorageSize,
            Hidden = included.Attributes.Hidden,
            Reserved = included.Attributes.Reserved,
            ReservedTime = included.Attributes.ReservedTime.GetValueOrDefault(),
            ReservedUserId = included.Attributes.ReservedUserId,
            ReservedUserName = included.Attributes.ReservedUserName
        };
    }

    private async Task<HttpResponseMessage> SendAuthorizedGetAsync(
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        var validatedUri = ValidateAutodeskApiUri(requestUri);
        var accessToken = await EnsureAccessToken(cancellationToken);
        var response = await SendAuthorizedRequestAsync(validatedUri, accessToken, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        response.Dispose();
        accessToken = await RefreshRejectedAccessToken(accessToken, cancellationToken);
        var replay = await SendAuthorizedRequestAsync(validatedUri, accessToken, cancellationToken);
        try
        {
            if (replay.StatusCode == HttpStatusCode.Unauthorized)
                await InvalidateRejectedAccessToken(accessToken, cancellationToken);
            return replay;
        }
        catch
        {
            // A cancelled invalidation never transfers response ownership to
            // the caller's using scope, so this method must dispose it.
            replay.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAuthorizedRequestAsync(
        Uri requestUri,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await Config.HttpClient.SendAsync(request, cancellationToken);
    }

    private static Uri ValidateAutodeskApiUri(string requestUri)
    {
        if (!Uri.TryCreate(requestUri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "developer.api.autodesk.com", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (!uri.IsDefaultPort && uri.Port != 443))
            throw new InvalidOperationException(
                "Authorized Autodesk API requests are restricted to https://developer.api.autodesk.com.");

        return uri;
    }

    private async Task<string> EnsureAccessToken(CancellationToken cancellationToken = default)
    {
        Config.Logger?.Trace("Top");
        var cached = GetValidAccessToken();
        if (cached is not null) return cached.Value;

        await _accessTokenRefreshLock.WaitAsync(cancellationToken);
        try
        {
            cached = GetValidAccessToken();
            if (cached is not null) return cached.Value;

            Config.Logger?.Trace("Access token expired or null, calling GetAccessToken");
            var (value, expiresAt) = await GetAccessToken(cancellationToken);
            Volatile.Write(ref _accessTokenState, new AccessTokenState(value, expiresAt));
            return value;
        }
        finally
        {
            _accessTokenRefreshLock.Release();
        }
    }

    private async Task<string> RefreshRejectedAccessToken(
        string rejectedAccessToken,
        CancellationToken cancellationToken)
    {
        await _accessTokenRefreshLock.WaitAsync(cancellationToken);
        try
        {
            var cached = GetValidAccessToken();
            if (cached is not null && !string.Equals(cached.Value, rejectedAccessToken, StringComparison.Ordinal))
                return cached.Value;

            Volatile.Write(ref _accessTokenState, null);
            var (value, expiresAt) = await GetAccessToken(cancellationToken);
            Volatile.Write(ref _accessTokenState, new AccessTokenState(value, expiresAt));
            return value;
        }
        finally
        {
            _accessTokenRefreshLock.Release();
        }
    }

    private async Task InvalidateRejectedAccessToken(string rejectedAccessToken, CancellationToken cancellationToken)
    {
        await _accessTokenRefreshLock.WaitAsync(cancellationToken);
        try
        {
            if (string.Equals(Volatile.Read(ref _accessTokenState)?.Value, rejectedAccessToken, StringComparison.Ordinal))
                Volatile.Write(ref _accessTokenState, null);
        }
        finally { _accessTokenRefreshLock.Release(); }
    }

    private AccessTokenState? GetValidAccessToken()
    {
        var snapshot = Volatile.Read(ref _accessTokenState);
        return snapshot?.ExpiresAt > DateTime.UtcNow ? snapshot : null;
    }

    private async Task<(string, DateTime)> GetAccessToken(CancellationToken cancellationToken)
    {
        Config.Logger?.Trace("Top");
        const string moreDetailsUrl =
            "https://aps.autodesk.com/en/docs/oauth/v2/reference/http/gettoken-POST";
        const string authenticateEndpoint = "https://developer.api.autodesk.com/authentication/v2/token";
        var clientIdAndSecret = $"{Config.ClientId}:{Config.ClientSecret}";
        var base64ClientIdAndSecretBytes = Convert.ToBase64String(Encoding.UTF8.GetBytes(clientIdAndSecret));
        Config.Logger?.Trace($"About to call authenticate endpoint: {authenticateEndpoint}");
        var values = new Dictionary<string, string>
        {
            { "grant_type", "client_credentials" },
            { "scope", "data:read" }
        };
        using var body = new FormUrlEncodedContent(values);
        using var requestMessage = new HttpRequestMessage(HttpMethod.Post, authenticateEndpoint);
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Basic", base64ClientIdAndSecretBytes);
        requestMessage.Content = body;
        using var response = await Config.HttpClient.SendAsync(requestMessage, cancellationToken);
        var responseString = await response.Content.ReadAsStringAsync(cancellationToken);
        HandleUnsuccessfulStatusCode(response, moreDetailsUrl);
        var authResponse = JsonSerializer.Deserialize<AuthenticateResponse>(responseString);
        if (authResponse is null || string.IsNullOrWhiteSpace(authResponse.AccessToken) || authResponse.ExpiresIn <= 0)
            throw new InvalidDataException(
                "The Autodesk authentication response did not contain a valid access token and expiry.");
        var accessToken = authResponse.AccessToken;
        var expiresIn = authResponse.ExpiresIn;
        var modifiedExpiresIn = expiresIn * 0.9;
        var accessTokenExpiresAt = DateTime.UtcNow.AddSeconds(modifiedExpiresIn);
        Config.Logger?.Debug($"Authenticated; access token expires at {accessTokenExpiresAt:O}");
        return (accessToken, accessTokenExpiresAt);
    }

    private void HandleUnsuccessfulStatusCode(HttpResponseMessage response, string moreDetailsUrl)
    {
        var (statusCode, statusCodeAsInt, requestUri) = (response.StatusCode,
            (int)response.StatusCode, response.RequestMessage!.RequestUri!);
        if (statusCodeAsInt is >= 200 and <= 299) return;
        Config.Logger?.Trace($"Top after guard clause (status code: ${statusCodeAsInt})");
        switch (statusCode)
        {
            case HttpStatusCode.TooManyRequests:
            {
                // Handle 429 rate limit errors with Retry-After header support
                var rateLimitException = new HttpRequestException(
                    "The Autodesk API rate limit was reached.",
                    null,
                    statusCode);
                
                // Try to get Retry-After header value
                if (response.Headers.RetryAfter != null)
                {
                    try
                    {
                        int retryAfterSeconds = 0;
                        if (response.Headers.RetryAfter.Delta.HasValue)
                        {
                            retryAfterSeconds = (int)Math.Ceiling(response.Headers.RetryAfter.Delta.Value.TotalSeconds);
                        }
                        else if (response.Headers.RetryAfter.Date.HasValue)
                        {
                            var retryAfter = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                            retryAfterSeconds = (int)Math.Ceiling(retryAfter.TotalSeconds);
                        }
                        
                        // Validate and bound the retry-after value
                        // Minimum 1 second, maximum 600 seconds (10 minutes)
                        retryAfterSeconds = Math.Min(Math.Max(1, retryAfterSeconds), 600);
                        
                        // Add to exception data so retry policy can use it
                        rateLimitException.Data["RetryAfter"] = retryAfterSeconds;
                        Config.Logger?.Warn($"Rate limit hit (429) from {requestUri}. Server says retry after {retryAfterSeconds} seconds (bounded to 1-600 range).");
                        
                        // Log if we had to cap the value
                        if (response.Headers.RetryAfter.Delta?.TotalSeconds > 600 ||
                            (response.Headers.RetryAfter.Date.HasValue && 
                             (response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds > 600))
                        {
                            Config.Logger?.Info($"Server requested retry-after exceeding 600 seconds, capped to 600 for safety.");
                        }
                    }
                    catch (Exception ex)
                    {
                        Config.Logger?.Warn($"Failed to parse Retry-After header: {ex.Message}. Will use exponential backoff.");
                    }
                }
                else
                {
                    Config.Logger?.Warn($"Rate limit hit (429) from {requestUri}. No Retry-After header provided.");
                }
                
                throw rateLimitException;
            }
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
            {
                // A 403 is a permission failure, not an expired token. A 401 is
                // invalidated by SendAuthorizedGetAsync while holding the lock,
                // and only if it still refers to the rejected token generation.
                var unauthorizedAccessException = new HttpRequestException(
                    "The Autodesk API rejected the request credentials or permissions.",
                    null,
                    statusCode);
                Config.Logger?.Error(unauthorizedAccessException,
                    $"Autodesk API request to {requestUri} returned {statusCodeAsInt}. " +
                    "Check the client credentials, Custom Integration, API access, and project permissions. " +
                    $"See {moreDetailsUrl} for more details.");
                throw unauthorizedAccessException;
            }
            case HttpStatusCode.NotFound:
            {
                var notFoundException = new HttpRequestException(
                    "The requested Autodesk API resource was not found.",
                    null,
                    statusCode);
                Config.Logger?.Error(notFoundException, $"{requestUri} not found.");
                throw notFoundException;
            }
            default:
            {
                var httpRequestException = new HttpRequestException(
                    $"The Autodesk API returned HTTP {statusCodeAsInt}.",
                    null,
                    statusCode);
                Config.Logger?.Error(httpRequestException,
                    $"Error {statusCodeAsInt} received from {requestUri}. " +
                    $"See {moreDetailsUrl} for more details.");
                throw httpRequestException;
            }
        }
    }

    // Helper class to deserialize the API response
    private class SignedUrlResponse
    {
        public SignedUrlResponse() { }
        [JsonPropertyName("url")] public string Url { get; set; }
    }
}
