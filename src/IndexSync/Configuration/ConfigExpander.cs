using System.Text.RegularExpressions;

namespace IndexSync.Configuration;

/// <summary>
/// Expands environment variable references in configuration strings.
/// Supports <c>${VAR}</c> and <c>${VAR:-default_value}</c> syntax.
/// </summary>
public static partial class ConfigExpander
{
    // Matches ${VAR} or ${VAR:-default_value}
    [GeneratedRegex(@"\$\{([^}:]+?)(?::-([^}]*))?\}", RegexOptions.Compiled)]
    private static partial Regex EnvVarPattern();

    /// <summary>
    /// Replace all <c>${VAR}</c> and <c>${VAR:-default}</c> placeholders in the input
    /// with their corresponding environment variable values.
    /// </summary>
    /// <param name="input">Raw YAML content.</param>
    /// <param name="logger">Optional logger for warnings when variables are not found.</param>
    /// <returns>Content with environment variables expanded.</returns>
    public static string ExpandEnvironmentVariables(string input, Action<string>? logger = null)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        return EnvVarPattern().Replace(input, match =>
        {
            var varName = match.Groups[1].Value;
            var hasDefault = match.Groups[2].Success;
            var defaultValue = hasDefault ? match.Groups[2].Value : null;

            var envValue = Environment.GetEnvironmentVariable(varName);

            if (envValue != null)
                return envValue;

            if (hasDefault)
                return defaultValue!;

            // Variable not found and no default — keep original placeholder and warn
            logger?.Invoke($"Environment variable '{varName}' is not set and no default value provided. Keeping placeholder: {match.Value}");
            return match.Value;
        });
    }
}
