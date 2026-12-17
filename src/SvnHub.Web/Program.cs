using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using ModelContextProtocol.Protocol;
using SvnHub.App.Configuration;
using SvnHub.App.Services;
using SvnHub.App.Storage;
using SvnHub.App.System;
using SvnHub.App.Indexing;
using SvnHub.Infrastructure.Storage;
using SvnHub.Infrastructure.System;
using SvnHub.Infrastructure.Indexing;
using SvnHub.Domain;
using SvnHub.Web.Indexing;
using SvnHub.Web.Mcp;
using SvnHub.Web.Support;
using System.Security.Claims;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
const string McpCorsPolicy = "McpCors";

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

builder.Services.AddRazorPages();
builder.Services.AddResponseCompression(compression =>
{
    compression.EnableForHttps = true;
    compression.MimeTypes = [AltiumBoardScene.ContentType, AltiumConnectionIndex.ContentType, "image/svg+xml"];
    compression.Providers.Add<BrotliCompressionProvider>();
    compression.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(compression => compression.Level = CompressionLevel.Optimal);
builder.Services.AddHttpContextAccessor();

var options = builder.Configuration.GetSection("SvnHub").Get<SvnHubOptions>() ?? new SvnHubOptions();
if (!Path.IsPathRooted(options.DataDirectory))
{
    options.DataDirectory = Path.Combine(builder.Environment.ContentRootPath, options.DataDirectory);
}

options.DataDirectory = Path.GetFullPath(options.DataDirectory);
Directory.CreateDirectory(options.DataDirectory);
var dataProtectionKeysDirectory = Path.Combine(options.DataDirectory, "data-protection-keys");
Directory.CreateDirectory(dataProtectionKeysDirectory);

builder.Services.AddSingleton(options);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysDirectory))
    .SetApplicationName("SvnHub");

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/Login";
        o.AccessDeniedPath = "/Login";
        o.Events.OnValidatePrincipal = async context =>
        {
            var idStr = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(idStr, out var userId))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }

            var users = context.HttpContext.RequestServices.GetRequiredService<UserService>();
            var user = users.ListUsers().FirstOrDefault(u => u.Id == userId && u.IsActive);
            if (user is null)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }

            var refreshed = SvnHubClaims.CreatePrincipal(user, CookieAuthenticationDefaults.AuthenticationScheme);
            if (!SvnHubClaims.SameIdentityAndRoles(context.Principal, refreshed))
            {
                context.ReplacePrincipal(refreshed);
                context.ShouldRenew = true;
            }
        };
        o.Events.OnRedirectToLogin = context =>
        {
            if (IsApiRequest(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = context =>
        {
            if (IsApiRequest(context.Request.Path))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddCors(cors =>
{
    cors.AddPolicy(McpCorsPolicy, policy =>
    {
        policy
            .SetIsOriginAllowed(origin => IsAllowedMcpOrigin(origin, options.McpAllowedOrigins))
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("Mcp-Session-Id", "Mcp-Protocol-Version")
            .SetPreflightMaxAge(TimeSpan.FromHours(1));
    });
});

builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new Implementation
        {
            Name = "SvnHub",
            Title = "SvnHub",
            Version = SvnHubVersion.ProductVersion,
            Description = "Read-only access to repositories visible to the authenticated SvnHub user.",
        };
        o.ServerInstructions =
            "Use these tools to inspect SVN repositories and SvnHub issues. For counts use limit=0. Fetch another page only if the user needs more items. Omit repoName to search issues across readable repositories. Use svnhub_stat_path for file metadata and svnhub_read_file for text. Request svnhub_get_file_link for a single file or svnhub_get_archive_link for a folder ZIP; svnhub_view_image sends an image directly to the model.";
    })
    .WithHttpTransport(o =>
    {
        o.Stateless = true;
    })
    .WithTools<SvnHubMcpTools>()
    .AddAuthorizationFilters();

builder.Services.AddSingleton<IPortalStore, MultiFilePortalStore>();
builder.Services.AddSingleton<IRepositoryIssueStore, SqliteRepositoryIssueStore>();
builder.Services.AddSingleton<ICommandRunner, ProcessCommandRunner>();
builder.Services.AddSingleton<IHtpasswdService, HtpasswdService>();
builder.Services.AddSingleton<IAuthFilesWriter, AuthFilesWriter>();
builder.Services.AddSingleton<ISvnRepositoryProvisioner, SvnRepositoryProvisioner>();
builder.Services.AddSingleton<ISvnExporter, SvnExporter>();
builder.Services.AddSingleton<ISvnLookClient, SvnLookClient>();
builder.Services.AddSingleton<ITextDiff, SvnHub.Infrastructure.System.Native.SvnTextDiff>();
builder.Services.AddSingleton<ISvnRepositoryWriter, SvnRepositoryWriter>();
builder.Services.AddSingleton<SetupService>();
builder.Services.AddSingleton<UserService>();
builder.Services.AddSingleton<RepositoryService>();
builder.Services.AddSingleton<RepositoryManagementService>();
builder.Services.AddSingleton<GroupService>();
builder.Services.AddSingleton<PermissionService>();
builder.Services.AddSingleton<AccessService>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<IJenkinsTokenProtector, JenkinsTokenProtector>();
builder.Services.AddScoped<JenkinsService>();
builder.Services.AddScoped<RepositoryCiService>();
builder.Services.AddHttpClient<IJenkinsClient, JenkinsClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.MaxResponseContentBufferSize = 512 * 1024;
})
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddSingleton<UserThemeAccessor>();
builder.Services.AddSingleton<BrandingService>();
builder.Services.AddSingleton<ApiTokenService>();
builder.Services.AddSingleton<MaterialFileIconService>();
builder.Services.AddSingleton<AltiumSvgFontEmbedder>();
builder.Services.AddSingleton<AltiumPreviewRenderer>();
builder.Services.AddSingleton<AltiumBoardCache>();
builder.Services.AddSingleton<AltiumInteractiveBomGenerator>();
builder.Services.AddSingleton<AltiumProjectBomLoader>();
builder.Services.AddSingleton<InteractiveBomHtmlBuilder>();
builder.Services.AddSingleton<DownloadTickets>();
builder.Services.AddSingleton<RepositoryFileResponseService>();
builder.Services.AddSingleton<IRepositoryIndexStore, SqliteRepositoryIndexStore>();
builder.Services.AddSingleton<RepositoryExternalTargetIndexService>();
builder.Services.AddSingleton<RepositoryIndexService>();
builder.Services.AddSingleton<RepositoryIndexQueryService>();
builder.Services.AddSingleton<RepositoryExternalReferenceService>();
builder.Services.AddHostedService<AuthFilesStartupSyncService>();
builder.Services.AddHostedService<RepositoryIndexHostedService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    KnownIPNetworks = { },
    KnownProxies = { },
});

