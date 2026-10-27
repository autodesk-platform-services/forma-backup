using System.Text.Json;
using System.Text.Json.Serialization;

namespace FormaBackup.ApiClient.Entities;

public class BackupManifest
{
    public const string CurrentTool = "Forma Backup";
    public const int CurrentSchemaVersion = 2;

    public BackupManifest() : this(StringComparer.Ordinal)
    {
    }

    public BackupManifest(StringComparer pathComparer)
    {
        Files = new Dictionary<string, FileManifestEntry>(pathComparer);
        Folders = new Dictionary<string, FolderManifestEntry>(pathComparer);
        BackupDate = DateTime.Now;
        BackupDirectory = string.Empty;
    }

    [JsonPropertyName("backupDate")] public DateTime BackupDate { get; set; }

    [JsonPropertyName("backupDirectory")] public string BackupDirectory { get; set; }

    [JsonPropertyName("tool")] public string Tool { get; set; } = string.Empty;

    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }

    [JsonPropertyName("accountId")] public string AccountId { get; set; } = string.Empty;

    [JsonPropertyName("hubId")] public string HubId { get; set; } = string.Empty;

    [JsonPropertyName("files")] public Dictionary<string, FileManifestEntry> Files { get; set; }

    [JsonPropertyName("folders")] public Dictionary<string, FolderManifestEntry> Folders { get; set; }

    public void AddFile(string relativePath, FileManifestEntry entry)
    {
        var normalizedPath = PathSafety.NormalizeManifestPath(relativePath);
        if (!Files.TryAdd(normalizedPath, entry))
            throw new InvalidOperationException(
                "Two files resolve to the same portable backup path.");
    }

    public bool TryGetFile(string relativePath, out FileManifestEntry entry)
    {
        return Files.TryGetValue(PathSafety.NormalizeManifestPath(relativePath), out entry);
    }

    public void AddFolder(string relativePath, FolderManifestEntry entry)
    {
        var normalizedPath = PathSafety.NormalizeManifestPath(relativePath);
        if (!Folders.TryAdd(normalizedPath, entry))
            throw new InvalidOperationException(
                "Two folders resolve to the same portable backup path.");
    }

    public void BindToSource(string accountId, string hubId)
    {
        var source = NormalizeSource(accountId, hubId);
        Tool = CurrentTool;
        SchemaVersion = CurrentSchemaVersion;
        AccountId = source.AccountId;
        HubId = source.HubId;
    }

    public void EnsureMatchesSource(string accountId, string hubId)
    {
        ValidateHeader();
        var expected = NormalizeSource(accountId, hubId);
        if (!string.Equals(AccountId, expected.AccountId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(HubId, expected.HubId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The backup manifest belongs to a different Forma/ACC account or Data Management hub.");
    }

    public void SaveToFile(string filePath)
    {
        ValidateHeader();
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        var temporaryPath = $"{filePath}.tmp-{Guid.NewGuid():N}";
        PathSafety.ValidateWindowsPathLength(Path.GetFullPath(filePath));
        PathSafety.ValidateWindowsPathLength(Path.GetFullPath(temporaryPath));
        try
        {
            System.IO.File.WriteAllText(temporaryPath, json);
            System.IO.File.Move(temporaryPath, filePath, true);
        }
        finally
        {
            if (System.IO.File.Exists(temporaryPath))
                System.IO.File.Delete(temporaryPath);
        }
    }

    public static BackupManifest? LoadFromFile(string filePath, StringComparer? pathComparer = null)
    {
        if (!System.IO.File.Exists(filePath))
            return null;

        var json = System.IO.File.ReadAllText(filePath);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(json);

        // Ensure the dictionary is case-insensitive after deserialization
        if (manifest != null)
        {
            if (manifest.Files?.Any(entry => entry.Value is null) == true ||
                manifest.Folders?.Any(entry => entry.Value is null) == true)
                throw new JsonException("The backup manifest contains a null entry.");

            manifest.ValidateHeader();
            var comparer = pathComparer ?? StringComparer.Ordinal;
            manifest.Files = NormalizeDictionary(
                manifest.Files ?? new Dictionary<string, FileManifestEntry>(),
                comparer,
                "file");
            manifest.Folders = NormalizeDictionary(
                manifest.Folders ?? new Dictionary<string, FolderManifestEntry>(),
                comparer,
                "folder");
        }

        return manifest;
    }

    private void ValidateHeader()
    {
        if (!string.Equals(Tool, CurrentTool, StringComparison.Ordinal) ||
            SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException(
                "The backup manifest is missing a supported Forma Backup format marker.");

        var normalized = NormalizeSource(AccountId, HubId);
        AccountId = normalized.AccountId;
        HubId = normalized.HubId;
    }

    private static Dictionary<string, TEntry> NormalizeDictionary<TEntry>(
        IReadOnlyDictionary<string, TEntry> source,
        StringComparer comparer,
        string entryType)
    {
        var result = new Dictionary<string, TEntry>(comparer);
        foreach (var entry in source)
        {
            string normalizedPath;
            try
            {
                normalizedPath = PathSafety.NormalizeManifestPath(entry.Key);
            }
            catch (ArgumentException ex)
            {
                throw new JsonException(
                    $"The backup manifest contains an invalid {entryType} path.", ex);
            }

            if (!result.TryAdd(normalizedPath, entry.Value))
                throw new JsonException(
                    $"The backup manifest contains colliding canonical {entryType} paths.");
        }

        return result;
    }

    private static (string AccountId, string HubId) NormalizeSource(string accountId, string hubId)
    {
        var bareAccountId = accountId?.Trim();
        var normalizedHubId = hubId?.Trim();
        if (normalizedHubId?.StartsWith("b.", StringComparison.OrdinalIgnoreCase) == true)
            normalizedHubId = normalizedHubId[2..];

        if (!Guid.TryParse(bareAccountId, out var accountGuid) ||
            !Guid.TryParse(normalizedHubId, out var hubGuid) ||
            accountGuid != hubGuid)
            throw new InvalidDataException(
                "The backup manifest does not contain a valid matching account and Data Management hub identity.");

        var canonicalAccountId = accountGuid.ToString("D");
        return (canonicalAccountId, $"b.{canonicalAccountId}");
    }
}

public class FolderManifestEntry
{
    [JsonPropertyName("folderId")] public string? FolderId { get; set; }

    [JsonPropertyName("projectId")] public string ProjectId { get; set; } = string.Empty;
}

public class FileManifestEntry
{
    [JsonPropertyName("sha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ContentSha256 { get; set; }

    [JsonPropertyName("fileId")] public string FileId { get; set; }

    [JsonPropertyName("versionNumber")] public int VersionNumber { get; set; }

    [JsonPropertyName("lastModifiedTime")] public DateTime LastModifiedTime { get; set; }

    [JsonPropertyName("storageSize")] public long StorageSize { get; set; }

    [JsonPropertyName("name")] public string Name { get; set; }

    [JsonPropertyName("projectId")] public string ProjectId { get; set; }

    public bool IsEquivalentTo(FileManifestEntry other)
    {
        if (other == null) return false;

        return FileId == other.FileId &&
               VersionNumber == other.VersionNumber &&
               LastModifiedTime == other.LastModifiedTime &&
               StorageSize == other.StorageSize;
    }
}
