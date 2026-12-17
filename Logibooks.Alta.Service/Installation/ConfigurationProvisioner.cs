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
    void Protect(string directoryPath, string filePath, string? logs, bool newDirectory, bool newFile, bool newLogs);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsFileAclProtector : IFileAclProtector
{
    public void Protect(string directoryPath, string filePath, string? logs, bool newDirectory, bool newFile, bool newLogs)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Configuration ACLs require Windows.");
        }

        // Never replace the ACL of an existing user-selected folder.
        var shared = directoryPath.Equals(logs, StringComparison.OrdinalIgnoreCase);
        if (newDirectory || IsManagedDirectory(directoryPath))
        {
            new DirectoryInfo(directoryPath).SetAccessControl(CreateDirectorySecurity(isLogDirectory: shared));
        }
        if (newFile || filePath.Equals(ConfigurationPaths.GetDefaultConfigurationPath(), StringComparison.OrdinalIgnoreCase))
        {
            new FileInfo(filePath).SetAccessControl(CreateFileSecurity());
        }

        if (logs is not null && !shared && (newLogs || IsManagedDirectory(logs)))
        {
            Directory.CreateDirectory(logs).SetAccessControl(CreateDirectorySecurity(isLogDirectory: true));
        }
    }

    internal static bool IsManagedDirectory(string path)
    {
        var root = Path.GetDirectoryName(ConfigurationPaths.GetDefaultConfigurationPath())!;
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(Path.Combine(root, ServiceConstants.LogDirectoryName), StringComparison.OrdinalIgnoreCase);
    }

    internal static DirectorySecurity CreateDirectorySecurity(bool isLogDirectory)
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
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        if (isLogDirectory)
        {
            // Logs can share the configuration directory or be above it. Keep write
            // access local to the folder and let the creator rotate its own files.
            directorySecurity.AddAccessRule(new FileSystemAccessRule(
                Sid(WellKnownSidType.LocalServiceSid), FileSystemRights.CreateFiles, AccessControlType.Allow));
            directorySecurity.AddAccessRule(new FileSystemAccessRule(
                Sid(WellKnownSidType.CreatorOwnerSid), FileSystemRights.Modify,
                InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly | PropagationFlags.NoPropagateInherit,
                AccessControlType.Allow));
        }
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
        var newFile = !File.Exists(configurationPath);
        var logs = ResolveLogDirectory(configurationDirectory, newFile);
        // Creating the configuration parents may also create the selected log directory.
        var newLogs = logs is not null && !Directory.Exists(logs);
        Directory.CreateDirectory(configurationDirectory);
        if (newFile)
        {
            using var template = OpenTemplate();
            using var destination = new FileStream(configurationPath, FileMode.CreateNew, FileAccess.Write);
            template.CopyTo(destination);
        }

        aclProtector.Protect(configurationDirectory, configurationPath, logs, newDirectory, newFile, newLogs);
    }

    private static Stream OpenTemplate() =>
        typeof(ConfigurationProvisioner).Assembly.GetManifestResourceStream(ServiceConstants.ConfigurationTemplateFileName)
        ?? throw new InvalidOperationException("The embedded configuration template is missing.");

    private string? ResolveLogDirectory(string configurationDirectory, bool newFile)
    {
        using var configuration = new ConfigurationManager();
        if (newFile)
        {
            using var template = OpenTemplate();
            configuration.AddJsonStream(template);
        }
        else
        {
            configuration.AddJsonFile(configurationPath);
        }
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
        return RollingFileLogging.GetLogDirectory(configuration, configurationDirectory, logDirectory);
    }
}
