// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.
// This file is a part of Logibooks Alta adapter

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace Logibooks.Alta.Tests;

[TestFixture]
[NonParallelizable]
public sealed class HostConstructionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void BuildHost_UsesCommandLineLocationsAndNoEventLog(bool windowsService)
    {
        if (windowsService && !OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows service lifetime requires Windows.");
        }

        var root = Directory.CreateTempSubdirectory("alta paths ").FullName;
        var config = Path.Combine(root, "selected file.json");
        var logs = Path.Combine(root, "selected logs");
        var configVariable = Configuration.ConfigurationPaths.ConfigurationPathEnvironmentVariable;
        var originalConfig = Environment.GetEnvironmentVariable(configVariable);
        var originalLogs = Environment.GetEnvironmentVariable("Logging__File__Directory");
        try
        {
            Environment.SetEnvironmentVariable(configVariable, Path.Combine(root, "other.json"));
            Environment.SetEnvironmentVariable("Logging__File__Directory", "ignored");
            File.WriteAllText(config, """
                { "Marker": "selected", "Logging": { "File": { "Enabled": true, "Directory": "other" } } }
                """);
            using (var host = ProgramEntry.BuildHost([$"--config={config}", "--log-dir", logs], windowsService))
            {
                Assert.That(host.Services.GetRequiredService<IConfiguration>()["Marker"], Is.EqualTo("selected"));
                var providers = host.Services.GetServices<ILoggerProvider>().Select(p => p.GetType().Name).ToArray();
                Assert.That(providers, Has.None.Contains("EventLogLoggerProvider"));
                Assert.That(providers.Contains("ConsoleLoggerProvider"), Is.EqualTo(!windowsService));
                if (OperatingSystem.IsWindows() && windowsService)
                {
                    var lifetime = (WindowsServiceLifetime)host.Services.GetRequiredService<IHostLifetime>();
                    Assert.That(lifetime.AutoLog, Is.False);
                    Assert.That(lifetime.ServiceName, Is.EqualTo(ServiceConstants.ServiceName));
                }
                host.Services.GetRequiredService<ILogger<HostConstructionTests>>().LogInformation("custom log test");
            }
            Assert.That(File.ReadAllText(Directory.GetFiles(logs, "alta-*.log").Single()), Does.Contain("custom log test"));
            Assert.That(Directory.Exists(Path.Combine(root, "ignored")), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable(configVariable, originalConfig);
            Environment.SetEnvironmentVariable("Logging__File__Directory", originalLogs);
            Directory.Delete(root, recursive: true);
        }
    }

    [TestCase("Missing path for --config.", "--config")]
    [TestCase("Missing path for --log-dir.", "--log-dir=")]
    [TestCase("Missing path for --config.", "--config", "--log-dir", "logs")]
    [TestCase("Invalid path for --log-dir.", "--log-dir", "invalid\0path")]
    public async Task RunAsync_RejectsMissingOrInvalidPathValues(string expected, params string[] args)
    {
        var originalError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Console.SetError(error);
            Assert.That(await ProgramEntry.RunAsync(args), Is.EqualTo(1));
            Assert.That(error.ToString().Trim(), Is.EqualTo(expected));
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Test]
    public void BuildHost_InForeground_UsesConsoleAndRollingFile()
    {
        var configurationDirectory = Path.Combine(
            Path.GetTempPath(),
            $"logibooks-alta-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configurationDirectory);
        var configurationPath = Path.Combine(configurationDirectory, "appsettings.json");
        File.WriteAllText(configurationPath, """
            {
              "Logging": { "File": { "Enabled": true } },
              "Service": { "Enabled": false, "MonitoringCron": "0 0 8-20/2 * * ?" },
              "Databases": { "MaxConcurrentProbes": 4, "Targets": [] },
              "Core": { "Enabled": true, "RequestTimeoutSeconds": 30, "JwtRefreshSkewMinutes": 5 }
            }
            """);
        var originalPath = Environment.GetEnvironmentVariable(
            Configuration.ConfigurationPaths.ConfigurationPathEnvironmentVariable);

        try
        {
            Environment.SetEnvironmentVariable(
                Configuration.ConfigurationPaths.ConfigurationPathEnvironmentVariable,
                configurationPath);
            using var host = ProgramEntry.BuildHost([]);
            var providers = host.Services.GetServices<ILoggerProvider>()
                .Select(provider => provider.GetType().FullName ?? provider.GetType().Name)
                .ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(providers, Has.Some.Contains("ConsoleLoggerProvider"));
                Assert.That(providers, Has.Some.Contains("SerilogLoggerProvider"));
                Assert.That(providers, Has.None.Contains("EventLogLoggerProvider"));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                Configuration.ConfigurationPaths.ConfigurationPathEnvironmentVariable,
                originalPath);
            Directory.Delete(configurationDirectory, recursive: true);
        }
    }

    [TestCase(null, "[")]
    [TestCase(ConsoleFormatterNames.Simple, "[")]
    [TestCase(ConsoleFormatterNames.Systemd, "<6>[")]
    [TestCase(ConsoleFormatterNames.Json, null)]
    public void BuildHost_WritesCultureAwareConsoleAndRollingFileTimestamps(
        string? formatterName, string? textTimestampPrefix)
    {
        var configurationDirectory = Path.Combine(
            Path.GetTempPath(),
            $"logibooks-alta-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configurationDirectory);
        var configurationPath = Path.Combine(configurationDirectory, "appsettings.json");
        File.WriteAllText(configurationPath, """
            {
              "Logging": { "File": { "Enabled": true, "Directory": "logs" } },
              "Service": { "Enabled": false, "MonitoringCron": "0 0 8-20/2 * * ?" },
              "Databases": { "MaxConcurrentProbes": 4, "Targets": [] },
              "Core": { "Enabled": true, "RequestTimeoutSeconds": 30, "JwtRefreshSkewMinutes": 5 }
            }
            """);
        var configurationVariable = Configuration.ConfigurationPaths.ConfigurationPathEnvironmentVariable;
        var originalPath = Environment.GetEnvironmentVariable(configurationVariable);
        var originalCulture = CultureInfo.CurrentCulture;
        var originalConsoleOutput = Console.Out;
        var culture = CultureInfo.GetCultureInfo("en-GB");
        var args = formatterName is null ? Array.Empty<string>() : [$"--Logging:Console:FormatterName={formatterName}"];
        using var consoleOutput = new StringWriter(culture);
        const string logMessage = "timestamp format test";

        try
        {
            Environment.SetEnvironmentVariable(configurationVariable, configurationPath);
            CultureInfo.CurrentCulture = culture;
            Console.SetOut(consoleOutput);
            using (var host = ProgramEntry.BuildHost(args))
            {
                var loggerFactory = host.Services.GetRequiredService<ILoggerFactory>();
                loggerFactory.CreateLogger<HostConstructionTests>().LogInformation(logMessage);
            }

            var consoleEntry = consoleOutput.ToString();
            Assert.That(consoleEntry, Does.Contain(logMessage));
            string? consoleTimestamp;
            if (textTimestampPrefix is null)
            {
                using var jsonEntry = JsonDocument.Parse(consoleEntry);
                Assert.That(jsonEntry.RootElement.TryGetProperty("Timestamp", out var timestamp), Is.True);
                consoleTimestamp = timestamp.GetString();
            }
            else
            {
                Assert.That(consoleEntry, Does.StartWith(textTimestampPrefix));
                var timestampEnd = consoleEntry.IndexOf("] ", StringComparison.Ordinal);
                Assert.That(timestampEnd, Is.GreaterThan(textTimestampPrefix.Length));
                consoleTimestamp = consoleEntry[textTimestampPrefix.Length..timestampEnd];
            }
            Assert.That(DateTime.TryParseExact(consoleTimestamp, "G", culture, DateTimeStyles.None, out _), Is.True);

            var logFile = Directory.GetFiles(Path.Combine(configurationDirectory, "logs"), "alta-*.log")
                .Single();
            var logEntry = File.ReadAllText(logFile);
            var levelIndex = logEntry.IndexOf(" [INF]", StringComparison.Ordinal);
            Assert.That(levelIndex, Is.GreaterThan(0));
            Assert.That(
                DateTime.TryParseExact(logEntry[..levelIndex], "G", culture, DateTimeStyles.None, out _),
                Is.True);
            Assert.That(logEntry, Does.Contain(logMessage));
        }
        finally
        {
            Console.SetOut(originalConsoleOutput);
            CultureInfo.CurrentCulture = originalCulture;
            Environment.SetEnvironmentVariable(configurationVariable, originalPath);
            Directory.Delete(configurationDirectory, recursive: true);
        }
    }

    [Test]
    public void BuildHost_EnvironmentOverridesExternalJsonConfiguration()
    {
        var configurationDirectory = Path.Combine(
            Path.GetTempPath(),
            $"logibooks-alta-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configurationDirectory);
        var configurationPath = Path.Combine(configurationDirectory, "appsettings.json");
        File.WriteAllText(configurationPath, """
            {
              "Service": { "Enabled": true, "MonitoringCron": "0 0 8-20/2 * * ?" },
              "Databases": {
                "MaxConcurrentProbes": 4,
                "Targets": [
                  { "Name": "reestr_1_1", "Enabled": true, "ConnectionString": "" }
                ]
              },
              "Core": { "Enabled": false, "RequestTimeoutSeconds": 30, "JwtRefreshSkewMinutes": 5 }
            }
            """);
        var configurationVariable = Configuration.ConfigurationPaths.ConfigurationPathEnvironmentVariable;
        const string connectionVariable = "Databases__Targets__0__ConnectionString";
        var originalPath = Environment.GetEnvironmentVariable(configurationVariable);
        var originalConnection = Environment.GetEnvironmentVariable(connectionVariable);
        const string expectedConnection =
            "Server=tcp:127.0.0.1,1433;Database=reestr_1_1;Password=test-secret;Encrypt=True;TrustServerCertificate=True";

        try
        {
            Environment.SetEnvironmentVariable(configurationVariable, configurationPath);
            Environment.SetEnvironmentVariable(connectionVariable, expectedConnection);
            using var host = ProgramEntry.BuildHost([]);
            var configuration = host.Services
                .GetRequiredService<Configuration.IRuntimeConfigurationProvider>()
                .GetValidated();

            Assert.That(configuration.Databases.Single().ConnectionString, Is.EqualTo(expectedConnection));
        }
        finally
        {
            Environment.SetEnvironmentVariable(configurationVariable, originalPath);
            Environment.SetEnvironmentVariable(connectionVariable, originalConnection);
            Directory.Delete(configurationDirectory, recursive: true);
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    public async Task InstallerCommand_ReturnsClearFailureOnNonWindows()
    {
        var exitCode = await ProgramEntry.RunAsync(["/Install"]);

        Assert.That(exitCode, Is.EqualTo(1));
    }
}

[TestFixture]
public sealed class DevelopmentArtifactTests
{
    [Test]
    public void ComposeStack_RestoresTheCompactBaselineBeforeStartingConsumers()
    {
        var root = FindRepositoryRoot();
        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.yml"));

        Assert.Multiple(() =>
        {
            Assert.That(compose, Does.Contain("mcr.microsoft.com/mssql/server:2025-CU7-ubuntu-24.04"));
            Assert.That(compose, Does.Contain("127.0.0.1:${MSSQL_PORT:-1433}:1433"));
            Assert.That(compose, Does.Contain("127.0.0.1:${ADMINER_PORT:-8083}:8080"));
            Assert.That(compose, Does.Contain("- sql-dev-state:/var/opt/mssql"));
            Assert.That(compose, Does.Contain("target: /baseline/reestr_1.bak"));
            Assert.That(compose, Does.Contain("target: /baseline/reestr_1.bak.manifest.json"));
            Assert.That(compose, Does.Contain("read_only: true"));
            Assert.That(compose, Does.Contain("create_host_path: false"));
            Assert.That(compose, Does.Contain("PATH: /opt/mssql-tools18/bin:"));
            Assert.That(compose, Does.Match(@"sqlcmd -S localhost -U sa -d master\s"));
            Assert.That(compose, Does.Contain("condition: service_healthy"));
            Assert.That(compose, Does.Contain("condition: service_completed_successfully"));
            Assert.That(compose, Does.Contain("image: adminer:5.5.0-standalone"));
            Assert.That(compose, Does.Not.Contain("external: true"));
        });
    }

    [Test]
    public void ConfigurationTemplate_UsesDatabaseTargets()
    {
        var production = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "Logibooks.Alta.Service", "appsettings.template.json"));
        Assert.That(production, Does.Contain("\"Databases\""));
        Assert.That(production, Does.Not.Contain("ConnectionStrings"));
    }

    [Test]
    public void VisualStudioComposeProject_ConfiguresFullStackAndSqlOnlyProfiles()
    {
        var root = FindRepositoryRoot();
        var composeProject = XDocument.Load(Path.Combine(root, "docker-compose.dcproj"));
        var solution = File.ReadAllText(Path.Combine(root, "Logibooks.Alta.sln"));
        var serviceDirectory = Path.Combine(root, "Logibooks.Alta.Service");
        var serviceProject = XDocument.Load(Path.Combine(serviceDirectory, "Logibooks.Alta.Service.csproj"));
        using var composeLaunch = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "launchSettings.json")));
        using var serviceLaunch = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            serviceDirectory, "Properties", "launchSettings.json")));
        var profiles = composeLaunch.RootElement.GetProperty("profiles");
        var windowsProfile = serviceLaunch.RootElement.GetProperty("profiles")
            .GetProperty("Alta (Windows development)");

        Assert.Multiple(() =>
        {
            Assert.That(composeProject.Root!.Attribute("Sdk")?.Value, Is.EqualTo("Microsoft.Docker.Sdk"));
            Assert.That(composeProject.Descendants("DockerTargetOS").Single().Value, Is.EqualTo("Linux"));
            Assert.That(composeProject.Descendants("DependencyAwareStart").Single().Value, Is.EqualTo("True"));
            Assert.That(composeProject.Descendants("DockerComposeEnvFilePath").Single().Value, Is.EqualTo(".env"));
            Assert.That(composeProject.Descendants("None").Select(element => (string?)element.Attribute("Include")),
                Does.Contain("docker-compose.override.yml"));
            Assert.That(solution, Does.Contain("docker-compose.dcproj"));
            Assert.That(serviceProject.Descendants("DockerComposeProjectPath").Single().Value,
                Is.EqualTo(@"..\docker-compose.dcproj"));

            var integration = profiles.GetProperty("Logibooks (debug Alta)");
            Assert.That(integration.GetProperty("commandName").GetString(), Is.EqualTo("DockerCompose"));
            Assert.That(integration.GetProperty("composeLaunchServiceName").GetString(), Is.EqualTo("ui"));
            var integrationActions = integration.GetProperty("serviceActions").EnumerateObject()
                .ToDictionary(action => action.Name, action => action.Value.GetString());
            Assert.That(integrationActions.Keys,
                Is.EquivalentTo(new[] { "db", "mssql", "mssql-init", "adminer", "core", "ui", "alta" }));
            Assert.That(integrationActions["alta"], Is.EqualTo("StartDebugging"));
            Assert.That(integrationActions.Where(action => action.Key != "alta").Select(action => action.Value),
                Is.All.EqualTo("StartWithoutDebugging"));

            foreach (var name in new[] { "Docker Compose", "Docker Compose (Adminer)" })
            {
                var profile = profiles.GetProperty(name);
                Assert.That(profile.GetProperty("commandName").GetString(), Is.EqualTo("DockerCompose"));
                var actions = profile.GetProperty("serviceActions").EnumerateObject().ToArray();
                Assert.That(actions.Select(action => action.Name), Is.EquivalentTo(new[] { "mssql", "mssql-init", "adminer" }));
                Assert.That(actions.Select(action => action.Value.GetString()), Is.All.EqualTo("StartWithoutDebugging"));
            }
            Assert.That(windowsProfile.GetProperty("commandName").GetString(), Is.EqualTo("Project"));
            Assert.That(windowsProfile.GetProperty("environmentVariables").GetProperty("DOTNET_ENVIRONMENT").GetString(),
                Is.EqualTo(Environments.Development));
        });
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docker-compose.yml")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
