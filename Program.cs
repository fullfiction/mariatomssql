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

            // If no arguments provided, show interactive menu
            if (args.Length == 0)
            {
                var selectedOption = ShowInteractiveMenu();
                if (selectedOption == null) return 0; // User chose to exit

                // Apply the selected option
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

            if (options.GenerateConstraintScript)
            {
                GenerateConstraintRecreateScript(config.Migration.StateFile);
                return 0;
            }

            logger.LogInformation("Starting MariaDB to SQL Server migration");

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
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                    .WriteTo.Console(restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Information,
                        outputTemplate: "{Timestamp:HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
            })
            .ConfigureServices((context, services) =>
            {
                var migrationConfig = context.Configuration.Get<MigrationConfig>() ?? new MigrationConfig();
                services.AddSingleton(migrationConfig);
                services.AddScoped<DatabaseMigrator>();
                services.AddSingleton<StatusLogger>();
            });

    static string? ShowInteractiveMenu()
    {
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("=== MariaDB to SQL Server Migration Tool ===");
            Console.WriteLine();
            Console.WriteLine("Please select an option:");
            Console.WriteLine();
            Console.WriteLine("1. Start Migration     - Begin fresh database migration");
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
                    return null; // Exit
                default:
                    Console.WriteLine("Invalid choice. Please select a number between 1-7.");
                    Console.WriteLine();
                    // Continue the loop to ask again
                    break;
            }
        }
    }

    static void ApplySelectedOption(CommandLineOptions options, string selectedOption)
    {
        switch (selectedOption)
        {
            case "migrate":
                // Default behavior - continue with migration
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
                    options.GenerateConstraintScript = true;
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
        Console.WriteLine("Note: Run without arguments for interactive menu");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --help, -h       Show this help message");
        Console.WriteLine("  --status, -s     Show migration status");
        Console.WriteLine("  --reset          Reset migration state and delete all generated files (start fresh)");
        Console.WriteLine("  --resume, -r     Resume from previous migration");
        Console.WriteLine("  --recreate-constraints Generate SQL script to recreate ALL constraints (FK + Check) from backup files");
        Console.WriteLine();
        Console.WriteLine("Configuration:");
        Console.WriteLine("  Edit appsettings.json to configure database connections and migration settings");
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

        // Delete foreign keys backup JSON file
        var fkBackupFile = GetFkBackupFileName(stateFile);
        if (File.Exists(fkBackupFile))
        {
            File.Delete(fkBackupFile);
            deletedFiles.Add(fkBackupFile);
        }

        // Delete check constraints backup JSON file
        var checkBackupFile = GetCheckBackupFileName(stateFile);
        if (File.Exists(checkBackupFile))
        {
            File.Delete(checkBackupFile);
            deletedFiles.Add(checkBackupFile);
        }

        // Delete generated SQL script files
        var directory = Path.GetDirectoryName(stateFile) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(stateFile);

        var sqlFiles = new[]
        {
            Path.ChangeExtension(fkBackupFile, ".sql"),
            Path.ChangeExtension(checkBackupFile, ".sql"),
            Path.Combine(directory, $"{fileNameWithoutExt}_all_constraints.sql")
        };

        foreach (var sqlFile in sqlFiles)
        {
            if (File.Exists(sqlFile))
            {
                File.Delete(sqlFile);
                deletedFiles.Add(sqlFile);
            }
        }

        // Report what was deleted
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

    // DEPRECATED: Use GenerateConstraintRecreateScript instead
    private static void GenerateFkRecreateScript(string stateFile)
    {
        var fkBackupFile = GetFkBackupFileName(stateFile);

        if (!File.Exists(fkBackupFile))
        {
            Console.WriteLine($"No foreign key backup file found at: {fkBackupFile}");
            Console.WriteLine("Run a migration first to generate the FK backup file.");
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

            writer.WriteLine("-- Foreign Key Recreation Script");
            writer.WriteLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"-- Source: {fkBackupFile}");
            writer.WriteLine($"-- Total FK Constraints: {foreignKeys.Count}");
            writer.WriteLine();
            writer.WriteLine("BEGIN TRANSACTION;");
            writer.WriteLine();

            foreach (var fk in foreignKeys)
            {
                writer.WriteLine($"-- Recreating FK: {fk.ConstraintName} on {fk.ReferencingSchema}.{fk.ReferencingTable}");
                writer.WriteLine(fk.CreateStatement);
                writer.WriteLine("GO");
                writer.WriteLine();
            }

            writer.WriteLine("COMMIT TRANSACTION;");
            writer.WriteLine();
            writer.WriteLine($"-- Script completed. {foreignKeys.Count} foreign key constraints defined.");

            Console.WriteLine($"Foreign key recreation script generated: {scriptFile}");
            Console.WriteLine($"Found {foreignKeys.Count} foreign key constraints to recreate.");
            Console.WriteLine();
            Console.WriteLine("To apply these foreign keys manually:");
            Console.WriteLine($"  sqlcmd -S <server> -d <database> -i \"{scriptFile}\"");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error generating FK script: {ex.Message}");
        }
    }

    private static string GetFkBackupFileName(string stateFile)
    {
        var directory = Path.GetDirectoryName(stateFile) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(stateFile);
        return Path.Combine(directory, $"{fileNameWithoutExt}_foreign_keys.json");
    }

    // DEPRECATED: Use GenerateConstraintRecreateScript instead
    private static void GenerateCheckRecreateScript(string stateFile)
    {
        var checkBackupFile = GetCheckBackupFileName(stateFile);

        if (!File.Exists(checkBackupFile))
        {
            Console.WriteLine($"No check constraint backup file found at: {checkBackupFile}");
            Console.WriteLine("Run a migration first to generate the check constraint backup file.");
            return;
        }

        try
        {
            var json = File.ReadAllText(checkBackupFile);
            var checkConstraints = System.Text.Json.JsonSerializer.Deserialize<List<CheckConstraintInfo>>(json);

            if (checkConstraints == null || checkConstraints.Count == 0)
            {
                Console.WriteLine("No check constraint definitions found in backup file.");
                return;
            }

            var scriptFile = Path.ChangeExtension(checkBackupFile, ".sql");
            using var writer = new StreamWriter(scriptFile);

            writer.WriteLine("-- Check Constraint Recreation Script");
            writer.WriteLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"-- Source: {checkBackupFile}");
            writer.WriteLine($"-- Total Check Constraints: {checkConstraints.Count}");
            writer.WriteLine();
            writer.WriteLine("BEGIN TRANSACTION;");
            writer.WriteLine();

            foreach (var check in checkConstraints)
            {
                writer.WriteLine($"-- Recreating Check Constraint: {check.ConstraintName} on {check.SchemaName}.{check.TableName}");
                writer.WriteLine(check.CreateStatement);
                writer.WriteLine("GO");
                writer.WriteLine();
            }

            writer.WriteLine("COMMIT TRANSACTION;");
            writer.WriteLine();
            writer.WriteLine($"-- Script completed. {checkConstraints.Count} check constraints defined.");

            Console.WriteLine($"Check constraint recreation script generated: {scriptFile}");
            Console.WriteLine($"Found {checkConstraints.Count} check constraints to recreate.");
            Console.WriteLine();
            Console.WriteLine("To apply these check constraints manually:");
            Console.WriteLine($"  sqlcmd -S <server> -d <database> -i \"{scriptFile}\"");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error generating check constraint script: {ex.Message}");
        }
    }

    private static string GetCheckBackupFileName(string stateFile)
    {
        var directory = Path.GetDirectoryName(stateFile) ?? ".";
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(stateFile);
        return Path.Combine(directory, $"{fileNameWithoutExt}_check_constraints.json");
    }

    private static void GenerateConstraintRecreateScript(string stateFile)
    {
        var fkBackupFile = GetFkBackupFileName(stateFile);
        var checkBackupFile = GetCheckBackupFileName(stateFile);

        var hasFks = File.Exists(fkBackupFile);
        var hasChecks = File.Exists(checkBackupFile);

        if (!hasFks && !hasChecks)
        {
            Console.WriteLine("No constraint backup files found.");
            Console.WriteLine($"Expected FK file: {fkBackupFile}");
            Console.WriteLine($"Expected Check file: {checkBackupFile}");
            Console.WriteLine("Run a migration first to generate the constraint backup files.");
            return;
        }

        try
        {
            List<ForeignKeyInfo>? foreignKeys = null;
            List<CheckConstraintInfo>? checkConstraints = null;

            // Load FK constraints if backup exists
            if (hasFks)
            {
                var fkJson = File.ReadAllText(fkBackupFile);
                foreignKeys = System.Text.Json.JsonSerializer.Deserialize<List<ForeignKeyInfo>>(fkJson);
            }

            // Load Check constraints if backup exists
            if (hasChecks)
            {
                var checkJson = File.ReadAllText(checkBackupFile);
                checkConstraints = System.Text.Json.JsonSerializer.Deserialize<List<CheckConstraintInfo>>(checkJson);
            }

            var totalConstraints = (foreignKeys?.Count ?? 0) + (checkConstraints?.Count ?? 0);

            if (totalConstraints == 0)
            {
                Console.WriteLine("No constraint definitions found in backup files.");
                return;
            }

            var directory = Path.GetDirectoryName(stateFile) ?? ".";
            var fileNameWithoutExt = Path.GetFileNameWithoutExtension(stateFile);
            var scriptFile = Path.Combine(directory, $"{fileNameWithoutExt}_all_constraints.sql");

            using var writer = new StreamWriter(scriptFile);

            writer.WriteLine("-- ALL Constraints Recreation Script");
            writer.WriteLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"-- FK Source: {(hasFks ? fkBackupFile : "None")}");
            writer.WriteLine($"-- Check Source: {(hasChecks ? checkBackupFile : "None")}");
            writer.WriteLine($"-- Total Constraints: {totalConstraints} ({foreignKeys?.Count ?? 0} FK + {checkConstraints?.Count ?? 0} Check)");
            writer.WriteLine();
            writer.WriteLine("BEGIN TRANSACTION;");
            writer.WriteLine();

            // Write Foreign Key constraints first
            if (foreignKeys?.Count > 0)
            {
                writer.WriteLine("-- =====================================");
                writer.WriteLine($"-- FOREIGN KEY CONSTRAINTS ({foreignKeys.Count})");
                writer.WriteLine("-- =====================================");
                writer.WriteLine();

                foreach (var fk in foreignKeys)
                {
                    writer.WriteLine($"-- FK: {fk.ConstraintName} on {fk.ReferencingSchema}.{fk.ReferencingTable}");
                    writer.WriteLine(fk.CreateStatement);
                    writer.WriteLine("GO");
                    writer.WriteLine();
                }
            }

            // Write Check constraints second
            if (checkConstraints?.Count > 0)
            {
                writer.WriteLine("-- =====================================");
                writer.WriteLine($"-- CHECK CONSTRAINTS ({checkConstraints.Count})");
                writer.WriteLine("-- =====================================");
                writer.WriteLine();

                foreach (var check in checkConstraints)
                {
                    writer.WriteLine($"-- Check: {check.ConstraintName} on {check.SchemaName}.{check.TableName}");
                    writer.WriteLine(check.CreateStatement);
                    writer.WriteLine("GO");
                    writer.WriteLine();
                }
            }

            writer.WriteLine("COMMIT TRANSACTION;");
            writer.WriteLine();
            writer.WriteLine($"-- Script completed. {totalConstraints} constraints defined ({foreignKeys?.Count ?? 0} FK + {checkConstraints?.Count ?? 0} Check).");

            Console.WriteLine($"All constraints recreation script generated: {scriptFile}");
            Console.WriteLine($"Found {totalConstraints} total constraints ({foreignKeys?.Count ?? 0} FK + {checkConstraints?.Count ?? 0} Check).");
            Console.WriteLine();
            Console.WriteLine("To apply all constraints manually:");
            Console.WriteLine($"  sqlcmd -S <server> -d <database> -i \"{scriptFile}\"");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error generating constraint script: {ex.Message}");
        }
    }
}

class CommandLineOptions
{
    public bool ShowHelp { get; set; }
    public bool ShowStatus { get; set; }
    public bool Reset { get; set; }
    public bool Resume { get; set; }
    public bool GenerateConstraintScript { get; set; }
}

