// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using Logibooks.Alta.Configuration;
using Logibooks.Alta.Installation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Logibooks.Alta.Tests;

[TestFixture]
public sealed class WindowsServiceInstallerTests
{
    [Test]
    public async Task InstallAsync_CreatesConfiguresAndStartsMissingService()
    {
        var provisioner = new TestProvisioner();
        var runner = new RecordingCommandRunner((arguments, _) =>
            arguments.First() == "query"
                ? new CommandResult(1060, string.Empty, string.Empty)
                : Success());
        var installer = new WindowsServiceInstaller(
            @"C:\Program Files\Logibooks\Alta\Logibooks.Alta.Adapter.exe",
            provisioner,
            runner,
            new RecordingServiceStopWaiter());

        await installer.InstallAsync(CancellationToken.None);
        var commands = runner.Commands.Select(command => command.Arguments.First()).ToArray();
        var create = runner.Commands.Single(command => command.Arguments.First() == "create");
        var failure = runner.Commands.Single(command => command.Arguments.First() == "failure");

        Assert.Multiple(() =>
        {
            Assert.That(provisioner.Calls, Is.EqualTo(1));
            Assert.That(commands, Is.EqualTo(new[]
            {
                "query", "create", "config", "description", "failure", "failureflag", "start"
            }));
            Assert.That(create.Arguments, Does.Contain("delayed-auto"));
            Assert.That(create.Arguments, Does.Contain("NT AUTHORITY\\LocalService"));
            Assert.That(create.Arguments, Does.Contain("\"C:\\Program Files\\Logibooks\\Alta\\Logibooks.Alta.Adapter.exe\""));
            Assert.That(runner.Commands.Select(command => command.Executable), Is.All.EqualTo("sc.exe"));
            Assert.That(failure.Arguments, Does.Contain("86400"));
            Assert.That(failure.Arguments, Does.Contain("restart/5000/restart/15000/restart/60000"));
        });
    }

