// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using Serilog;
using Serilog.Extensions.Logging;
using System.Globalization;

namespace Logibooks.Alta.Monitoring;

internal static class RollingFileLogging
{
    public static string? GetLogDirectory(
        IConfiguration configuration,
        string configurationDirectory,
        string? directoryOverride)
    {
        var settings = configuration.GetSection("Logging:File");
        if (!settings.GetValue("Enabled", OperatingSystem.IsWindows()))
        {
            return null;
        }

        var directory = directoryOverride ?? settings["Directory"] ?? ServiceConstants.LogDirectoryName;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory, configurationDirectory));
    }

    public static void AddRollingFile(this ILoggingBuilder logging, string? directory)
    {
        if (directory is null)
        {
            return;
        }

        var path = Path.Combine(directory, "alta-.log");
        logging.Services.AddSingleton<ILoggerProvider>(_ => new SerilogLoggerProvider(
            new LoggerConfiguration()
                .MinimumLevel.Verbose()
                .WriteTo.File(
                    path,
                    outputTemplate: "{Timestamp:G} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                    formatProvider: CultureInfo.CurrentCulture,
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 10 * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    retainedFileCountLimit: 14,
                    shared: true)
                .CreateLogger(),
            dispose: true));
    }
}