app.UseHttpsRedirection();
app.UseResponseCompression();

app.UseRouting();

app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/mcp"),
    branch => branch.UseCors(McpCorsPolicy));

app.Use(async (context, next) =>
{
    var setup = context.RequestServices.GetRequiredService<SetupService>();
    if (!setup.IsSetupRequired())
    {
        await next();
        return;
    }

    var p = context.Request.Path;
    if (p.StartsWithSegments("/Setup")
        || p.StartsWithSegments("/health")
        || p.StartsWithSegments("/Error")
        || p.StartsWithSegments("/css")
        || p.StartsWithSegments("/js")
        || p.StartsWithSegments("/lib")
        || p.StartsWithSegments("/branding")
        || p.Equals("/favicon.ico")
        || p.Equals("/favicon.svg"))
    {
        await next();
        return;
    }

    context.Response.Redirect("/Setup");
});

app.Use(async (context, next) =>
{
    // Allow larger uploads for the Tree Upload handler (before antiforgery/form parsing happens).
    if (HttpMethods.IsPost(context.Request.Method)
        && context.Request.Path.Value?.EndsWith("/tree", StringComparison.OrdinalIgnoreCase) == true
        && string.Equals(context.Request.Query["handler"], "Upload", StringComparison.OrdinalIgnoreCase))
    {
        var settings = context.RequestServices.GetRequiredService<SettingsService>();
        var limit = settings.GetEffectiveMaxUploadBytes();

        // Add some overhead for multipart boundaries/headers.
        const long overhead = 5L * 1024 * 1024;
        var maxBody = SettingsService.MaxAllowedUploadBytes + overhead;

        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is not null && !feature.IsReadOnly)
        {
            feature.MaxRequestBodySize = maxBody;
        }

        // If request is obviously too large, return a friendly response instead of a connection reset.
        // We can only do this when Content-Length is known.
        if (context.Request.ContentLength is long contentLength && contentLength > (limit + overhead))
        {
            var repoName = (context.Request.RouteValues.TryGetValue("repoName", out var rv) ? rv?.ToString() : null) ?? "";
            var path = context.Request.Query["path"].ToString();
            var backUrl = string.IsNullOrWhiteSpace(repoName)
                ? "/Repos/Index"
                : $"/repos/{Uri.EscapeDataString(repoName)}/tree" +
                  (string.IsNullOrWhiteSpace(path) ? "" : $"?path={Uri.EscapeDataString(path)}");

            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";

            var mb = (limit / (1024d * 1024d)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

            var prefix = context.Request.PathBase.Value ?? "";
            var backHref = System.Net.WebUtility.HtmlEncode(backUrl);

            await context.Response.WriteAsync($$"""
                <!doctype html>
                <html lang="en" data-bs-theme="dark">
                <head>
                  <meta charset="utf-8" />
                  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                  <title>Upload too large - SvnHub</title>
                  <link rel="stylesheet" href="{{prefix}}/lib/bootstrap/dist/css/bootstrap.min.css" />
                  <link rel="stylesheet" href="{{prefix}}/css/site.css" />
                  <link rel="stylesheet" href="{{prefix}}/SvnHub.Web.styles.css" />
                  <link rel="stylesheet" href="{{prefix}}/css/theme.css" />
                  <link rel="stylesheet" href="{{prefix}}/css/components.css" />
                  <link rel="stylesheet" href="{{prefix}}/css/code.css" />
                </head>
                <body>
                  <nav class="navbar navbar-expand-sm bg-body-tertiary border-bottom mb-3">
                    <div class="container">
                      <a class="navbar-brand" href="{{prefix}}/Repos/Index">SvnHub</a>
                    </div>
                  </nav>

                  <div class="container">
                    <div class="card file-viewer mt-3">
                      <div class="card-header d-flex align-items-center justify-content-between flex-wrap gap-2">
                        <div class="text-muted small">Upload</div>
                      </div>
                      <div class="card-body">
                        <div class="alert alert-danger mb-3">
                          Upload is too large. Max upload size is {{mb}} MB.
                        </div>
                        <a class="btn btn-outline-secondary" href="{{backHref}}">Back</a>
                      </div>
                    </div>
                  </div>
                </body>
                </html>
                """);
            return;
        }
    }

    await next();
});

