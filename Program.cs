using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DbMigrator.Models;
using DbMigrator.Models.Domain;
using DbMigrator.Models.State;
using DbMigrator.Services;
using DbMigrator.Services.Common;
using DbMigrator.Core.Interfaces;
using DbMigrator.Models.Config;
using DotNetEnv;
using Serilog;

namespace DbMigrator;

class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            Env.Load(options: LoadOptions.TraversePath());
            var host = CreateHostBuilder(args).Build();

            using var scope = host.Services.CreateScope();
            var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
            var config = scope.ServiceProvider.GetRequiredService<MigrationConfig>();
            var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

            // Create appropriate migrator based on direction
            var migrator = MigrationFactory.CreateMigrator(config, loggerFactory);

            var options = ParseArguments(args);

            if (args.Length == 0)
            {
                var selectedOption = ShowInteractiveMenu();
                if (selectedOption == null) return 0;

                ApplySelectedOption(options, selectedOption);
            }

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
            else if (options.Migrate)
            {
                // Fresh migration - automatically reset state before starting
                ResetMigrationState(config.Migration.StateFile);
                logger.LogInformation("Starting fresh migration - state has been reset");
            }

            if (options.GenerateConstraintScript)
            {
                GenerateFkRecreateScript(config);
                return 0;
            }

            var directionDescription = MigrationFactory.GetDirectionDescription(config.Migration.Direction);
            logger.LogInformation("Starting database migration: {Direction}", directionDescription);

            var cancellationTokenSource = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancellationTokenSource.Cancel();
                logger.LogWarning("Migration cancelled by user");
            };

            var statusLogger = scope.ServiceProvider.GetRequiredService<StatusLogger>();

            var success = await migrator.MigrateAsync(cancellationTokenSource.Token);

            statusLogger.Dispose();
            return success ? 0 : 1;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Fatal error occurred during migration");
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
            .UseSerilog((_, _, configuration) =>
            {
                configuration
                    .MinimumLevel.Debug()
                    .WriteTo.File("logs/migration-.txt",
                        rollingInterval: RollingInterval.Day,
                        restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Debug,
                        outputTemplate:
                        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                    .WriteTo.Console(restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Information,
                        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
            })
            .ConfigureServices((context, services) =>
            {
                var migrationConfig = context.Configuration.Get<MigrationConfig>() ?? new MigrationConfig();
                services.AddSingleton(migrationConfig);
                services.AddSingleton<StatusLogger>();
            });

    static string? ShowInteractiveMenu()
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("=== Database Migration Tool ===");
            Console.WriteLine("    Supports MariaDB ⇄ SQL Server");
            Console.WriteLine("Please select an option:");
            Console.WriteLine();
            Console.WriteLine("1. Start Migration     - Begin fresh database migration (auto-resets state)");
            Console.WriteLine("2. Resume Migration    - Continue from previous interrupted migration");
            Console.WriteLine("3. Show Status         - Display current migration status");
            Console.WriteLine("4. Reset State         - Reset migration state and delete all generated files");
            Console.WriteLine("5. Recreate Constraints - Generate SQL script for constraint recreation");
            Console.WriteLine("6. Help                - Show detailed help information");
            Console.WriteLine("7. Exit                - Exit the program");
            Console.WriteLine();
            Console.Write("Enter your choice (1-7): ");

            var input = Console.ReadLine();
            Console.WriteLine();

            switch (input)
            {
                case "1":
                    return "migrate";
                case "2":
                    return "resume";
                case "3":
                    return "status";
                case "4":
                    return "reset";
                case "5":
                    return "recreate-constraints";
                case "6":
                    return "help";
                case "7":
                case "":
                case null:
                    return null;
                default:
                    Console.WriteLine("Invalid choice. Please select a number between 1-7.");
                    Console.WriteLine();
                    break;
            }
        }
    }

    static void ApplySelectedOption(CommandLineOptions options, string selectedOption)
    {
        switch (selectedOption)
        {
            case "migrate":
                options.Migrate = true;
                break;
            case "status":
                options.ShowStatus = true;
                break;
            case "reset":
                options.Reset = true;
                break;
            case "resume":
                options.Resume = true;
                break;
            case "recreate-constraints":
                options.GenerateConstraintScript = true;
                break;
            case "help":
                options.ShowHelp = true;
                break;
        }
    }

    static CommandLineOptions ParseArguments(string[] args)
    {
        var options = new CommandLineOptions();

        foreach (var t in args)
        {
            switch (t.ToLower())
            {
                case "--help":
                case "-h":
                    options.ShowHelp = true;
                    break;
                case "--migrate": 
                case "-m": 
                    options.Migrate = true;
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
                case "--recreate-constraints":
                case "-rc":
                    options.GenerateConstraintScript = true;
                    break;
            }
        }

        return options;
    }

    static void ShowHelp()
    {
        Console.WriteLine("Database Migration Tool (.NET Core)");
        Console.WriteLine("Supports bidirectional migration: MariaDB ⇄ SQL Server");
        Console.WriteLine();
        Console.WriteLine("Usage: DbMigrator [options]");
        Console.WriteLine();
        Console.WriteLine("Note: Run without arguments for interactive menu");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --migrate, -m                 Start fresh migration (auto-resets state)");
        Console.WriteLine("  --help, -h                    Show this help message");
        Console.WriteLine("  --status, -s                  Show migration status");
        Console.WriteLine("  --reset                       Reset migration state and delete all generated files");
        Console.WriteLine("  --resume, -r                  Resume from previous migration");
        Console.WriteLine("  --recreate-constraints, -rc   Generate SQL script to recreate ALL constraints FK from backup files");
        Console.WriteLine();
        Console.WriteLine("Configuration:");
        Console.WriteLine("  Edit appsettings.json to configure database connections and migration settings");
        Console.WriteLine("  Set Migration.Direction to 'MariaDbToSqlServer' or 'SqlServerToMariaDb'");
        Console.WriteLine();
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
            var currentTables = state.CurrentTables?.Count > 0 ? string.Join(", ", state.CurrentTables) : "None";
            Console.WriteLine($"Current Tables: {currentTables}");
            Console.WriteLine();
            Console.WriteLine($"✓ Completed: {state.CompletedTables.Count} tables");
            Console.WriteLine($"✗ Failed: {state.FailedTables.Count} tables");
            Console.WriteLine($"⊘ Skipped: {state.SkippedTables.Count} tables");
            Console.WriteLine($"📊 Total rows migrated: {state.TotalRowsMigrated:N0}");

            if (state.FailedTables.Count == 0) return;
            Console.WriteLine();
            Console.WriteLine("Failed tables:");
            foreach (var failed in state.FailedTables)
            {
                Console.WriteLine($"  - {failed.Schema}.{failed.TableName}: {failed.ErrorMessage}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error reading migration state: {ex.Message}");
        }
    }

    static void ResetMigrationState(string stateFile)
    {
        var deletedFiles = new List<string>();

        // Delete migration state file
        if (File.Exists(stateFile))
        {
            File.Delete(stateFile);
            deletedFiles.Add(stateFile);
        }

        // Delete foreign keys backup JSON files (both directions)
        var directory = Path.GetDirectoryName(stateFile) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(stateFile);
        var fkBackupFiles = new[]
        {
            Path.Combine(directory, $"{fileNameWithoutExt}_sqlserver_foreign_keys.json"),
            Path.Combine(directory, $"{fileNameWithoutExt}_mariadb_foreign_keys.json")
        };

        foreach (var fkBackupFile in fkBackupFiles)
        {
            if (File.Exists(fkBackupFile))
            {
                File.Delete(fkBackupFile);
                deletedFiles.Add(fkBackupFile);
            }
        }

        // Delete generated SQL script files
        var sqlFiles = new[]
        {
            Path.Combine(directory, $"{fileNameWithoutExt}_sqlserver_foreign_keys.sql"),
            Path.Combine(directory, $"{fileNameWithoutExt}_mariadb_foreign_keys.sql"),
            Path.Combine(directory, $"{fileNameWithoutExt}_all_constraints.sql")
        };

        foreach (var sqlFile in sqlFiles)
        {
            if (!File.Exists(sqlFile)) continue;
            File.Delete(sqlFile);
            deletedFiles.Add(sqlFile);
        }

        if (deletedFiles.Count > 0)
        {
            Console.WriteLine($"Deleted {deletedFiles.Count} generated files:");
            foreach (var file in deletedFiles)
            {
                Console.WriteLine($"  - {file}");
            }
        }
        else
        {
            Console.WriteLine("No generated files found to delete.");
        }
    }
    
    private static void GenerateFkRecreateScript(MigrationConfig config)
    {
        var direction = config.Migration.Direction;
        var stateFile = config.Migration.StateFile;
        var fkBackupFile = GetFkBackupFileName(stateFile, direction);

        if (!File.Exists(fkBackupFile))
        {
            Console.WriteLine($"No foreign key backup file found at: {fkBackupFile}");
            Console.WriteLine($"Run a {GetDirectionName(direction)} migration first to generate the FK backup file.");
            return;
        }

        try
        {
            var json = File.ReadAllText(fkBackupFile);
            var foreignKeys = System.Text.Json.JsonSerializer.Deserialize<List<ForeignKeyInfo>>(json);

            if (foreignKeys == null || foreignKeys.Count == 0)
            {
                Console.WriteLine("No foreign key definitions found in backup file.");
                return;
            }

            var scriptFile = Path.ChangeExtension(fkBackupFile, ".sql");
            using var writer = new StreamWriter(scriptFile);

            var dbType = direction == MigrationDirection.MariaDbToSqlServer ? "SQL Server" : "MariaDB";
            var useGo = direction == MigrationDirection.MariaDbToSqlServer;

            writer.WriteLine($"-- {dbType} Foreign Key Recreation Script");
            writer.WriteLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"-- Source: {fkBackupFile}");
            writer.WriteLine($"-- Total FK Constraints: {foreignKeys.Count}");
            writer.WriteLine();

            if (useGo)
            {
                writer.WriteLine("BEGIN TRANSACTION;");
                writer.WriteLine();
            }

            foreach (var fk in foreignKeys)
            {
                writer.WriteLine(
                    $"-- Recreating FK: {fk.ConstraintName} on {fk.ReferencingSchema}.{fk.ReferencingTable}");
                writer.WriteLine(fk.CreateStatement + ";");

                if (useGo)
                {
                    writer.WriteLine("GO");
                }

                writer.WriteLine();
            }

            if (useGo)
            {
                writer.WriteLine("COMMIT TRANSACTION;");
                writer.WriteLine();
            }

            writer.WriteLine($"-- Script completed. {foreignKeys.Count} foreign key constraints defined.");

            Console.WriteLine($"Foreign key recreation script generated: {scriptFile}");
            Console.WriteLine($"Found {foreignKeys.Count} foreign key constraints to recreate.");
            Console.WriteLine();
            Console.WriteLine("To apply these foreign keys manually:");

            if (useGo)
            {
                Console.WriteLine($"  sqlcmd -S <server> -d <database> -i \"{scriptFile}\"");
            }
            else
            {
                Console.WriteLine($"  mysql -h <host> -u <user> -p <database> < \"{scriptFile}\"");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error generating FK script: {ex.Message}");
        }
    }

    private static string GetDirectionName(MigrationDirection direction)
    {
        return direction switch
        {
            MigrationDirection.MariaDbToSqlServer => "MariaDB → SQL Server",
            MigrationDirection.SqlServerToMariaDb => "SQL Server → MariaDB",
            _ => "Unknown"
        };
    }

    private static string GetFkBackupFileName(string stateFile, MigrationDirection direction)
    {
        var directory = Path.GetDirectoryName(stateFile) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(stateFile);

        var suffix = direction == MigrationDirection.MariaDbToSqlServer
            ? "_sqlserver_foreign_keys.json"
            : "_mariadb_foreign_keys.json";

        return Path.Combine(directory, $"{fileNameWithoutExt}{suffix}");
    }
    
}

class CommandLineOptions
{
    public bool Migrate { get; set; } = true;
    public bool ShowHelp { get; set; }
    public bool ShowStatus { get; set; }
    public bool Reset { get; set; }
    public bool Resume { get; set; }
    public bool GenerateConstraintScript { get; set; }
}

