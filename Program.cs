using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DbMigrator.Models;
using DbMigrator.Services;
using Serilog;

namespace DbMigrator;

class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            var host = CreateHostBuilder(args).Build();

            using var scope = host.Services.CreateScope();
            var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
            var config = scope.ServiceProvider.GetRequiredService<MigrationConfig>();
            var migrator = scope.ServiceProvider.GetRequiredService<DatabaseMigrator>();

            var options = ParseArguments(args);

            if (options.ShowHelp)
            {
                ShowHelp();
                return 0;
            }

            if (options.ShowStatus)
            {
                ShowStatus(config.Migration.StateFile);
                return 0;
            }

            if (options.Reset)
            {
                ResetMigrationState(config.Migration.StateFile);
                logger.LogInformation("Migration state has been reset");
                return 0;
            }

            if (options.Resume)
            {
                config.Migration.ResumeMode = true;
                logger.LogInformation("Resume mode enabled");
            }

            logger.LogInformation("Starting MariaDB to SQL Server migration");

            var cancellationTokenSource = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancellationTokenSource.Cancel();
                logger.LogWarning("Migration cancelled by user");
            };

            // Start status logger for periodic console updates
            var statusLogger = scope.ServiceProvider.GetRequiredService<StatusLogger>();

            var success = await migrator.MigrateAsync(cancellationTokenSource.Token);

            statusLogger.Dispose();
            return success ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Fatal error: {ex.Message}");
            Console.WriteLine($"Details: {ex}");
            return 1;
        }
    }

    static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((context, config) =>
            {
                config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
                config.AddEnvironmentVariables();
                config.AddCommandLine(args);
            })
            .UseSerilog((context, services, configuration) =>
            {
                var migrationConfig = context.Configuration.Get<MigrationConfig>() ?? new MigrationConfig();

                configuration
                    .MinimumLevel.Debug()
                    .WriteTo.File("logs/migration-.txt",
                        rollingInterval: RollingInterval.Day,
                        restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Debug,
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                    .WriteTo.Console(restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Information,
                        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
            })
            .ConfigureServices((context, services) =>
            {
                // Bind configuration
                var migrationConfig = context.Configuration.Get<MigrationConfig>() ?? new MigrationConfig();
                services.AddSingleton(migrationConfig);

                // Register services
                services.AddScoped<DatabaseMigrator>();
                services.AddSingleton<StatusLogger>();
            });

    static CommandLineOptions ParseArguments(string[] args)
    {
        var options = new CommandLineOptions();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLower())
            {
                case "--help":
                case "-h":
                    options.ShowHelp = true;
                    break;
                case "--status":
                case "-s":
                    options.ShowStatus = true;
                    break;
                case "--reset":
                    options.Reset = true;
                    break;
                case "--resume":
                case "-r":
                    options.Resume = true;
                    break;
            }
        }

        return options;
    }

    static void ShowHelp()
    {
        Console.WriteLine("MariaDB to SQL Server Migration Tool (.NET Core)");
        Console.WriteLine();
        Console.WriteLine("Usage: DbMigrator [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --help, -h     Show this help message");
        Console.WriteLine("  --status, -s   Show migration status");
        Console.WriteLine("  --reset        Reset migration state (start fresh)");
        Console.WriteLine("  --resume, -r   Resume from previous migration");
        Console.WriteLine();
        Console.WriteLine("Configuration:");
        Console.WriteLine("  Edit appsettings.json to configure database connections and migration settings");
        Console.WriteLine();
        Console.WriteLine("Features:");
        Console.WriteLine("  • High-performance parallel migration");
        Console.WriteLine("  • Native SQL Server IDENTITY_INSERT support");
        Console.WriteLine("  • Automatic data type conversion");
        Console.WriteLine("  • Resume capability for large migrations");
        Console.WriteLine("  • Comprehensive logging and progress tracking");
    }

    static void ShowStatus(string stateFile)
    {
        if (!File.Exists(stateFile))
        {
            Console.WriteLine("No migration state found. Run the migrator to start a new migration.");
            return;
        }

        try
        {
            var json = File.ReadAllText(stateFile);
            var state = System.Text.Json.JsonSerializer.Deserialize<MigrationState>(json);

            if (state == null)
            {
                Console.WriteLine("Invalid migration state file.");
                return;
            }

            Console.WriteLine("=== Migration Status ===");
            Console.WriteLine($"Status: {state.Status}");
            Console.WriteLine($"Started: {state.StartedAt:yyyy-MM-dd HH:mm:ss} UTC");
            if (state.CompletedAt.HasValue)
                Console.WriteLine($"Completed: {state.CompletedAt:yyyy-MM-dd HH:mm:ss} UTC");
            Console.WriteLine($"Duration: {state.ElapsedTime}");
            Console.WriteLine($"Current Table: {state.CurrentTable ?? "None"}");
            Console.WriteLine();
            Console.WriteLine($"✓ Completed: {state.CompletedTables.Count} tables");
            Console.WriteLine($"✗ Failed: {state.FailedTables.Count} tables");
            Console.WriteLine($"⊘ Skipped: {state.SkippedTables.Count} tables");
            Console.WriteLine($"📊 Total rows migrated: {state.TotalRowsMigrated:N0}");

            if (state.FailedTables.Any())
            {
                Console.WriteLine();
                Console.WriteLine("Failed tables:");
                foreach (var failed in state.FailedTables)
                {
                    Console.WriteLine($"  - {failed.Schema}.{failed.TableName}: {failed.ErrorMessage}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error reading migration state: {ex.Message}");
        }
    }

    static void ResetMigrationState(string stateFile)
    {
        if (File.Exists(stateFile))
        {
            File.Delete(stateFile);
        }
    }
}

class CommandLineOptions
{
    public bool ShowHelp { get; set; }
    public bool ShowStatus { get; set; }
    public bool Reset { get; set; }
    public bool Resume { get; set; }
}
