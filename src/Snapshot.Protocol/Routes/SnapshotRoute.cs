using System.Text;
using Snapshot.Protocol.Paths;

namespace Snapshot.Protocol.Routes;

public sealed record SnapshotRoute
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private SnapshotRoute(string path, string? source)
    {
        Path = path;
        Source = source;
        OutputPath = SnapshotArchivePath.FromRoute(path);
    }

    /// <summary>The decoded logical path. Use UrlPath when constructing a URL.</summary>
    public string Path { get; }

    /// <summary>A URL path encoded once per segment, preserving literal %, # and ? characters.</summary>
    public string UrlPath => string.Join('/', Path.Split('/').Select(Uri.EscapeDataString));

    public string? Source { get; }

    public SnapshotArchivePath OutputPath { get; }

    public bool ContainsUppercase => Path.Any(char.IsUpper);

    public static SnapshotRoute Parse(string value, string? source = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        if (value.Any(char.IsControl))
        {
            throw new SnapshotRouteException("Control characters are not allowed in routes.");
        }

        var path = value;
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var absolute) || string.IsNullOrEmpty(absolute.Host))
            {
                throw new SnapshotRouteException("The absolute route URL is invalid.");
            }
            // Validate the original path: System.Uri normalizes dot segments and can
            // interpret slash-prefixed relative inputs as file URIs on some platforms.
            var authorityStart = value.IndexOf("://", StringComparison.Ordinal) + 3;
            var pathStart = value.IndexOfAny(['/', '?', '#'], authorityStart);
            path = pathStart < 0 ? "/" : value[pathStart..];
        }
        else if (!value.StartsWith('/') && Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            throw new SnapshotRouteException("Absolute routes must use HTTP or HTTPS.");
        }

        var fragmentIndex = path.IndexOf('#', StringComparison.Ordinal);
        if (fragmentIndex >= 0)
        {
            path = path[..fragmentIndex];
        }
        if (path.Contains('?', StringComparison.Ordinal))
        {
            throw new SnapshotRouteException("Query-string routes are not supported because multiple URLs can map to the same output file.");
        }
        if (path.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
        {
            throw new SnapshotRouteException("Encoded path separators are not allowed in routes.");
        }

        return FromPath(DecodePath(path.Length == 0 ? "/" : path), source);
    }

    /// <summary>Constructs a route from an already-decoded logical path, without interpreting %, ? or #.</summary>
    public static SnapshotRoute FromPath(string path, string? source = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Any(char.IsControl) || path.Contains('\\'))
        {
            throw new SnapshotRouteException("Control characters and backslashes are not allowed in routes.");
        }
        try
        {
            _ = StrictUtf8.GetByteCount(path);
        }
        catch (EncoderFallbackException)
        {
            throw new SnapshotRouteException("Route paths must contain valid Unicode.");
        }

        if (!path.StartsWith('/'))
        {
            path = '/' + path;
        }
        while (path.Contains("//", StringComparison.Ordinal))
        {
            path = path.Replace("//", "/", StringComparison.Ordinal);
        }
        if (path.Length > 1)
        {
            path = path.TrimEnd('/');
        }
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
            {
                throw new SnapshotRouteException("Route traversal segments are not allowed.");
            }
        }
        return new SnapshotRoute(path, source);
    }

    private static string DecodePath(string path)
    {
        var decoded = new StringBuilder(path.Length);
        for (var index = 0; index < path.Length;)
        {
            if (path[index] != '%')
            {
                decoded.Append(path[index++]);
                continue;
            }
            var bytes = new List<byte>();
            while (index < path.Length && path[index] == '%')
            {
                if (index + 2 >= path.Length || !Uri.IsHexDigit(path[index + 1]) || !Uri.IsHexDigit(path[index + 2]))
                {
                    throw new SnapshotRouteException("Route URLs must use valid percent escapes; encode a literal percent sign as %25.");
                }
                bytes.Add((byte)((Hex(path[index + 1]) << 4) | Hex(path[index + 2])));
                index += 3;
            }
            try
            {
                decoded.Append(StrictUtf8.GetString(bytes.ToArray()));
            }
            catch (DecoderFallbackException)
            {
                throw new SnapshotRouteException("Percent-encoded route segments must contain valid UTF-8.");
            }
        }
        return decoded.ToString();
    }

    private static int Hex(char value) => value <= '9' ? value - '0' : char.ToLowerInvariant(value) - 'a' + 10;
}

public sealed class SnapshotRouteException : Exception
{
    public SnapshotRouteException(string message) : base(message)
    {
    }
}
