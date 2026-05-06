using System.Globalization;
using System.Text.RegularExpressions;

namespace IndexSync.Indexing;

/// <summary>
/// Resolves dynamic index name patterns like "messages-{Timestamp:yyyy.MM}" into
/// concrete index names using values from each document.
/// 
/// Supported syntax:
///   {FieldName}           — replaced with field value's ToString()
///   {FieldName:format}    — replaced with formatted value (DateTime, numeric)
///
/// Examples:
///   "messages-{Timestamp:yyyy.MM}"  + doc  →  "messages-2026.05"
///   "logs-{AppId}"                  + doc  →  "logs-42"
///   "data-{Region}-{Year}"          + doc  →  "data-vn-2026"
/// </summary>
public static partial class IndexPatternResolver
{
    // Matches {FieldName} or {FieldName:format}
    [GeneratedRegex(@"\{(\w+)(?::([^}]+))?\}", RegexOptions.Compiled)]
    private static partial Regex PatternRegex();

    /// <summary>
    /// Check whether an index name contains dynamic pattern placeholders.
    /// </summary>
    public static bool HasPattern(string indexName)
        => !string.IsNullOrEmpty(indexName) && PatternRegex().IsMatch(indexName);

    /// <summary>
    /// Resolve all placeholders in the pattern using values from the document.
    /// Returns the concrete index name (lowercased, as required by Elasticsearch).
    /// </summary>
    /// <param name="pattern">Index pattern, e.g. "messages-{Timestamp:yyyy.MM}"</param>
    /// <param name="document">Current document being indexed.</param>
    /// <returns>Resolved index name, e.g. "messages-2026.05"</returns>
    public static string Resolve(string pattern, Dictionary<string, object?> document)
    {
        var resolved = PatternRegex().Replace(pattern, match =>
        {
            var fieldName = match.Groups[1].Value;
            var format = match.Groups[2].Success ? match.Groups[2].Value : null;

            if (!document.TryGetValue(fieldName, out var value) || value == null)
            {
                // Field not found or null — use "unknown" to avoid invalid index names
                return "unknown";
            }

            if (format != null)
            {
                return FormatValue(value, format);
            }

            return value.ToString()?.ToLowerInvariant() ?? "unknown";
        });

        // Elasticsearch index names must be lowercase
        return resolved.ToLowerInvariant();
    }

    /// <summary>
    /// Convert an index pattern into an Elasticsearch index template pattern.
    /// Replaces all {Field} / {Field:format} placeholders with "*".
    /// Example: "messages-{Timestamp:yyyy.MM}" → "messages-*"
    /// </summary>
    public static string ToTemplatePattern(string indexPattern)
    {
        // Replace each placeholder with *
        var result = PatternRegex().Replace(indexPattern, "*");
        // Collapse consecutive wildcards: "data-*-*" is fine, "data-**" → "data-*"
        while (result.Contains("**"))
            result = result.Replace("**", "*");
        return result.ToLowerInvariant();
    }

    /// <summary>
    /// Derive a safe template name from an index pattern.
    /// Example: "messages-{Timestamp:yyyy.MM}" → "messages-template"
    /// </summary>
    public static string ToTemplateName(string indexPattern)
    {
        var templatePattern = ToTemplatePattern(indexPattern);
        return templatePattern.Replace("*", "template").ToLowerInvariant();
    }

    private static string FormatValue(object value, string format)
    {
        // Handle DateTime / DateTimeOffset
        if (value is DateTime dt)
            return dt.ToString(format, CultureInfo.InvariantCulture);

        if (value is DateTimeOffset dto)
            return dto.ToString(format, CultureInfo.InvariantCulture);

        // Handle string that looks like a date (common from MongoDB/SQL results)
        if (value is string strVal)
        {
            if (DateTimeOffset.TryParse(strVal, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var parsed))
                return parsed.ToString(format, CultureInfo.InvariantCulture);

            // Not a date — return as-is
            return strVal.ToLowerInvariant();
        }

        // Handle numeric types with format
        if (value is IFormattable formattable)
            return formattable.ToString(format, CultureInfo.InvariantCulture).ToLowerInvariant();

        return value.ToString()?.ToLowerInvariant() ?? "unknown";
    }
}
