using System.Text;

namespace SvnHub.App.Support;

public sealed class SvnRepositoryUrls(IEnumerable<string> baseUrls, string repository)
{
    internal IReadOnlyList<string> Roots { get; } = baseUrls.Select(url => SvnCheckoutUrl.Build(url, repository, "/"))
        .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var root) ? root.AbsoluteUri : null)
        .OfType<string>().ToArray();

    public bool Contains(string? url) => PathOf(url) != null;

    // A job belongs to the repository only when every checkout belongs to it.
    public string[] MatchPaths(IEnumerable<string?> urls)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in urls)
        {
            if (PathOf(url) is not { } path) return [];
            paths.Add(path == "/" ? path : path.TrimEnd('/'));
        }
        return paths.ToArray();
    }

    private string? PathOf(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || url.Contains('\\') ||
            uri.AbsolutePath.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.Contains("%5c", StringComparison.OrdinalIgnoreCase)) return null;

        // Uri normalizes the host, default port and dot segments. SVN paths are case-sensitive.
        foreach (var root in Roots)
        {
            if (uri.AbsoluteUri == root) return "/";
            if (uri.AbsoluteUri.StartsWith(root + "/", StringComparison.Ordinal))
                return Uri.UnescapeDataString(uri.AbsoluteUri[root.Length..]);
        }
        return null;
    }
}

public static class SvnCheckoutUrl
{
    public static string? Build(string? svnBaseUrl, string repoName, string svnPath)
    {
        if (string.IsNullOrWhiteSpace(svnBaseUrl))
        {
            return null;
        }

        var baseUrl = svnBaseUrl.Trim().TrimEnd('/');

        var normalizedPath = NormalizeSvnPath(svnPath);

        var sb = new StringBuilder(baseUrl.Length + repoName.Length + normalizedPath.Length + 8);
        sb.Append(baseUrl);
        sb.Append('/');
        sb.Append(Uri.EscapeDataString(repoName));

        if (normalizedPath != "/")
        {
            var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                sb.Append('/');
                sb.Append(Uri.EscapeDataString(part));
            }
        }

        return sb.ToString();
    }

    private static string NormalizeSvnPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return "/";
        }

        var p = path.Trim();
        if (!p.StartsWith('/'))
        {
            p = "/" + p;
        }

        while (p.Contains("//", StringComparison.Ordinal))
        {
            p = p.Replace("//", "/", StringComparison.Ordinal);
        }

        if (p.Length > 1 && p.EndsWith('/'))
        {
            p = p.TrimEnd('/');
        }

        return p;
    }
}
