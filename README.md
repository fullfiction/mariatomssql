# MariaDB to SQL Server Migration Tool (.NET Core)

## 🚀 Flow

1. 🔍 Discover tables
2. 🔒 Disable all constraints globally (sp_msforeachtable - 1 call)
3. 🔧 Disable all triggers globally (1 call)
4. 📊 Disable non-clustered indexes globally (1 call) ← NEW
5. ⚙️  Set context info globally (1 call)
6. 🚀 Run table migrations efficiently (no global overhead per table)
7. 🔒 Re-enable all constraints globally (sp_msforeachtable - 1 call)
8. 🔧 Re-enable all triggers globally (1 call)
9. 📊 Rebuild non-clustered indexes globally (1 call) ← NEW
10. ✅ Complete migration


## 🚀 Usage

### Build and Run
```bash
# Navigate to project directory
cd /Users/fullfiction/Documents/projects/dbmigrator-netcore/DbMigrator

# Build the project
dotnet build

# Run the migration
dotnet run

# Show help
dotnet run -- --help

# Check migration status
dotnet run -- --status

# Reset migration state (start fresh)
dotnet run -- --reset

# Resume from previous migration
dotnet run -- --resume

# Generate dropped foreign key recreation script
dotnet run -- --fk-recreate

```

### Command Line Options
- `--help, -h` - Show help message
- `--status, -s` - Show current migration status
- `--reset` - Reset migration state (start fresh)
- `--resume, -r` - Resume from previous migration
- `--fk-recreate` - Create file with fks recreate script
