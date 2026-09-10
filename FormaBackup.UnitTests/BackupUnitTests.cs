using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using FluentAssertions;
using Library.Logger;
using NSubstitute;
using Polly.Retry;
using Xunit;

namespace FormaBackup.Backup.UnitTests;

public class BackupUnitTests
{
    private const string BackupDirectory = @"C:\FormaBackup";
    private const string ClientId = "unit-test-client-id";
    private const string ClientSecret = "unit-test-client-secret";
    private const string AccountId = "7c38872a-5127-4a95-b9ee-4014256e29ad";
    private const string Projects = "Test Project, 7468066c-53e6-4acf-8086-6b5fce0048d6";
    private const int BackupsToRotate = 5;
    private const string SmtpHost = "smtp.yourlocalnetwork.com";
    private const int SmtpPort = 587;
    private const string SmtpUsername = "username";
    private const string SmtpPassword = "password";
    private const string SmtpFromAddress = "noreply@yourlocalnetwork.com";
    private const string SmtpFromName = "Forma Backup";
    private const string SmtpToAddress = "example@example.com";
    private const int RetryAttempts = 5;
    private const int InitialRetryInSeconds = 3;
    private const int MaxDegreeOfParallelism = 4;

    private readonly string[] _args =
    {
        "--backupdirectory", BackupDirectory, "--clientid", ClientId, "--clientsecret", ClientSecret, "--accountid",
        AccountId, "--hubid", AccountId, "--projectstobackup", Projects, "--projectstoexclude", Projects,
        "--backupstorotate",
        $"{BackupsToRotate}", "--smtphost", SmtpHost, "--smtpport", $"{SmtpPort}", "--smtpusername", SmtpUsername,
        "--smtppassword",
        SmtpPassword, "--smtpfromaddress", SmtpFromAddress, "--smtpenablessl", "--smtpfromname",
        SmtpFromName, "--smtptoaddress", SmtpToAddress, "--debuglogging", "--tracelogging", "--dryrun",
        "--retryattempts", $"{RetryAttempts}", "--initialretryinseconds", $"{InitialRetryInSeconds}",
        "--maxdegreeofparallelism", $"{MaxDegreeOfParallelism}", "--force-full-download"
    };

    private readonly List<string> _projectsList = new() { "Test Project", "7468066c-53e6-4acf-8086-6b5fce0048d6" };

    [Fact]
    public void BackupConfiguration_Should_Parse_CommandLineArgs()
    {
        // Act
        var sut = new BackupConfiguration(_args);

        // Assert   
        sut.BackupDirectory.Should().Be(Path.GetFullPath(BackupDirectory));
        sut.ClientId.Should().Be(ClientId);
        sut.ClientSecret.Should().Be(ClientSecret);
        sut.AccountId.Should().Be(AccountId);
        sut.HubId.Should().Be($"b.{AccountId}");
        sut.ProjectsToBackup.Count.Should().Be(2);
        sut.ProjectsToBackup[0].Should().Be(_projectsList[0]);
        sut.ProjectsToBackup[1].Should().Be(_projectsList[1]);
        sut.ProjectsToExclude.Count.Should().Be(2);
        sut.ProjectsToExclude[0].Should().Be(_projectsList[0]);
        sut.ProjectsToExclude[1].Should().Be(_projectsList[1]);
        sut.BackupsToRotate.Should().Be(5);
        sut.SmtpHost.Should().Be(SmtpHost);
        sut.SmtpPort.Should().Be(SmtpPort);
        sut.SmtpUsername.Should().Be(SmtpUsername);
        sut.SmtpPassword.Should().Be(SmtpPassword);
        sut.SmtpFromAddress.Should().Be(SmtpFromAddress);
        sut.SmtpFromName.Should().Be(SmtpFromName);
        sut.SmtpToAddress.Should().Be(SmtpToAddress);
        sut.DebugLogging.Should().BeTrue();
        sut.TraceLogging.Should().BeTrue();
        sut.DryRun.Should().BeTrue();
        sut.RetryAttempts.Should().Be(RetryAttempts);
        sut.InitialRetryInSeconds.Should().Be(InitialRetryInSeconds);
        sut.MaxDegreeOfParallelism.Should().Be(MaxDegreeOfParallelism);
        sut.ForceFullDownload.Should().BeTrue();
    }

