using System.Text;

namespace FormaBackup.ApiClient;

/// <summary>Validates an APS OSS storage href and escapes each endpoint parameter exactly once.</summary>
internal readonly record struct StorageAddress(string BucketKey, string ObjectKey)
{
    public static StorageAddress Parse(string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("developer.api.autodesk.com", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) || (!uri.IsDefaultPort && uri.Port != 443) ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw InvalidAddress();

        // Inspect the original path, not Uri.AbsolutePath, so URI dot-segment
        // normalization cannot silently change the referenced object.
        var authorityEnd = href.IndexOf('/', href.IndexOf("://", StringComparison.Ordinal) + 3);
        if (authorityEnd < 0) throw InvalidAddress();
        var originalPath = href[authorityEnd..].Split('?', 2)[0];
        const string prefix = "/oss/v2/buckets/";
        if (!originalPath.StartsWith(prefix, StringComparison.Ordinal)) throw InvalidAddress();
        var objectMarker = originalPath.IndexOf("/objects/", prefix.Length, StringComparison.Ordinal);
        if (objectMarker < 0) throw InvalidAddress();
        var bucketPath = originalPath[prefix.Length..objectMarker];
        var objectPath = originalPath[(objectMarker + "/objects/".Length)..];
        if (bucketPath.Contains('/') || string.IsNullOrEmpty(bucketPath) || string.IsNullOrEmpty(objectPath) ||
            objectPath.Split('/').Any(segment => Uri.UnescapeDataString(segment) is "." or ".."))
            throw InvalidAddress();

        // Invalid percent escapes must not be guessed or double-decoded. A literal
        // percent in an object key is represented by %25 in a storage href.
        ValidateEscapes(bucketPath);
        ValidateEscapes(objectPath);
        var bucket = Uri.UnescapeDataString(bucketPath);
        var key = Uri.UnescapeDataString(objectPath);
        if (bucket is "." or ".." || bucket.Any(character => char.IsControl(character) || character is '/' or '\\') ||
            key.Any(char.IsControl) || key is "." or "..")
            throw InvalidAddress();
        return new StorageAddress(bucket, key);
    }

    public string SignedDownloadEndpoint =>
        $"https://developer.api.autodesk.com/oss/v2/buckets/{Uri.EscapeDataString(BucketKey)}/objects/{Uri.EscapeDataString(ObjectKey)}/signeds3download?minutesExpiration=30";

    private static void ValidateEscapes(string value)
    {
        var strictUtf8 = new UTF8Encoding(false, true);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%') continue;
            var bytes = new List<byte>();
            while (index < value.Length && value[index] == '%')
            {
                if (index + 2 >= value.Length || !Uri.IsHexDigit(value[index + 1]) || !Uri.IsHexDigit(value[index + 2]))
                    throw InvalidAddress();
                bytes.Add(Convert.ToByte(value.Substring(index + 1, 2), 16));
                index += 3;
            }
            try { strictUtf8.GetString(bytes.ToArray()); }
            catch (DecoderFallbackException) { throw InvalidAddress(); }
            index--;
        }
    }

    private static InvalidDataException InvalidAddress() => new(
        "The Autodesk storage href must identify an HTTPS APS /oss/v2/buckets/{bucket}/objects/{object} resource without credentials, traversal, or a fragment.");
}
