using System.Security.Cryptography;
using System.Text;

namespace FormaBackup.ApiClient;

public static class PathSafety
{
    private const int MaxSegmentLength = 180;
    private static readonly char[] PortableInvalidCharacters = "<>:\"/\\|?*".ToCharArray();
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool IsReservedControlName(string value)
    {
        return value.Equals("BackupManifest.json", StringComparison.OrdinalIgnoreCase) ||
               value.Equals(".forma-backup.lock", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith(".forma-backup-", StringComparison.OrdinalIgnoreCase);
    }

    public static string SanitizeSegment(string? value)
    {
        // Use one portable canonical spelling. APFS/HFS+ treat canonically equivalent
        // Unicode names as the same path even though ordinal string comparison does not.
        var original = (value ?? string.Empty).Normalize(NormalizationForm.FormC);
        var builder = new StringBuilder(original.Length);
        var changed = false;

        foreach (var character in original)
        {
            if (character < 32 || PortableInvalidCharacters.Contains(character) ||
                Path.GetInvalidFileNameChars().Contains(character))
            {
                builder.Append('_');
                changed = true;
            }
            else
            {
                builder.Append(character);
            }
        }

        var sanitized = builder.ToString().TrimEnd(' ', '.');
        changed |= sanitized.Length != builder.Length;

        if (sanitized is "" or "." or "..")
        {
            sanitized = "_unnamed";
            changed = true;
        }

        var baseName = sanitized.Split('.', 2)[0];
        if (WindowsReservedNames.Contains(baseName))
        {
            sanitized = $"_{sanitized}";
            changed = true;
        }

        if (IsReservedControlName(sanitized))
        {
            sanitized = $"_{sanitized}";
            changed = true;
        }

        if (sanitized.Length > MaxSegmentLength)
        {
            sanitized = sanitized[..MaxSegmentLength];
            changed = true;
        }

        if (!changed) return sanitized;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)))[..8]
            .ToLowerInvariant();
        var maximumPrefixLength = MaxSegmentLength - hash.Length - 1;
        if (sanitized.Length > maximumPrefixLength)
            sanitized = sanitized[..maximumPrefixLength];

        return $"{sanitized}~{hash}";
    }

    public static string NormalizeManifestPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("A manifest path is required.", nameof(relativePath));

        var normalized = relativePath
            .Replace('\\', '/')
            .Normalize(NormalizationForm.FormC);
        var segments = normalized.Split('/');
        if (normalized.StartsWith('/') || normalized.EndsWith('/') ||
            segments.Any(segment =>
                segment.Length == 0 ||
                segment is "." or ".." ||
                !string.Equals(SanitizeSegment(segment), segment, StringComparison.Ordinal)))
            throw new ArgumentException(
                "Manifest paths must contain only portable, relative path segments.",
                nameof(relativePath));

        return string.Join('/', segments);
    }

    public static string CreateStableDirectoryName(string? displayName, string stableId)
    {
        if (string.IsNullOrWhiteSpace(stableId))
            throw new ArgumentException("A stable identifier is required.", nameof(stableId));

        var sanitizedName = SanitizeSegment(displayName);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableId)))[..12]
            .ToLowerInvariant();
        var maximumPrefixLength = MaxSegmentLength - hash.Length - 2;
        if (sanitizedName.Length > maximumPrefixLength)
            sanitizedName = sanitizedName[..maximumPrefixLength];

        return $"{sanitizedName}--{hash}";
    }

    public static string GetContainedPath(string rootDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            throw new ArgumentException("A root directory is required.", nameof(rootDirectory));
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("A relative path is required.", nameof(relativePath));

        var rootPath = Path.GetFullPath(rootDirectory);
        var normalizedRelativePath = relativePath
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        if (Path.IsPathRooted(normalizedRelativePath))
            throw new InvalidOperationException("Rooted paths are not allowed inside a backup.");

        var candidatePath = Path.GetFullPath(Path.Combine(rootPath, normalizedRelativePath));
        ValidateWindowsPathLength(candidatePath);
        if (!IsWithinRoot(rootPath, candidatePath))
            throw new InvalidOperationException("The requested path is outside the backup directory.");

        EnsureNoLinkTraversal(rootPath, candidatePath);
        return candidatePath;
    }

    /// <summary>Use a predictable legacy Windows limit instead of depending on host long-path policy.</summary>
    public static void ValidateWindowsPathLength(string fullPath, bool? enforceWindows = null)
    {
        if (!(enforceWindows ?? OperatingSystem.IsWindows())) return;
        // MAX_PATH includes the terminating NUL; .NET strings count UTF-16 units.
        if (fullPath.Length >= 260)
            throw new PathTooLongException(
                "A backup path reaches the Windows MAX_PATH limit (260 characters including the terminator). " +
                "Choose a shorter backup root or shorten the source folder hierarchy; no path will be silently truncated.");
    }

    public static bool IsWithinRoot(string rootDirectory, string candidatePath)
    {
        var rootPath = Path.GetFullPath(rootDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidatePath = Path.GetFullPath(candidatePath);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return fullCandidatePath.Equals(rootPath, comparison) ||
               fullCandidatePath.StartsWith(rootPath + Path.DirectorySeparatorChar, comparison);
    }

    public static StringComparer GetFileSystemPathComparer(string directory)
    {
        var probeName = $".forma-backup-case-probe-{Guid.NewGuid():N}";
        var probePath = GetContainedPath(directory, probeName);
        var alternateCasePath = Path.Combine(directory, probeName.ToUpperInvariant());
        Directory.CreateDirectory(directory);

        try
        {
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            return File.Exists(alternateCasePath)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
        }
        finally
        {
            if (File.Exists(probePath)) File.Delete(probePath);
            if (!string.Equals(probePath, alternateCasePath, StringComparison.Ordinal) &&
                File.Exists(alternateCasePath))
                File.Delete(alternateCasePath);
        }
    }

    public static bool IsLink(string path)
    {
        try
        {
            // LinkTarget uses lstat-style metadata and therefore also detects dangling links.
            if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
                return true;

            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Treat unreadable filesystem metadata as unsafe instead of allowing traversal.
            return true;
        }
    }

    private static void EnsureNoLinkTraversal(string rootPath, string candidatePath)
    {
        if (IsLink(rootPath))
            throw new InvalidOperationException("The backup root cannot be a symbolic link or reparse point.");

        var relativePath = Path.GetRelativePath(rootPath, candidatePath);
        var segments = relativePath.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        var currentPath = rootPath;

        foreach (var segment in segments)
        {
            currentPath = Path.Combine(currentPath, segment);
            if (IsLink(currentPath))
                throw new InvalidOperationException("Symbolic links and reparse points are not allowed in backup paths.");
        }
    }
}
