# MariaDB to SQL Server Migration Tool (.NET Core)

## 🚀 Flow

1. 🔍 Discover tables
2. ⚙️  Set context info globally
3. 🔒 Drop all constraints globally
4. 🔒 Disable all check constraints globally (if enabled)
5. 📊 Disable non-clustered indexes globally (if enabled)
6. 🔧 Disable all triggers globally
7. 🚀 Run table migrations in parallel
8. 🔒 Recreate all constraints globally
9. 🔒 Re-enable all check constraints globally
10. 📊 Rebuild non-clustered indexes globally
11. 🔧 Re-enable all triggers globally
12. ✅ Complete migration


## 🚀 Usage

### Build and Run
```bash
# Navigate to project directory
cd /Users/fullfiction/Documents/projects/dbmigrator-netcore/DbMigrator

# Build the project
dotnet build

# Run interactive menu
dotnet run

# Run fresh migration
dotnet run -- --migrate

# Show help
dotnet run -- --help

# Check migration status
dotnet run -- --status

# Reset migration state (start fresh)
dotnet run -- --reset

# Resume from previous migration
dotnet run -- --resume

# Generate dropped foreign key recreation script
dotnet run -- --recreate-constraints

```

### Command Line Options
- `--help, -h` - Show help message
- `--migrate, -m` - Run fresh migration
- `--status, -s` - Show current migration status
- `--reset` - Reset migration state (start fresh)
- `--resume, -r` - Resume from previous migration
- `--recreate-constraints, -rc` - Create file with fks recreate script
