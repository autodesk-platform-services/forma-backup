using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Xunit;

namespace FormaBackup.Backup.UnitTests;

public class SettingsLoaderTests
{
    private const string Account = "bd709246-ee20-4c56-bf95-d444651b78a9";
    private const string OtherAccount = "3fdb4780-bb07-4d8e-ac93-981e74170319";

    private static Dictionary<string, string?> Primary() => new()
    {
        ["APS_CLIENT_ID"] = "public-test-client",
        ["APS_CLIENT_SECRET"] = "test-only-secret",
        ["FORMA_HUB_ID"] = $"b.{Account}"
    };

    private static CommandLineArgs Args() => new()
    {
        BackupDirectory = Path.Combine(Path.GetTempPath(), "forma-settings-test"),
        BackupsToRotate = 1,
        MaxDegreeOfParallelism = 8
    };

    [Fact]
    public void Parse_Supports_Export_Quotes_Comments_And_Literal_Shell_Syntax()
    {
        var parsed = SettingsLoader.Parse(
            "# comment\nexport APS_CLIENT_ID = example-id # comment\r\n" +
            "APS_CLIENT_SECRET='  dollar$#=secret  ' # comment\n" +
            "VALUE=\"line\\nquote\\\"slash\\\\end\"\n" +
            "LITERAL=$(touch /tmp/must-not-execute)-${HOME}\n" +
            "URL=https://example.test/#fragment\nEMPTY=\n");

        parsed["APS_CLIENT_ID"].Should().Be("example-id");
        parsed["APS_CLIENT_SECRET"].Should().Be("  dollar$#=secret  ");
        parsed["VALUE"].Should().Be("line\nquote\"slash\\end");
        parsed["LITERAL"].Should().Be("$(touch /tmp/must-not-execute)-${HOME}");
        parsed["URL"].Should().Be("https://example.test/#fragment");
        parsed["EMPTY"].Should().BeEmpty();
    }

    [Theory]
    [InlineData("APS_CLIENT_SECRET='do-not-echo-this")]
    [InlineData("APS_CLIENT_SECRET=\"do-not-echo-this\" extra")]
    [InlineData("invalid secret do-not-echo-this")]
    [InlineData("BAD-KEY=do-not-echo-this")]
    public void Invalid_Lines_Report_Number_Without_Disclosing_Values(string input)
    {
        Action parse = () => SettingsLoader.Parse("# first line\n" + input);
        parse.Should().Throw<ArgumentException>().WithMessage("*line 2*")
            .Which.Message.Should().NotContain("do-not-echo-this");
    }

    [Fact]
    public void Load_Overlays_Nonblank_Process_Values_Without_Mutating_Environment()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forma-settings-{Guid.NewGuid():N}.env.local");
        var originalClientId = Environment.GetEnvironmentVariable("APS_CLIENT_ID");
        try
        {
            File.WriteAllText(path, "APS_CLIENT_ID=file-id\nAPS_CLIENT_SECRET=file-secret\nFORMA_HUB_ID=file-hub\n");
            var values = SettingsLoader.Load(path, new Dictionary<string, string?>
            {
                ["APS_CLIENT_ID"] = "process-id",
                ["APS_CLIENT_SECRET"] = "  ",
                ["FORMA_HUB_ID"] = null
            });
            values["APS_CLIENT_ID"].Should().Be("process-id");
            values["APS_CLIENT_SECRET"].Should().Be("file-secret");
            values["FORMA_HUB_ID"].Should().Be("file-hub");
            Environment.GetEnvironmentVariable("APS_CLIENT_ID").Should().Be(originalClientId);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_Missing_File_Uses_Process_Only()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forma-missing-{Guid.NewGuid():N}.env.local");
        var values = SettingsLoader.Load(path, Primary());
        values["APS_CLIENT_ID"].Should().Be("public-test-client");
    }

    [Fact]
    public void Parse_Bom_And_Duplicate_Keys_Use_Last_File_Value()
    {
        var values = SettingsLoader.Parse("\uFEFF  # comment\nAPS_CLIENT_ID=first\nAPS_CLIENT_ID=last\n");
        values["APS_CLIENT_ID"].Should().Be("last");
    }

    [Fact]
    public void Oversized_Dotenv_Is_Rejected_Before_Configuration()
    {
        Action parse = () => SettingsLoader.Parse(new string('X', 1024 * 1024 + 1));
        parse.Should().Throw<ArgumentException>().WithMessage("*1 MiB*");
    }

