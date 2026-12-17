using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.Domain;
using SvnHub.Infrastructure.Storage;
using SvnHub.Infrastructure.System;
using SvnHub.Web.Support;

namespace SvnHub.Mcp.Tests;

public sealed class JenkinsTests : IDisposable
{
    private const string Url = "https://ci.example.test/jenkins";
    private const string User = "svnhub";
    private const string Token = "test-token-only";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("svnhub-jenkins-");
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid admin = Guid.NewGuid();
    private readonly MockJenkins handler = new();
    private readonly HttpClient http;
    private readonly SvnHubOptions options;
    private readonly MultiFilePortalStore store;
    private readonly JenkinsTokenProtector protector = new(new EphemeralDataProtectionProvider());
    private readonly JenkinsService service;

    public JenkinsTests()
    {
        options = new() { DataDirectory = directory.FullName };
        store = new(options);
        var state = store.Read();
        state.Users.Add(new(owner, "owner", "", null, true, PortalUserRoles.Owner, DateTimeOffset.UtcNow));
        state.Users.Add(new(admin, "admin", "", null, true, PortalUserRoles.AdminSystem, DateTimeOffset.UtcNow));
        store.Write(state);
        http = new(handler);
        service = new(store, protector, new JenkinsClient(http));
    }

    public void Dispose()
    {
        http.Dispose();
        directory.Delete(recursive: true);
    }

    [Fact]
    public async Task TestUsesTheContextPathAndDoesNotSave()
    {
        var result = await service.TestAsync(owner, null, Url, User, Token, default);

        Assert.True(result.Success, result.Error);
        Assert.Contains("2.580.3", result.Value);
        Assert.Contains(User, result.Value);
        Assert.Equal([Url + "/whoAmI/api/json?tree=authenticated,anonymous,name", Url + "/api/json?tree=mode"], handler.Urls);
        Assert.Empty(service.List(owner));
        Assert.Empty(store.Read().AuditEvents);
    }

    [Fact]
    public async Task SavedTokenSurvivesReloadAndCanBeReplacedOrRemoved()
    {
        var saved = service.Save(owner, null, Url, User, Token);
        Assert.True(saved.Success);
        Assert.False(service.Save(owner, null, Url + "/", User, Token).Success);
        var reloaded = new JenkinsService(new MultiFilePortalStore(options), protector, new JenkinsClient(http));
        Assert.Equal(new JenkinsConnection(saved.Value, Url + "/", User), Assert.Single(reloaded.List(owner)));
        Assert.True((await reloaded.TestAsync(owner, saved.Value, Url, User, null, default)).Success);
        Assert.True(reloaded.Save(owner, saved.Value, Url, User, "").Success);
        foreach (var file in directory.EnumerateFiles("*.json"))
            Assert.DoesNotContain(Token, File.ReadAllText(file.FullName));

        handler.Token = "rotated";
        Assert.True(reloaded.Save(owner, saved.Value, Url, User, handler.Token).Success);
        Assert.True((await reloaded.TestAsync(owner, saved.Value, Url, User, null, default)).Success);
        Assert.True(reloaded.Remove(owner, saved.Value).Success);
        Assert.Empty(reloaded.List(owner));
        Assert.False((await reloaded.TestAsync(owner, saved.Value, Url, User, null, default)).Success);
    }

    [Fact]
    public async Task CannotReuseSavedCredentialsWithAnotherAddressAccountOrKey()
    {
        var id = service.Save(owner, null, Url, User, Token).Value;
        foreach (var (url, user) in new[] { (Url + "/other", User), ("https://other.example.test", User), (Url, "other") })
        {
            Assert.False((await service.TestAsync(owner, id, url, user, "", default)).Success);
            Assert.False(service.Save(owner, id, url, user, null).Success);
        }

        var lostKeys = new JenkinsService(store, new JenkinsTokenProtector(new EphemeralDataProtectionProvider()), new JenkinsClient(http));
        Assert.False((await lostKeys.TestAsync(owner, id, Url, User, null, default)).Success);
        Assert.Empty(handler.Urls);
        Assert.True((await lostKeys.TestAsync(owner, id, Url, User, Token, default)).Success);
    }

    [Fact]
    public async Task OnlyActiveOwnersCanManageConnections()
    {
        var id = service.Save(owner, null, Url, User, Token).Value;
        var state = store.Read();
        state.Users[0] = state.Users[0] with { IsActive = false };
        store.Write(state);

        foreach (var actor in new[] { admin, owner, Guid.NewGuid() })
        {
            Assert.Empty(service.List(actor));
            Assert.False(service.Save(actor, null, Url + "/other", User, Token).Success);
            Assert.False((await service.TestAsync(actor, id, Url, User, null, default)).Success);
            Assert.False(service.Remove(actor, id).Success);
        }
        Assert.Empty(handler.Urls);
        Assert.Single(store.Read().Settings.JenkinsServers);
    }

    [Theory]
    [InlineData("file:///local")]
    [InlineData("https://ci.example.test?token=secret")]
    [InlineData("https://ci.example.test/#fragment")]
    [InlineData("https://user:pass@ci.example.test")]
    public async Task InvalidUrlsAreRejectedBeforeSendingCredentials(string url)
    {
        Assert.False((await service.TestAsync(owner, null, url, User, Token, default)).Success);
        Assert.False(service.Save(owner, null, url, User, Token).Success);
        Assert.Empty(handler.Urls);
    }

    [Theory]
    [InlineData(200, """{"authenticated":true,"anonymous":true,"name":"svnhub"}""")]
    [InlineData(200, """{"authenticated":false,"anonymous":false,"name":"svnhub"}""")]
    [InlineData(200, """{"authenticated":true,"anonymous":false,"name":"other"}""")]
    [InlineData(200, "<html>Log in</html>")]
    [InlineData(302, "")]
    [InlineData(401, "")]
    public async Task UnverifiedIdentityStopsBeforeRootApi(int status, string body)
    {
        handler.Identity = new((HttpStatusCode)status) { Content = new StringContent(body) };
        var result = await service.TestAsync(owner, null, Url, User, Token, default);
        Assert.False(result.Success);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task AnonymousJenkinsPrincipalMayAlsoBeAuthenticated()
    {
        handler.Identity = new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"_class":"hudson.security.WhoAmI","anonymous":true,"authenticated":true,"name":"anonymous"}""")
        };
        var result = await service.TestAsync(owner, null, Url, User, Token, default);
        Assert.False(result.Success);
        Assert.Contains("anonymous", result.Error);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task MissingOverallReadIsReportedWithoutReturningTheServerResponse()
    {
        handler.Root = new(HttpStatusCode.Forbidden) { Content = new StringContent(Token) };
        var result = await service.TestAsync(owner, null, Url, User, Token, default);
        Assert.False(result.Success);
        Assert.Contains("Overall/Read", result.Error);
        Assert.DoesNotContain(Token, result.Error);
    }

    private sealed class MockJenkins : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public string Token { get; set; } = JenkinsTests.Token;
        public HttpResponseMessage? Identity { get; set; }
        public HttpResponseMessage? Root { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Token}")), request.Headers.Authorization?.Parameter);
            Urls.Add(request.RequestUri!.AbsoluteUri);

            if (request.RequestUri.AbsolutePath.EndsWith("/whoAmI/api/json", StringComparison.Ordinal))
                return Task.FromResult(Identity ?? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { name = User, authenticated = true, anonymous = false }))
                });

            return Task.FromResult(Root ?? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Headers = { { "X-Jenkins", "2.580.3" } },
                Content = new StringContent("""{"mode":"NORMAL"}""")
            });
        }
    }
}