    [Test]
    public async Task InstallAsync_PersistsQuotedAbsolutePathsOnCreateAndUpdate()
    {
        var runner = new RecordingCommandRunner((arguments, _) =>
            arguments.First() == "query" ? new CommandResult(1060, "", "") : Success());
        var paths = StartupPaths.Parse(["--config", "custom settings.json", "--log-dir=custom logs/"], installing: true);
        var installer = new WindowsServiceInstaller(
            @"C:\Program Files\Alta.exe", new TestProvisioner(), runner, new RecordingServiceStopWaiter(), paths);

        await installer.InstallAsync(CancellationToken.None);

        var expected = "\"C:\\Program Files\\Alta.exe\" " +
            $"--config \"{Path.GetFullPath("custom settings.json")}\" --log-dir \"{Path.GetFullPath("custom logs")}\"";
        foreach (var verb in new[] { "create", "config" })
        {
            var args = runner.Commands.Single(command => command.Arguments.First() == verb).Arguments.ToArray();
            Assert.That(args[Array.IndexOf(args, "binPath=") + 1], Is.EqualTo(expected));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task InstallAsync_PersistsConfigurationFromInstallersEnvironment()
    {
        var variable = ConfigurationPaths.ConfigurationPathEnvironmentVariable;
        var previous = Environment.GetEnvironmentVariable(variable);
        var configuration = Path.GetFullPath("environment config.json");
        try
        {
            Environment.SetEnvironmentVariable(variable, configuration);
            var paths = StartupPaths.Parse(["--log-dir", "logs"], installing: true);
            var runner = new RecordingCommandRunner((_, _) => Success());
            var installer = new WindowsServiceInstaller(
                @"C:\Alta.exe", new TestProvisioner(), runner, new RecordingServiceStopWaiter(), paths);
            await installer.InstallAsync(CancellationToken.None);

            var update = runner.Commands.Single(command => command.Arguments.First() == "config");
            Assert.That(update.Arguments, Has.Some.Contains($"--config \"{configuration}\""));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Test]
    public void InstallAsync_RestoresPreviousCommandWhenNewPathsFailToStart()
    {
        const string previous = "\"C:\\Alta.exe\" --config \"D:\\Old Folder\\config.json\"";
        var runner = new RecordingCommandRunner((arguments, _) =>
            arguments.First() == "start" ? new CommandResult(1053, "", "") : Success());
        var installer = new WindowsServiceInstaller(
            @"C:\Alta.exe", new TestProvisioner(), runner, new RecordingServiceStopWaiter(),
            new StartupPaths(@"D:\New Folder\config.json"), previous);

        Assert.That(async () => await installer.InstallAsync(CancellationToken.None),
            Throws.InvalidOperationException.With.Message.Contains("1053"));
        Assert.That(runner.Commands.Last().Arguments,
            Is.EqualTo(new[] { "config", ServiceConstants.ServiceName, "binPath=", previous }));
    }

    [Test]
    public async Task InstallAsync_IsIdempotentForExistingService()
    {
        var runner = new RecordingCommandRunner((_, _) => Success());
        var installer = new WindowsServiceInstaller(
            @"C:\Alta\Logibooks.Alta.Adapter.exe",
            new TestProvisioner(),
            runner,
            new RecordingServiceStopWaiter());

        await installer.InstallAsync(CancellationToken.None);

        Assert.That(
            runner.Commands.Any(command => command.Arguments.First() == "create"),
            Is.False);
        Assert.That(
            runner.Commands.Any(command => command.Arguments.First() == "config"),
            Is.True);
    }

    [Test]
    public async Task InstallAsync_ToleratesAlreadyRunningService()
    {
        var runner = new RecordingCommandRunner((arguments, _) =>
            arguments.First() == "start"
                ? new CommandResult(1, "FAILED 1056", string.Empty)
                : Success());
        var installer = new WindowsServiceInstaller(
            @"C:\Alta\Logibooks.Alta.Adapter.exe",
            new TestProvisioner(),
            runner,
            new RecordingServiceStopWaiter());

        Assert.That(
            async () => await installer.InstallAsync(CancellationToken.None),
            Throws.Nothing);
    }

    [Test]
    public async Task UninstallAsync_StopsAndDeletesExistingService()
    {
        var runner = new RecordingCommandRunner((arguments, _) =>
            arguments.First() == "stop"
                ? new CommandResult(1, "FAILED 1062", string.Empty)
                : Success());
        var waiter = new RecordingServiceStopWaiter();
        var installer = new WindowsServiceInstaller(
            @"C:\Alta\Logibooks.Alta.Adapter.exe",
            new TestProvisioner(),
            runner,
            waiter);

        await installer.UninstallAsync(CancellationToken.None);

        Assert.That(
            runner.Commands.Select(command => command.Arguments.First()),
            Is.EqualTo(new[] { "query", "stop", "delete" }));
        Assert.That(waiter.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task UninstallAsync_DoesNothingWhenServiceIsMissing()
    {
        var runner = new RecordingCommandRunner((_, _) =>
            new CommandResult(1060, string.Empty, string.Empty));
        var installer = new WindowsServiceInstaller(
            @"C:\Alta\Logibooks.Alta.Adapter.exe",
            new TestProvisioner(),
            runner,
            new RecordingServiceStopWaiter());

        await installer.UninstallAsync(CancellationToken.None);

        Assert.That(runner.Commands, Has.Count.EqualTo(1));
        Assert.That(runner.Commands[0].Arguments.First(), Is.EqualTo("query"));
    }

    private static CommandResult Success() => new(0, string.Empty, string.Empty);

    private sealed class TestProvisioner : IConfigurationProvisioner
    {
        public int Calls { get; private set; }
        public void EnsureConfiguration() => Calls++;
    }

    private sealed class RecordingCommandRunner(
        Func<IReadOnlyCollection<string>, int, CommandResult> resultFactory) : ICommandRunner
    {
        public List<(string Executable, IReadOnlyCollection<string> Arguments)> Commands { get; } = [];

        public Task<CommandResult> RunAsync(
            string executable,
            IReadOnlyCollection<string> arguments,
            CancellationToken cancellationToken)
        {
            Commands.Add((executable, arguments));
            return Task.FromResult(resultFactory(arguments, Commands.Count));
        }
    }

    private sealed class RecordingServiceStopWaiter : IServiceStopWaiter
    {
        public int Calls { get; private set; }

        public void WaitForStopped(TimeSpan timeout)
        {
            Calls++;
            Assert.That(timeout, Is.EqualTo(TimeSpan.FromSeconds(30)));
        }
    }
}

[TestFixture]
public sealed class ConfigurationProvisionerTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"logibooks-alta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public void EnsureConfiguration_CreatesFileAndAppliesAcl()
    {
        var directory = Path.Combine(_root, "ProgramData");
        var configuration = Path.Combine(directory, "appsettings.json");
        var acl = new RecordingAclProtector();
        var provisioner = new ConfigurationProvisioner(configuration, acl);

        provisioner.EnsureConfiguration();

        using var settings = JsonDocument.Parse(File.ReadAllText(configuration));
        Assert.Multiple(() =>
        {
            Assert.That(settings.RootElement.GetProperty("Service").GetProperty("Enabled").GetBoolean(), Is.False);
            Assert.That(settings.RootElement.GetProperty("Logging").GetProperty("File").GetProperty("Enabled").GetBoolean(), Is.True);
            Assert.That(acl.Paths, Is.EqualTo(new[] { (directory, configuration) }));
            Assert.That(acl.LogDirectory, Is.EqualTo(Path.Combine(directory, "Logs")));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void EnsureConfiguration_TracksAncestorLogFolderBeforeCreatingParents(bool alreadyExists)
    {
        var logs = Path.Combine(_root, "Alta");
        var config = Path.Combine(logs, "nested", "config", "settings.json");
        if (alreadyExists)
        {
            Directory.CreateDirectory(logs);
        }

        var acl = new RecordingAclProtector();
        new ConfigurationProvisioner(config, acl, logs).EnsureConfiguration();

        Assert.That(File.Exists(config), Is.True);
        Assert.That(acl.LogDirectory, Is.EqualTo(logs));
        Assert.That(acl.NewLogs, Is.EqualTo(!alreadyExists));
    }

    [TestCase(null, "Archive")]
    [TestCase("custom logs", "custom logs")]
    public void EnsureConfiguration_PreservesExistingFileAndProvisionsEffectiveLogs(
        string? logOverride, string expectedDirectory)
    {
        var directory = Path.Combine(_root, "ProgramData");
        var configuration = Path.Combine(directory, "appsettings.json");
        Directory.CreateDirectory(directory);
        const string existing = """{ "Logging": { "File": { "Enabled": true, "Directory": "Archive" } } }""";
        File.WriteAllText(configuration, existing);
        var acl = new RecordingAclProtector();
        var provisioner = new ConfigurationProvisioner(
            configuration, acl, logOverride is null ? null : Path.Combine(directory, logOverride));

        provisioner.EnsureConfiguration();

        Assert.That(File.ReadAllText(configuration), Is.EqualTo(existing));
        Assert.That(acl.Paths, Has.Count.EqualTo(1));
        Assert.That(acl.LogDirectory, Is.EqualTo(Path.Combine(directory, expectedDirectory)));
    }

    [Test]
    [NonParallelizable]
    public void EnsureConfiguration_IgnoresInstallerProcessLoggingOverrides()
    {
        const string enabled = "Logging__File__Enabled";
        const string directory = "Logging__File__Directory";
        var oldEnabled = Environment.GetEnvironmentVariable(enabled);
        var oldDirectory = Environment.GetEnvironmentVariable(directory);
        try
        {
            Environment.SetEnvironmentVariable(enabled, "false");
            Environment.SetEnvironmentVariable(directory, "installer-only");
            var acl = new RecordingAclProtector();
            new ConfigurationProvisioner(Path.Combine(_root, "settings.json"), acl).EnsureConfiguration();

            Assert.That(acl.LogDirectory, Is.EqualTo(Path.Combine(_root, "Logs")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(enabled, oldEnabled);
            Environment.SetEnvironmentVariable(directory, oldDirectory);
        }
    }

    private sealed class RecordingAclProtector : IFileAclProtector
    {
        public List<(string Directory, string File)> Paths { get; } = [];
        public string? LogDirectory { get; private set; }
        public bool NewLogs { get; private set; }

        public void Protect(string directoryPath, string filePath, string? logs, bool newDirectory, bool newFile, bool newLogs)
        {
            LogDirectory = logs;
            NewLogs = newLogs;
            Paths.Add((directoryPath, filePath));
        }
    }
}

[TestFixture]
[Platform(Include = "Win")]
[SupportedOSPlatform("windows")]
public sealed class WindowsFileAclProtectorTests
{
    [Test]
    public void Upgrade_ManagesBothDefaultFoldersEvenWhenTheirRolesChange()
    {
        var root = Path.GetDirectoryName(ConfigurationPaths.GetDefaultConfigurationPath())!;
        Assert.That(WindowsFileAclProtector.IsManagedDirectory(root), Is.True);
        Assert.That(WindowsFileAclProtector.IsManagedDirectory(Path.Combine(root, "LOGS")), Is.True);
        Assert.That(WindowsFileAclProtector.IsManagedDirectory(Path.Combine(root, "custom")), Is.False);
    }

    [Test]
    public void LogDirectory_RestrictsWriteAccessToDirectFilesAndKeepsConfigurationReadOnly()
    {
        var folderRules = Rules(WindowsFileAclProtector.CreateDirectorySecurity(isLogDirectory: true));
        var serviceRules = folderRules.Where(rule => rule.IdentityReference.Value == Sid(WellKnownSidType.LocalServiceSid));
        var rights = serviceRules.Aggregate((FileSystemRights)0, (mask, rule) => mask | rule.FileSystemRights);
        Assert.That(rights.HasFlag(FileSystemRights.CreateFiles), Is.True);
        Assert.That(rights & (FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.CreateDirectories), Is.EqualTo((FileSystemRights)0));
        Assert.That(serviceRules.Where(rule => rule.FileSystemRights.HasFlag(FileSystemRights.CreateFiles))
            .All(rule => rule.InheritanceFlags == InheritanceFlags.None), Is.True);

        var creator = RuleFor(folderRules, WellKnownSidType.CreatorOwnerSid);
        Assert.That(creator.FileSystemRights.HasFlag(FileSystemRights.Modify), Is.True);
        Assert.That(creator.InheritanceFlags, Is.EqualTo(InheritanceFlags.ObjectInherit));
        Assert.That(creator.PropagationFlags, Is.EqualTo(PropagationFlags.InheritOnly | PropagationFlags.NoPropagateInherit));

        var file = WindowsFileAclProtector.CreateFileSecurity();
        Assert.That(file.AreAccessRulesProtected, Is.True);
        Assert.That(RuleFor(Rules(file), WellKnownSidType.LocalServiceSid).FileSystemRights &
            (FileSystemRights.WriteData | FileSystemRights.Delete), Is.EqualTo((FileSystemRights)0));
    }

    [Test]
    public void DirectoryAcl_IsProtectedAndGrantsOnlyRequiredPrincipals()
    {
        var security = WindowsFileAclProtector.CreateDirectorySecurity(isLogDirectory: false);
        var rules = Rules(security);

        Assert.Multiple(() =>
        {
            Assert.That(security.AreAccessRulesProtected, Is.True);
            Assert.That(rules.Select(rule => rule.IdentityReference.Value), Is.EquivalentTo(new[]
            {
                Sid(WellKnownSidType.BuiltinAdministratorsSid),
                Sid(WellKnownSidType.LocalSystemSid),
                Sid(WellKnownSidType.LocalServiceSid)
            }));
            Assert.That(RuleFor(rules, WellKnownSidType.BuiltinAdministratorsSid)
                .FileSystemRights.HasFlag(FileSystemRights.FullControl), Is.True);
            Assert.That(RuleFor(rules, WellKnownSidType.LocalSystemSid)
                .FileSystemRights.HasFlag(FileSystemRights.FullControl), Is.True);
            Assert.That(RuleFor(rules, WellKnownSidType.LocalServiceSid)
                .FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute), Is.True);
        });
    }

    [Test]
    public void FileAcl_GrantsLocalServiceReadWithoutWrite()
    {
        var security = WindowsFileAclProtector.CreateFileSecurity();
        var rules = Rules(security);
        var localService = RuleFor(rules, WellKnownSidType.LocalServiceSid);

        Assert.Multiple(() =>
        {
            Assert.That(security.AreAccessRulesProtected, Is.True);
            Assert.That(localService.FileSystemRights.HasFlag(FileSystemRights.Read), Is.True);
            Assert.That(localService.FileSystemRights.HasFlag(FileSystemRights.Write), Is.False);
            Assert.That(localService.AccessControlType, Is.EqualTo(AccessControlType.Allow));
        });
    }

    private static IReadOnlyCollection<FileSystemAccessRule> Rules(FileSystemSecurity security) =>
        security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

    private static FileSystemAccessRule RuleFor(
        IEnumerable<FileSystemAccessRule> rules,
        WellKnownSidType type) =>
        rules.Single(rule => rule.IdentityReference.Value == Sid(type));

    private static string Sid(WellKnownSidType type) =>
        new SecurityIdentifier(type, null).Value;
}
