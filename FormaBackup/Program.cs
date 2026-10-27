using System.IO;
using CommandLine;
using FormaBackup.Backup;
using Library.Logger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Exceptions;
using Serilog.Sinks.SystemConsole.Themes;
using ILogger = Library.Logger.ILogger;

var parseResult = Parser.Default.ParseArguments<CommandLineArgs>(args);
if (parseResult is NotParsed<CommandLineArgs> notParsed)
{
    Environment.ExitCode = notParsed.Errors.Any(error =>
        error is not HelpRequestedError && error is not VersionRequestedError)
        ? 2
        : 0;
    return;
}

BackupConfiguration backupConfiguration;
try
{
    backupConfiguration = new BackupConfiguration(((Parsed<CommandLineArgs>)parseResult).Value);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"Forma Backup: {exception.Message}");
    Environment.ExitCode = 2;
    return;
}

using var host = Host.CreateDefaultBuilder()
    .ConfigureServices((context, services) =>
    {
        // Determine log level based on command line arguments
        var logLevel = backupConfiguration.TraceLogging ? LogEventLevel.Verbose :
            backupConfiguration.DebugLogging ? LogEventLevel.Debug :
            LogEventLevel.Information;

        // Serilog logging setup - code-first configuration
        var logDirectory = Path.Combine(AppContext.BaseDirectory, "Logs");
        if (!backupConfiguration.EnumerateOnly) Directory.CreateDirectory(logDirectory);

        var loggerConfiguration = new LoggerConfiguration()
            .MinimumLevel.Is(logLevel)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
            .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithExceptionDetails()
            .WriteTo.Console(
                theme: AnsiConsoleTheme.Code,
                outputTemplate: "[{Timestamp:HH:mm:ss} {SourceContext} {Level:u3}] {Message:lj}{NewLine}{Exception}",
                restrictedToMinimumLevel: logLevel);
        if (!backupConfiguration.EnumerateOnly)
            loggerConfiguration.WriteTo.File(
                Path.Combine(logDirectory, "log-.txt"),
                rollingInterval: RollingInterval.Day,
                outputTemplate:
                "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}",
                restrictedToMinimumLevel: LogEventLevel.Information);
        Log.Logger = loggerConfiguration.CreateLogger();

        SelfLog.Enable(Console.Error);

        // Register BackupConfiguration (already parsed above)
        services.AddSingleton(backupConfiguration);

        // Register Serilog logger as Library.Logger.ILogger
        services.AddSingleton<ILogger>(provider =>
        {
            var config = provider.GetRequiredService<BackupConfiguration>();
            return new SerilogLogger(Log.Logger, new SerilogLoggerConfiguration
            {
                LogLevel = config.TraceLogging ? LogLevel.Trace :
                    config.DebugLogging ? LogLevel.Debug :
                    LogLevel.Info,
                LogToConsole = true,
                LogToFile = !config.EnumerateOnly
            });
        });

        // Register Backup service
        services.AddSingleton<IBackup, Backup>();
    })
    .UseSerilog()
    .Build();

// Get the backup service and run it
var backup = host.Services.GetRequiredService<IBackup>();
try
{
    await backup.Run();
}
catch (Exception exception)
{
    Log.Fatal(exception, "Forma Backup failed.");
    Environment.ExitCode = 1;
}
finally
{
    Log.CloseAndFlush();
}
