using SvnHub.App.Support;

namespace SvnHub.App.System;

public interface IJenkinsClient
{
    IJenkinsApi Connect(Uri baseUrl, string userName, string token);
}

public interface IJenkinsApi
{
    Task<OperationResult<string>> TestAsync(CancellationToken cancellationToken);
    Task<OperationResult<JenkinsSvnFolder>> GetSvnFolderAsync(string folder, IReadOnlySet<string>? selected, CancellationToken cancellationToken);
    Task<OperationResult<JenkinsFolder>> GetFolderAsync(string folder, JenkinsFolderMode mode, SvnRepositoryUrls repository, CancellationToken cancellationToken);
    Task<OperationResult<JenkinsCredential[]>> GetSvnCredentialsAsync(string context, string repositoryUrl, CancellationToken cancellationToken);
    Task<OperationResult<JenkinsTemplate>> GetTemplateAsync(string fullName, CancellationToken cancellationToken, bool configureExisting = false);
    Task<OperationResult<JenkinsCreation>> CreateAsync(JenkinsPipeline pipeline, CancellationToken cancellationToken);
    Task<OperationResult<string>> ScanAsync(string fullName, CancellationToken cancellationToken);
    Task<OperationResult<CiBuilds>> GetBuildsAsync(string fullName, SvnRepositoryUrls repository, CancellationToken cancellationToken,
        bool statusOnly = false);
}

public enum JenkinsFolderMode { Link, Copy, Destination, Setup }
public sealed record JenkinsSvnFolder(string[] Folders, JenkinsSvnJob[] Jobs);
public sealed record JenkinsSvnJob(string FullName, string?[] Sources, string? Error);
public sealed record JenkinsFolder(string[] Folders, string[] Projects, string[]? MissingPlugins, bool HasUnreadableProjects = false)
{
    public string[] EmptyPipelines { get; init; } = [];
}
public sealed record JenkinsCreation(bool Disabled);
public sealed record JenkinsCredential(string Id, string Name);
public sealed record JenkinsTemplate(string Fingerprint, string Includes, string Excludes, bool UsesCredentials, bool Disabled);

public sealed record JenkinsPipeline(string Folder, string Name, string RepositoryUrl, string? CredentialsId,
    string Includes = JenkinsPipeline.DefaultIncludes,
    string? Template = null, string? Fingerprint = null, bool ConfigureExisting = false)
{
    // SubversionSCMSource.DescriptorImpl.DEFAULT_INCLUDES. Jenkins does not fill this in when importing XML.
    public const string DefaultIncludes = "trunk,branches/*,tags/*,sandbox/*";
    public string FullName => Folder.Length == 0 ? Name : $"{Folder}/{Name}";
}

public interface IJenkinsTokenProtector
{
    string Protect(Guid id, string baseUrl, string userName, string token);
    string Unprotect(Guid id, string baseUrl, string userName, string protectedToken);
}
