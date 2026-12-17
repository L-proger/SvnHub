using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using SvnHub.App.Support;
using SvnHub.App.System;

namespace SvnHub.Infrastructure.System;

internal sealed class JenkinsProjectXml(XElement project, XElement source, string fingerprint)
{
    private const string BranchSources = "jenkins.branch.MultiBranchProject$BranchSourceList";
    internal const string Subversion = "jenkins.scm.impl.subversion.SubversionSCMSource";
    internal const string SubversionScm = "hudson.scm.SubversionSCM";

    public bool Disabled => project.Element("disabled")?.Value == "true";
    public JenkinsTemplate Preview() => new(fingerprint,
        source.Element("includes")?.Value ?? "", source.Element("excludes")?.Value ?? "",
        !string.IsNullOrEmpty(source.Element("credentialsId")?.Value), Disabled);

    private static XElement Parse(byte[] config)
    {
        // Jenkins XStream writes an XML 1.1 prolog. XmlReader supports XML 1.0 only.
        // Accept the common UTF-8 subset and still reject XML 1.1-only characters.
        var prolog = "<?xml version=\"1.1\" encoding=\"UTF-8\"?>"u8;
        var offset = config.AsSpan().StartsWith(prolog) ? prolog.Length : 0;
        using var stream = new MemoryStream(config, offset, config.Length - offset, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 512 * 1024
        });
        return XElement.Load(reader, LoadOptions.PreserveWhitespace);
    }

    public static OperationResult<string[]> SourcePaths(byte[] config, bool multibranch, SvnRepositoryUrls repository)
    {
        var root = Parse(config);
        IEnumerable<string?> urls;
        if (multibranch)
        {
            urls = root.Elements("sources").Elements("data").Elements().Select(entry =>
                entry.Name == "jenkins.branch.BranchSource" && entry.Elements("source").ToArray() is [{ } source] &&
                (string?)source.Attribute("class") == Subversion && source.Elements("remoteBase").ToArray() is [{ } remote]
                    ? remote.Value : null);
        }
        else
        {
            // Pipeline from SCM stores the checkout in its definition. Never infer it from script text.
            var scms = root.Elements("definition").Elements("scm").Concat(root.Elements("scm"));
            if (scms.ToArray() is not [{ } scm] || (string?)scm.Attribute("class") != SubversionScm)
                return OperationResult<string[]>.Ok([]);
            urls = scm.Elements("locations").Elements().Select(location =>
                location.Elements("remote").ToArray() is [{ } remote] ? remote.Value : null);
        }
        return OperationResult<string[]>.Ok(repository.MatchPaths(urls));
    }

    public static OperationResult<JenkinsProjectXml> Read(byte[] config, bool configureExisting)
    {
        var root = Parse(config);
        if (root.Descendants().Any(e => !e.HasElements && e.Value.Trim() == "********"))
            return OperationResult<JenkinsProjectXml>.Fail("Jenkins masked configuration values. Choose a project without masked secrets.");
        if (configureExisting && !AddFirstSource(root))
            return OperationResult<JenkinsProjectXml>.Fail("Only a Multibranch Pipeline with no branch sources can be configured here.");
        if (root.Elements("sources").ToArray() is not [{ } sources] || (string?)sources.Attribute("class") != BranchSources ||
            root.Element("factory") == null || sources.Elements("data").ToArray() is not [{ } data] ||
            data.Elements().ToArray() is not [{ } entry] || entry.Name != "jenkins.branch.BranchSource" ||
            entry.Elements("source").ToArray() is not [{ } svn] || (string?)svn.Attribute("class") != Subversion ||
            (!configureExisting && svn.Elements("remoteBase").Count() != 1) ||
            svn.Elements("id").Count() > 1 || svn.Elements("credentialsId").Count() > 1)
            return OperationResult<JenkinsProjectXml>.Fail(
                "Copy requires a Multibranch Pipeline with exactly one Subversion source.");
        return OperationResult<JenkinsProjectXml>.Ok(new(root, svn, Convert.ToHexString(SHA256.HashData(config))));
    }

    private static bool AddFirstSource(XElement root)
    {
        if (root.Elements("sources").ToArray() is not [{ } sources] || root.Element("factory") == null ||
            root.Element("scm") != null || root.Element("definition") != null) return false;

        // Jenkins serializes an empty list either as <sources/> or as a BranchSourceList with empty data.
        var standard = StandardProject();
        var defaults = standard.Element("sources")!;
        if (root.Name == standard.Name && !sources.HasAttributes && !sources.HasElements && string.IsNullOrWhiteSpace(sources.Value))
        {
            sources.ReplaceWith(defaults);
            return true;
        }
        if ((string?)sources.Attribute("class") != BranchSources || sources.Elements("data").ToArray() is not [{ } data] ||
            data.HasAttributes || data.HasElements || !string.IsNullOrWhiteSpace(data.Value) ||
            sources.Elements().Any(e => e.Name != "data" && e.Name != "owner")) return false;
        data.Add(defaults.Element("data")!.Elements());
        return true;
    }

    public static JenkinsProjectXml Standard()
    {
        var project = StandardProject();
        return new(project, project.Descendants("source").Single(), "");
    }

    private static XElement StandardProject()
    {
        // The two owner references point at the enclosing WorkflowMultiBranchProject.
        return XElement.Parse("""
            <org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject>
              <properties/>
              <orphanedItemStrategy class="com.cloudbees.hudson.plugins.folder.computed.DefaultOrphanedItemStrategy">
                <pruneDeadBranches>false</pruneDeadBranches>
              </orphanedItemStrategy>
              <triggers>
                <com.cloudbees.hudson.plugins.folder.computed.PeriodicFolderTrigger>
                  <spec>H/5 * * * *</spec>
                  <interval>900000</interval>
                </com.cloudbees.hudson.plugins.folder.computed.PeriodicFolderTrigger>
              </triggers>
              <sources class="jenkins.branch.MultiBranchProject$BranchSourceList">
                <data>
                  <jenkins.branch.BranchSource>
                    <source class="jenkins.scm.impl.subversion.SubversionSCMSource">
                      <excludes/>
                      <workspaceUpdater class="hudson.scm.subversion.UpdateUpdater"/>
                    </source>
                    <strategy class="jenkins.branch.DefaultBranchPropertyStrategy">
                      <properties class="empty-list"/>
                    </strategy>
                  </jenkins.branch.BranchSource>
                </data>
                <owner class="org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject" reference="../.."/>
              </sources>
              <factory class="org.jenkinsci.plugins.workflow.multibranch.WorkflowBranchProjectFactory">
                <owner class="org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject" reference="../.."/>
                <scriptPath>Jenkinsfile</scriptPath>
              </factory>
            </org.jenkinsci.plugins.workflow.multibranch.WorkflowMultiBranchProject>
            """);
    }

    public string Configure(JenkinsPipeline pipeline)
    {
        source.SetElementValue("id", Guid.NewGuid().ToString("D"));
        source.SetElementValue("remoteBase", pipeline.RepositoryUrl);
        if (pipeline.Template == null)
            source.SetElementValue("includes", pipeline.Includes);
        if (pipeline.CredentialsId != null)
            source.SetElementValue("credentialsId", pipeline.CredentialsId);
        return project.ToString(SaveOptions.DisableFormatting);
    }
}