    [Fact]
    public void Backup_Should_Map_BackupConfiguration_to_ApiClient()
    {
        // Arrange
        var backupConfiguration = new BackupConfiguration(_args);
        var logger = Substitute.For<ILogger>();

        // Act
        var sut = new Backup(backupConfiguration, logger);

        // Assert
        sut.ApiClient.Config.AccountId.Should().Be(AccountId);
        sut.ApiClient.Config.ClientId.Should().Be(ClientId);
        sut.ApiClient.Config.ClientSecret.Should().Be(ClientSecret);
        sut.ApiClient.Config.HubId.Should().Be($"b.{AccountId}");
        sut.ApiClient.Config.DryRun.Should().BeTrue();
        sut.ApiClient.Config.RetryAttempts.Should().Be(RetryAttempts);
        sut.ApiClient.Config.InitialRetryInSeconds.Should().Be(InitialRetryInSeconds);
        sut.ApiClient.Config.MaxDegreeOfParallelism.Should().Be(MaxDegreeOfParallelism);
        sut.ApiClient.Config.RetryPolicy.Should().BeOfType<AsyncRetryPolicy>();
        sut.ApiClient.Config.HttpClient.Should().BeOfType<HttpClient>();
        sut.ApiClient.Config.Logger.Should().NotBeNull();
    }