    [Fact]
    public void Primary_APS_Aliases_Are_Loaded_And_Hub_Is_Normalized()
    {
        var settings = Primary();
        settings["FORMA_HUB_ID"] = Account;
        var config = new BackupConfiguration(Args(), settings);
        config.ClientId.Should().Be("public-test-client");
        config.ClientSecret.Should().Be("test-only-secret");
        config.AccountId.Should().Be(Account);
        config.HubId.Should().Be($"b.{Account}");
    }

    [Fact]
    public void Forma_Overrides_Primary_Aliases_Including_Account_Identifier_Group()
    {
        var settings = Primary();
        settings["FORMA_BACKUP_CLIENT_ID"] = "legacy-override-id";
        settings["FORMA_BACKUP_CLIENT_SECRET"] = "legacy-override-secret";
        settings["FORMA_BACKUP_ACCOUNT_ID"] = OtherAccount;
        var config = new BackupConfiguration(Args(), settings);
        config.ClientId.Should().Be("legacy-override-id");
        config.ClientSecret.Should().Be("legacy-override-secret");
        config.HubId.Should().Be($"b.{OtherAccount}");
    }

    [Fact]
    public void Command_Line_Overrides_Both_Settings_Families_As_A_Group()
    {
        var settings = Primary();
        settings["FORMA_BACKUP_CLIENT_SECRET"] = "legacy";
        var args = Args();
        args.ClientId = "cli-id"; args.ClientSecret = "cli-secret"; args.AccountId = OtherAccount;
        var config = new BackupConfiguration(args, settings);
        config.ClientId.Should().Be("cli-id");
        config.ClientSecret.Should().Be("cli-secret");
        config.HubId.Should().Be($"b.{OtherAccount}");
    }

    [Fact]
    public void Quoted_Secret_Spaces_Are_Preserved_And_Empty_Overrides_Are_Ignored()
    {
        var settings = Primary();
        settings["APS_CLIENT_SECRET"] = "  secret-with-spaces  ";
        settings["FORMA_BACKUP_CLIENT_ID"] = " ";
        settings["FORMA_BACKUP_CLIENT_SECRET"] = null;
        var config = new BackupConfiguration(Args(), settings);
        config.ClientId.Should().Be("public-test-client");
        config.ClientSecret.Should().Be("  secret-with-spaces  ");
    }

    [Fact]
    public void Smtp_Default_Requires_StartTls_On_Port_587()
    {
        var config = new BackupConfiguration(Args(), Primary());
        config.SmtpPort.Should().Be(587);
        config.SmtpSecurity.Should().Be("starttls");
        config.SmtpEnableSsl.Should().BeTrue();
    }

    [Theory]
    [InlineData(587, "starttls")]
    [InlineData(465, "ssl")]
    public void Legacy_Ssl_Option_Is_A_Secure_Alias(int port, string expected)
    {
        var args = Args(); args.SmtpEnableSsl = true; args.SmtpPort = port;
        new BackupConfiguration(args, Primary()).SmtpSecurity.Should().Be(expected);
    }

    [Fact]
    public void Plaintext_Is_Explicit_And_Unauthenticated_Only()
    {
        var args = Args(); args.SmtpSecurity = "none"; args.SmtpPort = 25;
        new BackupConfiguration(args, Primary()).SmtpEnableSsl.Should().BeFalse();
        args.SmtpUsername = "user"; args.SmtpPassword = "not-for-plaintext";
        Action create = () => new BackupConfiguration(args, Primary());
        create.Should().Throw<ArgumentException>().WithMessage("*require TLS*");
    }

    [Fact]
    public void Smtp_Explicit_ImplicitTls_Is_Preserved_And_Unknown_Modes_Are_Rejected()
    {
        var args = Args(); args.SmtpSecurity = " SSL "; args.SmtpEnableSsl = true;
        new BackupConfiguration(args, Primary()).SmtpSecurity.Should().Be("ssl");
        args.SmtpEnableSsl = false; args.SmtpSecurity = "auto-downgrade";
        Action create = () => new BackupConfiguration(args, Primary());
        create.Should().Throw<ArgumentException>().WithMessage("*SMTP security*");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    public void Invalid_Smtp_Ports_Are_Rejected(int port)
    {
        var args = Args(); args.SmtpPort = port;
        Action create = () => new BackupConfiguration(args, Primary());
        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void New_Flags_Are_Mapped_And_Readonly_Mode_Cannot_Create_Placeholders()
    {
        var args = Args(); args.EnumerateOnly = true; args.VerifyLocalHashes = true;
        var config = new BackupConfiguration(args, Primary());
        config.EnumerateOnly.Should().BeTrue();
        config.VerifyLocalHashes.Should().BeTrue();
        args.DryRun = true;
        Action create = () => new BackupConfiguration(args, Primary());
        create.Should().Throw<ArgumentException>().WithMessage("*not both*");
    }
}
