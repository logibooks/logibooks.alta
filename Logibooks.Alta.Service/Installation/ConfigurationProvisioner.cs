// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using Logibooks.Alta.Configuration;
using Logibooks.Alta.Monitoring;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

namespace Logibooks.Alta.Installation;

internal interface IFileAclProtector
{
    void Protect(string directoryPath, string filePath, string? logs, bool newDirectory, bool newFile);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsFileAclProtector : IFileAclProtector
{
    public void Protect(string directoryPath, string filePath, string? logs, bool newDirectory, bool newFile)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Configuration ACLs require Windows.");
        }

        // Never replace the ACL of an existing user-selected folder.
        var defaultFile = ConfigurationPaths.GetDefaultConfigurationPath();
        var defaultDirectory = Path.GetDirectoryName(defaultFile)!;
        if (newDirectory || directoryPath.Equals(defaultDirectory, StringComparison.OrdinalIgnoreCase))
        {
            new DirectoryInfo(directoryPath).SetAccessControl(CreateDirectorySecurity(directoryPath, logs));
        }
        if (newFile || filePath.Equals(defaultFile, StringComparison.OrdinalIgnoreCase))
        {
            new FileInfo(filePath).SetAccessControl(CreateFileSecurity());
        }

        if (logs is not null && (!Directory.Exists(logs) ||
            logs.Equals(Path.Combine(defaultDirectory, ServiceConstants.LogDirectoryName), StringComparison.OrdinalIgnoreCase)))
        {
            Directory.CreateDirectory(logs).SetAccessControl(CreateLogDirectorySecurity());
        }
    }

    internal static DirectorySecurity CreateDirectorySecurity(string directoryPath, string? logs) =>
        directoryPath.Equals(logs, StringComparison.OrdinalIgnoreCase)
            ? CreateLogDirectorySecurity()
            : CreateDirectorySecurity(FileSystemRights.ReadAndExecute);

    internal static DirectorySecurity CreateLogDirectorySecurity() => CreateDirectorySecurity(FileSystemRights.Modify);

    private static DirectorySecurity CreateDirectorySecurity(FileSystemRights localServiceRights)
    {
        var directorySecurity = new DirectorySecurity();
        directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        directorySecurity.AddAccessRule(new FileSystemAccessRule(
            Sid(WellKnownSidType.BuiltinAdministratorsSid),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directorySecurity.AddAccessRule(new FileSystemAccessRule(
            Sid(WellKnownSidType.LocalSystemSid),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directorySecurity.AddAccessRule(new FileSystemAccessRule(
            Sid(WellKnownSidType.LocalServiceSid),
            localServiceRights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return directorySecurity;
    }

    internal static FileSecurity CreateFileSecurity()
    {
        var fileSecurity = new FileSecurity();
        fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            Sid(WellKnownSidType.BuiltinAdministratorsSid),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            Sid(WellKnownSidType.LocalSystemSid),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        fileSecurity.AddAccessRule(new FileSystemAccessRule(
            Sid(WellKnownSidType.LocalServiceSid),
            FileSystemRights.Read,
            AccessControlType.Allow));
        return fileSecurity;
    }

    private static SecurityIdentifier Sid(WellKnownSidType type) => new(type, null);
}

internal interface IConfigurationProvisioner
{
    void EnsureConfiguration();
}

internal sealed class ConfigurationProvisioner(
    string configurationPath,
    IFileAclProtector aclProtector,
    string? logDirectory = null) : IConfigurationProvisioner
{
    public void EnsureConfiguration()
    {
        var configurationDirectory = Path.GetDirectoryName(configurationPath)
            ?? throw new InvalidOperationException("The configuration path has no parent directory.");
        var newDirectory = !Directory.Exists(configurationDirectory);
        Directory.CreateDirectory(configurationDirectory);
        var newFile = !File.Exists(configurationPath);
        if (newFile)
        {
            using var template = typeof(ConfigurationProvisioner).Assembly.GetManifestResourceStream(
                ServiceConstants.ConfigurationTemplateFileName)
                ?? throw new InvalidOperationException("The embedded configuration template is missing.");
            using var destination = new FileStream(configurationPath, FileMode.CreateNew, FileAccess.Write);
            template.CopyTo(destination);
        }

        using var configuration = new ConfigurationManager();
        configuration.AddJsonFile(configurationPath);
        // LocalService inherits machine settings, not the installing user's shell.
        foreach (var key in new[] { "Logging:File:Enabled", "Logging:File:Directory" })
        {
            var value = Environment.GetEnvironmentVariable(key.Replace(":", "__"), EnvironmentVariableTarget.Machine)
                ?? Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Machine);
            if (value is not null)
            {
                configuration[key] = value;
            }
        }
        var logs = RollingFileLogging.GetLogDirectory(configuration, configurationDirectory, logDirectory);
        aclProtector.Protect(configurationDirectory, configurationPath, logs, newDirectory, newFile);
    }
}