app.UseAuthentication();

app.Use(async (context, next) =>
{
    if (IsApiRequest(context.Request.Path)
        && !(context.User.Identity?.IsAuthenticated ?? false)
        && TryAuthenticateApiToken(context, out var principal))
    {
        context.User = principal;
    }

    await next();
});

app.UseAuthorization();

app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
    {
        var branding = context.RequestServices.GetRequiredService<BrandingService>();
        var favicon = branding.GetCustomFavicon();
        if (favicon is not null)
        {
            context.Response.ContentType = favicon.ContentType;
            context.Response.Headers.CacheControl = "no-cache";
            await context.Response.SendFileAsync(favicon.FilePath);
            return;
        }
    }

    await next();
});

app.MapStaticAssets();
app.MapMcp("/mcp").RequireAuthorization();
app.MapGet("/api/repositories", (RepositoryService repositories, AccessService access, HttpContext context) =>
{
    var userId = AccessService.GetUserIdFromClaimsPrincipal(context.User);
    if (userId is null)
    {
        return Results.Unauthorized();
    }

    var names = repositories.List()
        .Where(r => access.GetAccess(userId.Value, r.Id, "/") >= AccessLevel.Read)
        .Select(r => r.Name)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    return Results.Ok(names);
}).RequireAuthorization();
app.MapRazorPages().WithStaticAssets();

IResult GetFavicon(BrandingService branding, IWebHostEnvironment environment, HttpContext context)
{
    var favicon = branding.GetCustomFavicon();
    if (favicon is not null)
    {
        context.Response.Headers.CacheControl = "no-cache";
        return Results.File(favicon.FilePath, favicon.ContentType);
    }

    if (!string.IsNullOrWhiteSpace(environment.WebRootPath)) 
    {
        var defaultFaviconPath = Path.Combine(environment.WebRootPath, "favicon.svg");
        if (File.Exists(defaultFaviconPath))
        {
            return Results.File(defaultFaviconPath, "image/svg+xml");
        }
    }

    return Results.Redirect(context.Request.PathBase.Add("/favicon.ico").Value ?? "/favicon.ico");
}

app.MapGet("/branding/favicon", GetFavicon);
app.MapGet("/branding/favicon/{version}", GetFavicon);
app.MapGet("/branding/favicon/{version}/{fileName}", GetFavicon);

app.MapGet("/health", () => Results.Ok("ok"));

app.Run();

static bool IsApiRequest(PathString path)
{
    return path.StartsWithSegments("/mcp")
        || path.StartsWithSegments("/api");
}

static bool IsAllowedMcpOrigin(string origin, IReadOnlyCollection<string> configuredOrigins)
{
    if (!TryParseOrigin(origin, out var requestOrigin))
    {
        return false;
    }

    if (requestOrigin.IsLoopback)
    {
        return true;
    }

    return configuredOrigins.Any(configured =>
        TryParseOrigin(configured, out var allowedOrigin)
        && string.Equals(requestOrigin.Scheme, allowedOrigin.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(requestOrigin.IdnHost, allowedOrigin.IdnHost, StringComparison.OrdinalIgnoreCase)
        && requestOrigin.Port == allowedOrigin.Port);
}

static bool TryParseOrigin(string value, out Uri origin)
{
    origin = null!;
    if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var parsed)
        || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        || parsed.AbsolutePath != "/"
        || !string.IsNullOrEmpty(parsed.Query)
        || !string.IsNullOrEmpty(parsed.Fragment)
        || !string.IsNullOrEmpty(parsed.UserInfo))
    {
        return false;
    }

    origin = parsed;
    return true;
}

static bool TryAuthenticateApiToken(HttpContext context, out ClaimsPrincipal principal)
{
    principal = new ClaimsPrincipal(new ClaimsIdentity());

    var header = context.Request.Headers.Authorization.ToString();
    const string prefix = "Bearer ";
    if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    var token = header[prefix.Length..].Trim();

    var apiTokens = context.RequestServices.GetRequiredService<ApiTokenService>();
    var apiTokenUser = apiTokens.AuthenticateBearerToken(token);
    if (apiTokenUser is not null)
    {
        principal = SvnHubClaims.CreatePrincipal(apiTokenUser, "McpApiToken");
        return true;
    }

    return false;
}
