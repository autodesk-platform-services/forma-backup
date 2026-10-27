using FormaBackup.ApiClient;
using FormaBackup.ApiClient.Entities;

namespace FormaBackup.Backup.Entities;

public class ProjectBackup : Project
{
    public ProjectBackup(ApiClient.ApiClient apiClient) : base(apiClient)
    {
    }

    public ProjectBackup(ApiClient.ApiClient apiClient, Project project) : base(apiClient)
    {
        ArgumentNullException.ThrowIfNull(project);
        ProjectId = project.ProjectId;
        AccountId = project.AccountId;
        Name = project.Name;
        RootFolderId = project.RootFolderId;
        RootFolder = project.RootFolder;
        BackupDirectoryName = PathSafety.SanitizeSegment(project.Name);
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
