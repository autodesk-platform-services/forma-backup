using FormaBackup.ApiClient;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using Library.Logger;
using Library.SecretsManager;

[SimpleJob(RunStrategy.Monitoring, 1, 0, 3)]
public class DownloadSynchronousVsParallel
{
    private readonly ApiClient _apiClient;

    private readonly string _projectId =
        SecretsManager.GetEnvironmentVariable("FORMA_BACKUP_BENCHMARK_PROJECT_ID");

    private readonly string _rootDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());

    public DownloadSynchronousVsParallel()
    {
        var clientId = SecretsManager.GetEnvironmentVariable("FORMA_BACKUP_CLIENT_ID");
        var clientSecret = SecretsManager.GetEnvironmentVariable("FORMA_BACKUP_CLIENT_SECRET");
        var accountId = SecretsManager.GetEnvironmentVariable("FORMA_BACKUP_ACCOUNT_ID");

        _apiClient = TwoLeggedApiClient
            .Configure()
            .WithClientId(clientId)
            .AndClientSecret(clientSecret)
            .ForAccount(accountId)
            .WithOptions(options =>
            {
                options.Logger = new SerilogLogger(new SerilogLoggerConfiguration
                {
                    LogLevel = LogLevel.Debug,
                    LogToConsole = true
                });
            })
            .Create();
    }

    [Benchmark]
    public async Task ParallelLoop()
    {
        var project = await _apiClient.GetProject(_projectId);
        await project.GetContentsRecursively();
        await project.DownloadContentsRecursively(_rootDirectory);
        Directory.Delete(_rootDirectory, true);
    }

    [Benchmark]
    public async Task SynchronousLoop()
    {
        var project = await _apiClient.GetProject(_projectId);
        await project.GetContentsRecursively();
        foreach (var file in project.FilesRecursive)
            await _apiClient.DownloadFile(file, _rootDirectory);
        Directory.Delete(_rootDirectory, true);
    }
}