    [Fact]
    public void BackupConfiguration_Should_Read_Environment_Credentials_And_Derive_AccountId()
    {
        const string environmentClientId = "environment-client-id";
        const string environmentClientSecret = "environment-client-secret";
        const string environmentHubId = "b.7f410869-0aec-47a8-92e5-15edcb841bd1";
        var variableNames = new[]
        {
            "FORMA_BACKUP_CLIENT_ID",
            "FORMA_BACKUP_CLIENT_SECRET",
            "FORMA_BACKUP_ACCOUNT_ID",
            "FORMA_BACKUP_HUB_ID"
        };
        var originalValues = variableNames.ToDictionary(name => name, Environment.GetEnvironmentVariable);

        try
        {
            Environment.SetEnvironmentVariable("FORMA_BACKUP_CLIENT_ID", environmentClientId);
            Environment.SetEnvironmentVariable("FORMA_BACKUP_CLIENT_SECRET", environmentClientSecret);
            Environment.SetEnvironmentVariable("FORMA_BACKUP_ACCOUNT_ID", null);
            Environment.SetEnvironmentVariable("FORMA_BACKUP_HUB_ID", environmentHubId);

            var sut = new BackupConfiguration(new[] { "--backupdirectory", BackupDirectory });

            sut.ClientId.Should().Be(environmentClientId);
            sut.ClientSecret.Should().Be(environmentClientSecret);
            sut.AccountId.Should().Be("7f410869-0aec-47a8-92e5-15edcb841bd1");
            sut.HubId.Should().Be(environmentHubId);
        }
        finally
        {
            foreach (var (name, value) in originalValues)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public void BackupConfiguration_CommandLineAccount_Should_Override_EnvironmentHub()
    {
        const string accountId = "08cd9b58-69c7-498d-b7d9-6b56519fae0f";
        var originalHubId = Environment.GetEnvironmentVariable("FORMA_BACKUP_HUB_ID");

        try
        {
            Environment.SetEnvironmentVariable(
                "FORMA_BACKUP_HUB_ID",
                "b.c79da726-e95a-4047-bd15-a453b4e85fbf");
            var sut = new BackupConfiguration(new[]
            {
                "--backupdirectory", BackupDirectory,
                "--clientid", ClientId,
                "--clientsecret", ClientSecret,
                "--accountid", accountId
            });

            sut.AccountId.Should().Be(accountId);
            sut.HubId.Should().Be($"b.{accountId}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORMA_BACKUP_HUB_ID", originalHubId);
        }
    }

    [Fact]
    public void BackupConfiguration_Should_Reject_Mismatched_AccountAndHub()
    {
        Action act = () => new BackupConfiguration(new[]
        {
            "--backupdirectory", BackupDirectory,
            "--clientid", ClientId,
            "--clientsecret", ClientSecret,
            "--accountid", "c13e739c-cdac-45a9-871c-9034cb945cdc",
            "--hubid", "b.e675b89d-1a42-4b9c-a6eb-37ec84a335dd"
        });

        act.Should().Throw<ArgumentException>().WithMessage("*different accounts*");
    }

    [Fact]
    public void BackupConfiguration_Should_Normalize_Prefixed_AccountId()
    {
        const string accountId = "70b92084-b44e-4623-b752-75085440e36f";
        var sut = new BackupConfiguration(new[]
        {
            "--backupdirectory", BackupDirectory,
            "--clientid", ClientId,
            "--clientsecret", ClientSecret,
            "--accountid", $"b.{accountId}"
        });

        sut.AccountId.Should().Be(accountId);
        sut.HubId.Should().Be($"b.{accountId}");
    }

    [Fact]
    public void DryRun_Should_Reject_NonEmpty_Destination()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"forma-backup-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "existing.bin"), "preserve me");

        try
        {
            Action act = () => Backup.ValidateDryRunDestination(directory);
            act.Should().Throw<InvalidOperationException>().WithMessage("*dedicated empty destination*");
            File.ReadAllText(Path.Combine(directory, "existing.bin")).Should().Be("preserve me");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void BackupConfiguration_Should_Reject_FilesystemRoot()
    {
        var filesystemRoot = Path.GetPathRoot(Path.GetFullPath(Path.DirectorySeparatorChar.ToString()))!;

        Action act = () => new BackupConfiguration(new[]
        {
            "--backupdirectory", filesystemRoot,
            "--clientid", ClientId,
            "--clientsecret", ClientSecret,
            "--accountid", AccountId
        });

        act.Should().Throw<ArgumentException>().WithMessage("*filesystem root*");
    }

    [Fact]
    public void BackupConfiguration_Should_Canonicalize_TrailingSeparator()
    {
        var directory = Path.Combine(Path.GetTempPath(), "forma-backup-config-test") + Path.DirectorySeparatorChar;
        var sut = new BackupConfiguration(new[]
        {
            "--backupdirectory", directory,
            "--clientid", ClientId,
            "--clientsecret", ClientSecret,
            "--accountid", AccountId
        });

        sut.BackupDirectory.Should().Be(Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    [Theory]
    [InlineData("b.")]
    [InlineData("a.70b92084-b44e-4623-b752-75085440e36f")]
    [InlineData("not-a-guid")]
    public void BackupConfiguration_Should_Reject_Malformed_HubId(string hubId)
    {
        Action act = () => new BackupConfiguration(new[]
        {
            "--backupdirectory", BackupDirectory,
            "--clientid", ClientId,
            "--clientsecret", ClientSecret,
            "--hubid", hubId
        });

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AcquireRunLock_Should_Prevent_Overlapping_Backups()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"forma-backup-lock-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, ".forma-backup.lock");
        File.WriteAllText(lockPath, "preexisting marker");

        try
        {
            using (Backup.AcquireRunLock(directory))
            {
                Action overlappingRun = () => Backup.AcquireRunLock(directory).Dispose();
                overlappingRun.Should().Throw<InvalidOperationException>()
                    .WithMessage("*already using*");
            }

            using (var nextRun = Backup.AcquireRunLock(directory))
                nextRun.Should().NotBeNull();
            File.ReadAllText(lockPath).Should().Be("preexisting marker");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DryRun_Should_Allow_A_Stale_Regular_RunLock()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"forma-backup-dry-lock-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ".forma-backup.lock"), string.Empty);

        try
        {
            Action act = () => Backup.ValidateDryRunDestination(directory);
            act.Should().NotThrow();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
