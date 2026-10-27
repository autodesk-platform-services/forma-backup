using System.Collections;
using System.Text;
using System.Text.RegularExpressions;

namespace FormaBackup.Backup;

/// <summary>Reads a local dotenv file as data, never as executable shell input.</summary>
public static partial class SettingsLoader
{
    private const int MaximumFileBytes = 1024 * 1024;

    public static IReadOnlyDictionary<string, string?> Load(
        string? path = null,
        IEnumerable<KeyValuePair<string, string?>>? processEnvironment = null)
    {
        path ??= Path.Combine(Directory.GetCurrentDirectory(), ".env.local");
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var values = new Dictionary<string, string?>(comparer);
        if (File.Exists(path))
        {
            try
            {
                if (new FileInfo(path).Length > MaximumFileBytes)
                    throw new ArgumentException("The .env.local settings file exceeds the 1 MiB limit.");
                var text = File.ReadAllText(path, new UTF8Encoding(false, true));
                foreach (var pair in Parse(text)) values[pair.Key] = pair.Value;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                throw new ArgumentException("Could not read the .env.local settings file. Check its permissions and UTF-8 encoding.");
            }
        }

        // Overlay values only in this dictionary. Never mutate the process environment.
        processEnvironment ??= Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Select(entry => new KeyValuePair<string, string?>((string)entry.Key, entry.Value?.ToString()));
        foreach (var pair in processEnvironment)
            if (!string.IsNullOrWhiteSpace(pair.Value)) values[pair.Key] = pair.Value;
        return values;
    }

    public static IReadOnlyDictionary<string, string?> Parse(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaximumFileBytes)
            throw new ArgumentException("The .env.local settings file exceeds the 1 MiB limit.");
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        using var reader = new StringReader(text);
        var lineNumber = 0;
        while (reader.ReadLine() is { } raw)
        {
            lineNumber++;
            var line = raw.Trim();
            if (lineNumber == 1) line = line.TrimStart('\uFEFF').TrimStart();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal) || line.StartsWith("export\t", StringComparison.Ordinal))
                line = line[6..].TrimStart();
            var equals = line.IndexOf('=');
            if (equals < 1) throw InvalidLine(lineNumber);
            var name = line[..equals].Trim();
            if (!KeyPattern().IsMatch(name)) throw InvalidLine(lineNumber);
            var value = line[(equals + 1)..].TrimStart();
            if (value.StartsWith('\'') || value.StartsWith('"'))
            {
                var quote = value[0];
                var output = new StringBuilder();
                var closed = false;
                var offset = 1;
                for (; offset < value.Length; offset++)
                {
                    var character = value[offset];
                    if (character == quote) { closed = true; offset++; break; }
                    if (quote == '"' && character == '\\' && offset + 1 < value.Length)
                    {
                        character = value[++offset];
                        output.Append(character switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '"' => '"', '\\' => '\\', _ => '\\' });
                        if (character is not ('n' or 'r' or 't' or '"' or '\\')) output.Append(character);
                    }
                    else output.Append(character);
                }
                var trailing = value[offset..].TrimStart();
                if (!closed || trailing.Length != 0 && !trailing.StartsWith('#')) throw InvalidLine(lineNumber);
                value = output.ToString();
            }
            else
            {
                var comment = -1;
                for (var offset = 0; offset < value.Length; offset++)
                    if (value[offset] == '#' && (offset == 0 || char.IsWhiteSpace(value[offset - 1]))) { comment = offset; break; }
                value = (comment < 0 ? value : value[..comment]).TrimEnd();
            }
            values[name] = value;
        }
        return values;
    }

    private static ArgumentException InvalidLine(int lineNumber) =>
        new($"Invalid .env.local setting at line {lineNumber}. Use KEY=value with matching quotes; values are never included in errors.");

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
