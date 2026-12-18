using System.IO.Compression;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SvnHub.App.Services;
using SvnHub.App.System;
using SvnHub.Domain;
using SvnHub.Infrastructure.System;
using SvnHub.Web.Mcp;
using SvnHub.Web.Pages.Repos;
using SvnHub.Web.Support;

namespace SvnHub.Mcp.Tests;

public sealed class RawDownloadTests : RepositoryFixture
{
    [Fact]
    public async Task SolidWorksPreviewUsesOnlyTheGraphicsFromTheReadableRevision()
    {
        static byte[] Entry(string name, byte[] value)
        {
            using var stream = new MemoryStream();
            using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
                gzip.Write(value);
            var bytes = stream.ToArray();
            var body = bytes[10..^8];
            return [
                20, 0, 6, 0, 8, 0, 0, 0, 0, 0,
                .. bytes[^8..^4], .. BitConverter.GetBytes(body.Length), .. bytes[^4..],
                .. BitConverter.GetBytes(name.Length), .. name.Select(c => (byte)((c << 4) | (c >> 4))),
                .. body
            ];
        }

        static string Unpack(byte[] data, int offset, int size)
        {
            using var input = new MemoryStream(data, offset, size);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var text = new StreamReader(gzip);
            return text.ReadToEnd();
        }

        const string path = "camera.SldAsm";
        Assert.True(ModelPreviewFileClassifier.IsStandaloneModelPath(path));
        Assert.True(ModelPreviewFileClassifier.IsImportableModelPath("lens.SLDPRT"));
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        byte[] content = [
            .. Entry("swXmlContents/COMPINSTANCETREE", "<assembly/>"u8.ToArray()),
            .. Entry("Contents/DisplayLists", "graphics"u8.ToArray()),
            .. Entry("Other", "unrelated"u8.ToArray())
        ];
        await writer.UploadAsync(Repo.LocalPath, [], [new(path, content)], "r1");
        await writer.EditAsync(Repo.LocalPath, path, path, content[..^100], [], "r2");
        await using var app = await StartServerAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        var raw = $"/portal/repos/{Repo.Name}/raw/{path}";
        var url = raw + "?solidWorksPreview=true";
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Add("Cookie", CreateSessionCookie(app));
        Assert.Equal(content, await client.GetByteArrayAsync(raw + "?rev=1"));
        var payload = await client.GetByteArrayAsync(url + "&rev=1");
        var length = BitConverter.ToInt32(payload);
        Assert.Equal("<assembly/>", Unpack(payload, 4, length));
        Assert.Equal("graphics", Unpack(payload, 4 + length, payload.Length - 4 - length));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.GetAsync(url)).StatusCode);
        Options.MaxPreviewBytes = 64;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.GetAsync(url + "&rev=1")).StatusCode);
        State.PermissionRules.Clear();
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(url + "&rev=1")).StatusCode);
    }

    [Theory]
    [InlineData("report (1).html")]
    [InlineData("report.HTM")]
    public async Task RawHtmlIsSandboxedAndReturnsTheEntireSelectedRevision(string path)
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        var html = "<p>" + new string('x', 1_000_000) + "</p><script>document.title = 'ok'</script>";
        await writer.UploadAsync(Repo.LocalPath, [], [new(path, System.Text.Encoding.UTF8.GetBytes(html))], "r1");
        await writer.EditAsync(Repo.LocalPath, path, path, "<p>changed</p>"u8.ToArray(), [], "r2");

        await using var app = await StartServerAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        client.DefaultRequestHeaders.Add("Cookie", CreateSessionCookie(app));
        var url = $"/portal/repos/{Repo.Name}/raw/{Uri.EscapeDataString(path)}?rev=1";
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("sandbox allow-scripts;", policy);
        Assert.DoesNotContain("allow-same-origin", policy);
        Assert.Contains("default-src 'none'", policy);
        Assert.Contains("frame-ancestors 'self'", policy);
        Assert.Equal(html, await response.Content.ReadAsStringAsync());

        State.PermissionRules.Clear();
        using var denied = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.EndsWith("/AccessDenied", denied.Headers.Location?.AbsolutePath);
    }

    [Fact]
    public async Task DownloadLinkUsesExistingRawRouteAndChecksScopeAtRedemption()
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        const string path = "ci/artifact #1%25.bin";
        var bytes = new byte[190_000];
        new Random(1).NextBytes(bytes);
        await writer.UploadAsync(Repo.LocalPath, ["ci"], [new(path, bytes), new("note.txt", "ok"u8.ToArray())], "r1");
        Options.MaxPreviewBytes = 64;

        await using var app = await StartServerAsync();
        var origin = new Uri(app.Urls.Single());
        var session = CreateSessionCookie(app);
        await using var mcp = await ConnectAsync(origin, session);
        var result = await mcp.CallToolAsync("svnhub_get_file_link", new Dictionary<string, object?>
            { ["repoName"] = Repo.Name, ["path"] = path });
        Assert.False(result.IsError == true, (result.Content.FirstOrDefault() as TextContentBlock)?.Text);
        var link = Assert.IsType<ResourceLinkBlock>(Assert.Single(result.Content));
        Assert.Equal(bytes.Length, link.Size);
        Assert.Contains("/portal/repos/Example/raw/ci/", link.Uri);
        Assert.Contains("rev=1", link.Uri);
        await writer.EditAsync(Repo.LocalPath, path, path, [2, 3], [], "r2");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var download = await client.GetAsync(link.Uri, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());

        var raw = link.Uri.Split('?')[0];
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(raw)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(link.Uri.Replace("rev=1", "rev=2"))).StatusCode);
        var other = new Uri(origin, "/portal/repos/Example/raw/note.txt").AbsoluteUri;
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(link.Uri.Replace(raw, other))).StatusCode);
        var expired = app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("SvnHub.RawFile.v1", Repo.Id.ToString("N"), "/" + path, "1").ToTimeLimitedDataProtector()
            .Protect(UserId.ToString("N"), DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(raw + "?rev=1&ticket=" + expired)).StatusCode);

        client.DefaultRequestHeaders.Add("Cookie", session);
        Assert.Equal("ok", await client.GetStringAsync(other));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.GetAsync(raw + "?rev=1")).StatusCode);
        State.PermissionRules.Clear();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(link.Uri)).StatusCode);
    }

    [Fact]
    public async Task ArchiveLinkExportsThePinnedFolderAndRechecksSubtreePermissions()
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        const string folder = "boards #1";
        const string file = folder + "/notes.txt";
        await writer.UploadAsync(Repo.LocalPath, [folder, folder + "/empty"], [new(file, "original"u8.ToArray())], "r1");
        await using var app = await StartServerAsync();
        var origin = new Uri(app.Urls.Single());
        var session = CreateSessionCookie(app);
        await using var mcp = await ConnectAsync(origin, session);
        var args = new Dictionary<string, object?> { ["repoName"] = Repo.Name, ["path"] = folder };
        var result = await mcp.CallToolAsync("svnhub_get_archive_link", args);
        var link = Assert.IsType<ResourceLinkBlock>(Assert.Single(result.Content));
        Assert.Equal("application/zip", link.MimeType);
        await writer.EditAsync(Repo.LocalPath, file, file, "updated"u8.ToArray(), [], "r2");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync(link.Uri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync());
        var note = Assert.Single(archive.Entries, e => e.Name == "notes.txt");
        using var reader = new StreamReader(note.Open());
        Assert.Equal("original", await reader.ReadToEndAsync());
        Assert.Contains(archive.Entries, e => e.FullName.EndsWith("/empty/"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(link.Uri.Replace("rev=1", "rev=2"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(link.Uri.Replace("/archive/", "/raw/"))).StatusCode);
        var unsigned = link.Uri.Split('?')[0] + "?rev=1";
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync(unsigned)).StatusCode);
        client.DefaultRequestHeaders.Add("Cookie", session);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(unsigned)).StatusCode);

        State.PermissionRules.Add(new(Guid.NewGuid(), Repo.Id, "/" + folder + "/empty", SubjectType.User,
            UserId, AccessLevel.None, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(link.Uri)).StatusCode);
        Assert.True((await mcp.CallToolAsync("svnhub_get_archive_link", args)).IsError);
        args.Remove("path");
        Assert.True((await mcp.CallToolAsync("svnhub_get_archive_link", args)).IsError);
        State.PermissionRules.RemoveAll(r => r.Access == AccessLevel.None);
        var root = Assert.IsType<ResourceLinkBlock>(Assert.Single((await mcp.CallToolAsync("svnhub_get_archive_link", args)).Content));
        client.DefaultRequestHeaders.Clear();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(root.Uri)).StatusCode);
    }

    [Fact]
    public async Task ArchiveIncludesReadableExternalsAndSkipsRestrictedOnes()
    {
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        await writer.UploadAsync(Repo.LocalPath, ["parts", "private"],
            [new("parts/chip.txt", "chip"u8.ToArray()), new("private/hidden.txt", "hidden"u8.ToArray())], "parts");
        await writer.CreateDirectoryAsync(Repo.LocalPath, "board",
            [new("svn:externals", "^/parts chips\n^/private hidden", false)], "externals");
        await using var app = await StartServerAsync();
        var origin = new Uri(app.Urls.Single());
        await using var mcp = await ConnectAsync(origin, CreateSessionCookie(app));
        var result = await mcp.CallToolAsync("svnhub_get_archive_link",
            new Dictionary<string, object?> { ["repoName"] = Repo.Name, ["path"] = "board", ["revision"] = 2 });
        var link = Assert.IsType<ResourceLinkBlock>(Assert.Single(result.Content));
        using var client = new HttpClient();
        using var stream = await client.GetStreamAsync(link.Uri);
        using var archive = new ZipArchive(stream);
        Assert.Contains(archive.Entries, e => e.FullName == "Example-board-r2/chips/chip.txt");
        Assert.DoesNotContain(archive.Entries, e => e.Name == "hidden.txt");
        var notes = Assert.Single(archive.Entries, e => e.Name == "SVNHUB-EXTERNALS.txt");
        using var reader = new StreamReader(notes.Open());
        Assert.Contains("not readable", await reader.ReadToEndAsync());
    }

    private async Task<WebApplication> StartServerAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRazorPages().AddApplicationPart(typeof(RawModel).Assembly);
        builder.Services.AddAuthentication("Cookies").AddCookie("Cookies");
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<SvnHubMcpTools>()
            .AddAuthorizationFilters();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton(Repositories).AddSingleton(Access).AddSingleton<ISvnLookClient>(Svn)
            .AddSingleton(Options).AddSingleton<RepositoryFileResponseService>().AddSingleton<DownloadTickets>();
        builder.Services.AddSingleton(new SettingsService(Portal, Options, null!)).AddSingleton<ISvnExporter, SvnExporter>();
        var app = builder.Build();
        app.UsePathBase("/portal");
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRazorPages();
        app.MapMcp("/mcp").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private string CreateSessionCookie(WebApplication app)
    {
        var cookie = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
        return cookie.Cookie.Name + "=" + cookie.TicketDataFormat.Protect(new AuthenticationTicket(Http.HttpContext!.User, "Cookies"));
    }

    private static Task<McpClient> ConnectAsync(Uri origin, string session) =>
        McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = new Uri(origin, "/portal/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["Cookie"] = session },
        }));

    [Fact]
    public async Task OnlyExplicitImageRequestReturnsUnmodifiedImageBytes()
    {
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Zl1sAAAAASUVORK5CYII=");
        var writer = new SvnRepositoryWriter();
        await new SvnRepositoryProvisioner(writer).CreateAsync(Repo.LocalPath, false);
        await writer.UploadAsync(Repo.LocalPath, [], [new("sample.bin", bytes)], "image");
        var stat = SvnHubMcpTools.StatPath(Repo.Name, "sample.bin", Repositories, Access, Svn, Options, Http, default);
        Assert.Equal("png", stat.Format);
        Assert.Equal(["view_image", "download"], stat.AvailableActions);
        var text = SvnHubMcpTools.ReadFile(Repo.Name, "sample.bin", Repositories, Access, Svn, Options, Http, default);
        Assert.Null(text.Content);
        Assert.Contains("view_image", text.Reason);
        var result = SvnHubMcpTools.ViewImage(Repo.Name, "sample.bin", Repositories, Access, Svn, Options, Http, default);
        var image = Assert.IsType<ImageContentBlock>(Assert.Single(result.Content));
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(bytes, image.DecodedData.ToArray());
    }
}
