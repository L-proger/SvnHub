using System.Security.Cryptography;
using SvnHub.App.Storage;
using SvnHub.App.Support;
using SvnHub.App.System;
using SvnHub.Domain;

namespace SvnHub.App.Services;

public sealed record JenkinsConnection(Guid Id, string BaseUrl, string UserName);

public sealed class JenkinsService(IPortalStore store, IJenkinsTokenProtector tokens, IJenkinsClient client)
{
    private const string AccessDenied = "Only owners can manage Jenkins connections.";

    internal static bool IsOwner(PortalState state, Guid actorId) =>
        state.Users.Any(u => u.Id == actorId && u.IsActive && u.Roles.HasFlag(PortalUserRoles.Owner));

    public IReadOnlyList<JenkinsConnection> List(Guid actorId)
    {
        var state = store.Read();
        if (!IsOwner(state, actorId)) return [];
        return state.Settings.JenkinsServers.Select(s => new JenkinsConnection(s.Id, s.BaseUrl, s.UserName)).ToArray();
    }

    public Task<OperationResult<string>> TestAsync(Guid actorId, Guid? id, string url, string userName, string? apiToken,
        CancellationToken cancellationToken)
    {
        var state = store.Read();
        var result = Prepare(state, actorId, id, url, userName, apiToken);
        if (result.Value is not { } server)
            return Task.FromResult(OperationResult<string>.Fail(result.Error!));
        return UseAsync(server, api => api.TestAsync(cancellationToken));
    }

    internal Task<OperationResult<T>> UseAsync<T>(JenkinsServer server, Func<IJenkinsApi, Task<OperationResult<T>>> action)
    {
        try
        {
            var token = tokens.Unprotect(server.Id, server.BaseUrl, server.UserName, server.ProtectedToken);
            return action(client.Connect(new Uri(server.BaseUrl), server.UserName, token));
        }
        catch (CryptographicException)
        {
            return Task.FromResult(OperationResult<T>.Fail("Cannot read the saved token. Enter a new API token and save the connection."));
        }
    }

    public OperationResult<Guid> Save(Guid actorId, Guid? id, string url, string userName, string? apiToken)
    {
        var state = store.Read();
        var result = Prepare(state, actorId, id, url, userName, apiToken);
        if (result.Value is not { } server) return OperationResult<Guid>.Fail(result.Error!);
        var servers = state.Settings.JenkinsServers;
        if (id.HasValue && servers.Any(s => s.Id == id && s.BaseUrl != server.BaseUrl) &&
            state.Repositories.Any(r => r.CiProjects.Any(p => p.ServerId == id)))
            return OperationResult<Guid>.Fail("Unlink the repositories using this Jenkins server before changing its URL.");
        if (servers.Any(s => s.Id != id && s.BaseUrl == server.BaseUrl))
            return OperationResult<Guid>.Fail("This Jenkins server is already configured. Edit the existing connection.");
        Write(state, actorId, server.Id, id == null ? "jenkins.add" : "jenkins.update",
            id == null ? [..servers, server] : servers.Select(s => s.Id == id ? server : s).ToArray());
        return OperationResult<Guid>.Ok(server.Id);
    }

    public OperationResult Remove(Guid actorId, Guid id)
    {
        var state = store.Read();
        if (!IsOwner(state, actorId)) return OperationResult.Fail(AccessDenied);
        var servers = state.Settings.JenkinsServers;
        if (!servers.Any(s => s.Id == id)) return OperationResult.Fail("Connection not found.");
        if (state.Repositories.Any(r => r.CiProjects.Any(p => p.ServerId == id)))
            return OperationResult.Fail("Unlink the repositories using this Jenkins server first.");
        Write(state, actorId, id, "jenkins.remove", servers.Where(s => s.Id != id).ToArray());
        return OperationResult.Ok();
    }

    private OperationResult<JenkinsServer> Prepare(PortalState state, Guid actorId, Guid? id, string url,
        string userName, string? apiToken)
    {
        if (!IsOwner(state, actorId)) return OperationResult<JenkinsServer>.Fail(AccessDenied);
        url = url.Trim();
        userName = userName.Trim();
        if (url.Length > 2048 || url.Any(char.IsControl) || url.Contains('\\') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return OperationResult<JenkinsServer>.Fail("Enter a Jenkins base URL with http or https, without credentials, a query or a fragment.");
        if (userName.Length is 0 or > 256 || userName.Contains(':') || userName.Any(char.IsControl))
            return OperationResult<JenkinsServer>.Fail("Enter a valid Jenkins username without a colon.");

        var baseUrl = uri.AbsoluteUri.TrimEnd('/') + "/";
        var saved = state.Settings.JenkinsServers.FirstOrDefault(s => s.Id == id);
        if (id != null && saved == null) return OperationResult<JenkinsServer>.Fail("Connection not found.");
        if (string.IsNullOrWhiteSpace(apiToken))
        {
            if (saved == null) return OperationResult<JenkinsServer>.Fail("Enter a Jenkins API token.");
            if (saved.BaseUrl != baseUrl || saved.UserName != userName)
                return OperationResult<JenkinsServer>.Fail("Enter a new API token when changing the URL or username.");
            return OperationResult<JenkinsServer>.Ok(saved);
        }

        apiToken = apiToken.Trim();
        if (apiToken.Length > 4096 || apiToken.Any(char.IsControl))
            return OperationResult<JenkinsServer>.Fail("Enter a valid API token.");
        var serverId = id ?? Guid.NewGuid();
        return OperationResult<JenkinsServer>.Ok(new(serverId, baseUrl, userName,
            tokens.Protect(serverId, baseUrl, userName, apiToken)));
    }

    private void Write(PortalState state, Guid actorId, Guid id, string action, IReadOnlyList<JenkinsServer> servers)
    {
        store.Write(state with
        {
            Settings = state.Settings with { JenkinsServers = servers },
            AuditEvents = [..state.AuditEvents, new(Guid.NewGuid(), DateTimeOffset.UtcNow, actorId, action, id.ToString("D"), true, null)]
        });
    }
}
