using FormaBackup.ApiClient.Entities;

namespace FormaBackup.Backup.Entities;

public class ProjectBackup : Project
{
    public ProjectBackup(ApiClient.ApiClient apiClient) : base(apiClient)
    {
    }

    public DateTime? BackupStartedAt { get; set; }
    public DateTime? BackupFinishedAt { get; set; }
    public bool EnumerationSucceeded { get; set; }
    public bool DownloadSucceeded { get; set; }
    public string? FailureMessage { get; set; }
    public string BackupDirectoryName { get; set; } = string.Empty;
    public int FilesReused { get; set; }
    public int FilesDownloaded { get; set; }
    internal SyncPathPlan? SyncPathPlan { get; set; }
}
