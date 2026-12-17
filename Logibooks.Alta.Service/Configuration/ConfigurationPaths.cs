// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

namespace Logibooks.Alta.Configuration;

internal static class ConfigurationPaths
{
    public const string ConfigurationPathEnvironmentVariable = "LOGIBOOKS_ALTA_CONFIG_PATH";

    public static string GetDirectoryPath() => Path.GetDirectoryName(GetConfigurationPath())
        ?? throw new InvalidOperationException("The configuration path has no parent directory.");

    public static string GetConfigurationPath()
    {
        var configuredPath = Environment.GetEnvironmentVariable(ConfigurationPathEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        return GetDefaultConfigurationPath();
    }

    public static string GetDefaultConfigurationPath()
    {
        var directory = OperatingSystem.IsWindows()
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                ServiceConstants.ConfigurationDirectoryName)
            : "/etc/logibooks/alta";
        return Path.Combine(directory, ServiceConstants.ConfigurationFileName);
    }
}

internal sealed record StartupPaths(string? ConfigurationFile = null, string? LogDirectory = null)
{
    public static StartupPaths Parse(string[] args, bool installing = false)
    {
        string? configurationFile = null;
        string? logDirectory = null;
        for (var i = 0; i < args.Length; i++)
        {
            var parts = args[i].Split('=', 2);
            var isConfig = parts[0].Equals("--config", StringComparison.OrdinalIgnoreCase);
            if (!isConfig && !parts[0].Equals("--log-dir", StringComparison.OrdinalIgnoreCase))
            {
                if (installing)
                {
                    throw new ArgumentException("/Install accepts only --config and --log-dir.");
                }
                continue;
            }

            var value = parts.Length == 2 ? parts[1] : ++i < args.Length ? args[i] : null;
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Missing path for {parts[0]}.");
            }
            if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                throw new ArgumentException($"Invalid path for {parts[0]}.");
            }

            var path = Path.GetFullPath(value);
            if (isConfig)
            {
                if (Path.EndsInDirectorySeparator(path) || Directory.Exists(path))
                {
                    throw new ArgumentException("--config requires a file path.");
                }
                configurationFile = path;
            }
            else
            {
                if (File.Exists(path))
                {
                    throw new ArgumentException("--log-dir requires a directory path.");
                }
                logDirectory = Path.TrimEndingDirectorySeparator(path);
            }
        }
        if (installing)
        {
            // SCM does not inherit the environment of the process that registers the service.
            configurationFile ??= ConfigurationPaths.GetConfigurationPath();
        }
        if (logDirectory is not null && logDirectory.Equals(configurationFile,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new ArgumentException("--log-dir must not be the --config file.");
        }
        return new StartupPaths(configurationFile, logDirectory);
    }
}
