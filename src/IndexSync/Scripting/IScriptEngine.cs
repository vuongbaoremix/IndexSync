namespace IndexSync.Scripting;

public interface IScriptEngine
{
    /// <summary>
    /// Load and compile a script file. Call once at startup.
    /// </summary>
    Task CompileAsync(string name, string scriptFilePath, CancellationToken ct = default);

    /// <summary>
    /// Execute a compiled script against a document row.
    /// Returns a list of transformed documents (supports 1-to-many).
    /// Returns empty list to skip the row.
    /// </summary>
    Task<IReadOnlyList<Dictionary<string, object?>>> ExecuteAsync(
        string name, Dictionary<string, object?> doc, CancellationToken ct = default);

    /// <summary>
    /// Check if a script with the given name is loaded.
    /// </summary>
    bool HasScript(string name);
}
