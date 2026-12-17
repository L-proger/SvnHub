using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.Web.Support;

internal static class RepositoryExternalUrls
{
    internal static (string RepoName, string Path)? ResolveExternalTarget(
        string currentRepoName,
        IReadOnlyList<Repository> repositories,
        string url)
    {
        var value = url.Trim().Replace('\\', '/');
        if (value.Length == 0)
        {
            return null;
        }

        if (value.StartsWith("^/", StringComparison.Ordinal))
        {
            var relative = value[2..];
            return ResolveRepositoryPath(currentRepoName, repositories, relative);
        }

        if (value.StartsWith("../", StringComparison.Ordinal) ||
            value.StartsWith("./", StringComparison.Ordinal))
        {
            return ResolveRepositoryPath(currentRepoName, repositories, value);
        }

        if (value.StartsWith("/", StringComparison.Ordinal))
        {
            return ResolveRepositoryPath(null, repositories, value.TrimStart('/'));
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return ResolveRepositoryPath(null, repositories, Uri.UnescapeDataString(uri.AbsolutePath.Trim('/')));
        }

        return null;
    }

    internal static (string RepoName, string Path)? TryResolveInternalExternalTarget(
        string currentRepoName,
        IReadOnlyList<Repository> repositories,
        IReadOnlyList<string> svnBaseUrls,
        SvnExternalDefinition external)
    {
        if (string.IsNullOrWhiteSpace(external.Url))
        {
            return null;
        }

        var value = external.Url.Trim().Replace('\\', '/');
        if (value.Length == 0)
        {
            return null;
        }

        if (value.StartsWith("^/", StringComparison.Ordinal) ||
            value.StartsWith("../", StringComparison.Ordinal) ||
            value.StartsWith("./", StringComparison.Ordinal))
        {
            return ResolveExternalTarget(currentRepoName, repositories, value);
        }

        if (value.StartsWith("/", StringComparison.Ordinal))
        {
            return ResolveExternalTarget(currentRepoName, repositories, value);
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var externalUri))
        {
            return null;
        }

        foreach (var svnBaseUrl in svnBaseUrls)
        {
            if (!Uri.TryCreate(svnBaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
            {
                continue;
            }

            if (!string.Equals(externalUri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(externalUri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var basePath = baseUri.AbsolutePath.TrimEnd('/');
            var externalPath = externalUri.AbsolutePath;
            if (!externalPath.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relativePath = Uri.UnescapeDataString(externalPath[(basePath.Length + 1)..]);
            var target = ResolveRepositoryPath(null, repositories, relativePath);
            if (target is not null)
            {
                return target;
            }
        }

        return null;
    }

    private static (string RepoName, string Path)? ResolveRepositoryPath(
        string? currentRepoName,
        IReadOnlyList<Repository> repositories,
        string relativePath)
    {
        var segments = new List<string>();
        if (!string.IsNullOrWhiteSpace(currentRepoName))
        {
            segments.Add(currentRepoName);
        }

        foreach (var rawSegment in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawSegment == ".")
            {
                continue;
            }

            if (rawSegment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            segments.Add(rawSegment);
        }

        for (var i = 0; i < segments.Count; i++)
        {
            var repo = repositories.FirstOrDefault(r =>
                string.Equals(r.Name, segments[i], StringComparison.OrdinalIgnoreCase));
            if (repo is null)
            {
                continue;
            }

            var pathSegments = segments.Skip(i + 1).ToArray();
            var targetPath = pathSegments.Length == 0 ? "/" : "/" + string.Join("/", pathSegments);
            return (repo.Name, RepositoryPath.Normalize(targetPath));
        }

        return null;
    }

    internal static long? TryParseRevision(string? value) =>
        long.TryParse(value, out var revision) && revision > 0 ? revision : null;

    internal static string? BuildExternalHref(
        string? svnBaseUrl,
        string currentRepoName,
        string currentPath,
        string? externalUrl)
    {
        if (string.IsNullOrWhiteSpace(externalUrl))
        {
            return null;
        }

        var value = externalUrl.Trim().Replace('\\', '/');
        if (Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            return value;
        }

        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return value;
        }

        var normalizedBase = string.IsNullOrWhiteSpace(svnBaseUrl)
            ? null
            : svnBaseUrl.Trim().TrimEnd('/');

        if (value.StartsWith("^/", StringComparison.Ordinal))
        {
            return normalizedBase is null ? value : normalizedBase + "/" + value[2..].TrimStart('/');
        }

        if (value.StartsWith("/", StringComparison.Ordinal))
        {
            if (normalizedBase is not null && Uri.TryCreate(normalizedBase, UriKind.Absolute, out var baseUri))
            {
                return $"{baseUri.Scheme}://{baseUri.Authority}{value}";
            }

            return value;
        }

        if (value.StartsWith("../", StringComparison.Ordinal) ||
            value.StartsWith("./", StringComparison.Ordinal))
        {
            var currentUrl = SvnCheckoutUrl.Build(normalizedBase, currentRepoName, currentPath);
            if (!string.IsNullOrWhiteSpace(currentUrl) &&
                Uri.TryCreate(currentUrl.TrimEnd('/') + "/", UriKind.Absolute, out var currentUri) &&
                Uri.TryCreate(currentUri, value, out var resolvedUri))
            {
                return resolvedUri.ToString();
            }
        }

        return value;
    }
}
