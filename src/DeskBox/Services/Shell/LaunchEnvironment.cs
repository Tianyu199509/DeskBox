using System.Collections.Frozen;
using System.Diagnostics;
using System.Text;

namespace DeskBox.Services;

/// <summary>One immutable generation, shared by all launchers. Values are already expanded by Windows.</summary>
internal sealed class LaunchEnvironment
{
    internal FrozenDictionary<string, string> Variables { get; }
    internal long Version { get; }
    private readonly Lazy<string> _unicodeBlock;
    internal string UnicodeBlock => _unicodeBlock.Value;

    internal LaunchEnvironment(IReadOnlyDictionary<string, string> variables, long version)
    {
        Variables = variables.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        Version = version;
        _unicodeBlock = new(BuildUnicodeBlock);
    }

    internal void Apply(ProcessStartInfo start)
    {
        if (start.UseShellExecute)
            throw new InvalidOperationException("Shell launches require an isolated Shell host.");

        var destination = start.Environment;
        destination.Clear();
        foreach (var pair in Variables)
            destination.Add(pair.Key, pair.Value);
    }

    private string BuildUnicodeBlock()
    {
        var block = new StringBuilder();
        foreach (var pair in Variables.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        return block.Append('\0').ToString();
    }

    internal bool Matches(IReadOnlyDictionary<string, string> other) =>
        Variables.Count == other.Count &&
        other.All(pair => Variables.TryGetValue(pair.Key, out var value) && value == pair.Value);

    internal static LaunchEnvironment InheritedFallback()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && key.Length > 0 && key[0] != '=' &&
                !key.StartsWith("DESKBOX_", StringComparison.OrdinalIgnoreCase) &&
                entry.Value is string value)
                values[key] = value;
        }

        // Only used if userenv is unavailable and there has never been a valid snapshot.
        // A successful native read always respects explicitly configured user variables.
        foreach (string key in new[] { "ELECTRON_RUN_AS_NODE", "__COMPAT_LAYER", "VIRTUAL_ENV",
            "VIRTUAL_ENV_PROMPT", "CONDA_PREFIX", "CONDA_DEFAULT_ENV", "CONDA_PROMPT_MODIFIER",
            "CONDA_SHLVL", "PYTHONHOME", "PYTHONPATH", "PYTHONSTARTUP", "NODE_OPTIONS" })
            values.Remove(key);

        return new LaunchEnvironment(values, 0);
    }
}
