using Microsoft.AspNetCore.DataProtection;
using SvnHub.App.System;

namespace SvnHub.Web.Support;

public sealed class JenkinsTokenProtector(IDataProtectionProvider provider) : IJenkinsTokenProtector
{
    private IDataProtector ForServer(Guid id, string baseUrl, string userName) =>
        provider.CreateProtector("SvnHub.Jenkins.ApiToken.v1", id.ToString("N"), baseUrl, userName);

    public string Protect(Guid id, string baseUrl, string userName, string token) =>
        ForServer(id, baseUrl, userName).Protect(token);

    public string Unprotect(Guid id, string baseUrl, string userName, string protectedToken) =>
        ForServer(id, baseUrl, userName).Unprotect(protectedToken);
}
