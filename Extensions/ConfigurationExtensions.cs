using Microsoft.Extensions.Configuration;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;

namespace DbMigrator.Extensions;

public static class ConfigurationExtensions
{
    public static IConfiguration ExpandEnvironmentVariables(this IConfiguration configuration)
    {
        var expandedConfig = new ConfigurationBuilder();
        
        foreach (var provider in ((IConfigurationRoot)configuration).Providers)
        {
            expandedConfig.Add(new ExpandableConfigurationSource(provider));
        }

        return expandedConfig.Build();
    }
}

internal class ExpandableConfigurationSource : IConfigurationSource
{
    private readonly IConfigurationProvider _innerProvider;

    public ExpandableConfigurationSource(IConfigurationProvider innerProvider)
    {
        _innerProvider = innerProvider;
    }

    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        return new ExpandableConfigurationProvider(_innerProvider);
    }
}

internal class ExpandableConfigurationProvider : IConfigurationProvider
{
    private readonly IConfigurationProvider _innerProvider;
    private readonly Dictionary<string, string?> _data;
    private static readonly Regex EnvVarRegex = new(@"\$\{([^}]+)\}", RegexOptions.Compiled);

    public ExpandableConfigurationProvider(IConfigurationProvider innerProvider)
    {
        _innerProvider = innerProvider;
        _data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Load();
    }

    public bool TryGet(string key, out string? value)
    {
        return _data.TryGetValue(key, out value);
    }

    public void Set(string key, string? value)
    {
        _data[key] = value;
    }

    public IChangeToken GetReloadToken()
    {
        return _innerProvider.GetReloadToken();
    }

    public void Load()
    {
        _innerProvider.Load();
        _data.Clear();

        // Get all data from inner provider and expand environment variables
        if (_innerProvider is IEnumerable<KeyValuePair<string, string?>> enumerable)
        {
            foreach (var kvp in enumerable)
            {
                _data[kvp.Key] = ExpandEnvironmentVariables(kvp.Value);
            }
        }
    }

    public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
    {
        return _data.Keys
            .Where(key =>
            {
                if (parentPath == null)
                    return !key.Contains(':');

                return key.StartsWith(parentPath + ":", StringComparison.OrdinalIgnoreCase) &&
                       key.IndexOf(':', parentPath.Length + 1) == -1;
            })
            .Select(key => parentPath == null ? key : key.Substring(parentPath.Length + 1))
            .Concat(earlierKeys)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string? ExpandEnvironmentVariables(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        return EnvVarRegex.Replace(value, match =>
        {
            var envVarName = match.Groups[1].Value;
            var envVarValue = Environment.GetEnvironmentVariable(envVarName);

            if (envVarValue == null)
            {
                throw new InvalidOperationException(
                    $"Environment variable '{envVarName}' is required but not set. " +
                    $"Please set the environment variable or update your configuration.");
            }

            return envVarValue;
        });
    }
}