# SvnHub

SvnHub is a lightweight web panel for managing Subversion repositories, users,
groups, and Apache SVN auth files.

SvnHub reads and writes repositories through the SvnFlux native Subversion libraries.
The Windows x64 and Linux x64 packages are restored from `third_party/nuget` and
included in the application output. The service account needs filesystem access
to the repositories and execute permission for any configured commit hooks.

## Development Run

```sh
dotnet run --project src/SvnHub.Web
```

- Health check: `GET /health`
- First setup page: `GET /Setup`
- Main configuration file: `src/SvnHub.Web/appsettings.json`

For a Windows test server with Apache, SVN checkout and persistent Linux volumes, run `.\deploy\docker\dev.ps1` or select **SvnHub — Docker Development** in VS Code. See [Docker development on Windows](deploy/docker/README.md#docker-development-on-windows) to make SVN accessible to Jenkins.

## Docker Deployment

Docker deployment files live in `deploy/docker/`. The container runs SvnHub UI
and Apache SVN DAV together; persistent data and repositories are mounted from
the host.

From the repository root:

```sh
cp deploy/docker/.env.example deploy/docker/.env
```

Edit `deploy/docker/.env`:

```env
SVNHUB_DATA=/mnt/raid/svnhub_data
SVNHUB_REPOS=/mnt/raid/svn_repositories
SVNHUB_UID=1001
SVNHUB_GID=1001
SVNHUB_FIX_OWNERSHIP=0
SVNHUB_MAX_PREVIEW_BYTES=52428800
```

For existing repositories, set `SVNHUB_UID` and `SVNHUB_GID` to the numeric
owner/group of the repository tree:

```sh
stat -c '%u:%g %n' /mnt/raid/svn_repositories
```

Start or rebuild the container:

```sh
cd deploy/docker
docker compose up -d --build
```

If `docker compose version` fails, install the Compose plugin
(`sudo apt install docker-compose-v2`) or run `docker-compose up -d --build`
from `deploy/docker`.

Read the full Docker guide in `deploy/docker/README.md`.

`SVNHUB_MAX_PREVIEW_BYTES` limits how much SvnHub will read into the web UI for
file preview, raw, and download responses. Larger files remain available through
normal SVN checkout/update.

## HTML preview

SvnHub opens `.html` and `.htm` files in **Preview** using the Raw URL for the
selected revision. **Source** shows the text with line links and the usual
1,000,000-character limit. **Download** saves the original file.

Preview and Raw run self-contained reports in a browser sandbox. Inline scripts,
styles and embedded images work. The sandbox blocks access to SvnHub cookies,
browser storage, external resources and downloads initiated by the report.
Changes made inside a report are temporary.

## Application Tokens

SvnHub exposes a read-only integration endpoint at `/mcp`. Users can create
personal application tokens from the account menu at `/account`. External
clients should send the token as:

```http
Authorization: Bearer svnhub_app_...
```

Personal token metadata is stored in `api-tokens.json`; only token hashes are
stored, and the plain token is shown once after creation. Repository permissions
are evaluated for the token owner.

Browser-based MCP clients running on loopback origins such as
`http://127.0.0.1:1235` or `http://localhost:1235` are allowed automatically.
For a UI hosted on another machine or hostname, add its exact origin (scheme,
host, and port, without a path) to `SvnHub:McpAllowedOrigins`. Docker deployments
can set one origin through `SVNHUB_MCP_ALLOWED_ORIGIN`; additional origins can be
configured as `SvnHub__McpAllowedOrigins__1`, `__2`, and so on.

## Jenkins connections

SvnHub owners can add and manage servers under **Administration → Jenkins**. Enter the Jenkins base URL (including any path prefix), username and [API token](https://www.jenkins.io/doc/book/system-administration/authenticating-scripted-clients/). Use HTTPS and a Jenkins account with `Overall/Read`.

**Test connection** verifies the authenticated username and read access to the Jenkins API from the SvnHub host. It does not follow redirects, save settings or trigger builds. Select **Save connection** to persist the connection. Leave the token blank to reuse it for the same URL and username.

SvnHub protects each token with ASP.NET Core Data Protection. Restrict access to the data directory and back up `config.json` and `data-protection-keys/` together. If you lose the keys, enter new tokens for the saved connections.

### Bulk link existing Jenkins projects

Owners can select a saved server under **Administration → Jenkins → Bulk link projects**. Choose **Find matches** to search all visible folders, or enter a folder path such as `Team/Hardware` to include just that subtree. SvnHub reads the folder listings and SVN configurations without requesting build history or traversing individual jobs inside Multibranch projects.

Review the repository and checkout paths for each match. All configured SVN sources must resolve to the same available repository using the SVN base URL or a configured alias. If Jenkins uses a different hostname, check the aliases in **Server settings**. Projects with unknown sources, ambiguous matches, existing links or inaccessible configurations cannot be selected.

Filter the results and use the header checkbox to select visible matches. Selections survive filter changes. **Link selected** rechecks the selected sources, skips changed repository matches and records the new links in SvnHub. It makes no changes in Jenkins and starts no builds. Individual links can be removed on the repository's **CI** tab.

### Repository CI

Anyone with read access to the repository root can see the **CI** tab, build indicator, results and artifact links for linked projects. Access to a subfolder alone does not grant access to this repository-wide view. Jenkins checks the visitor's own permissions when they follow a link or download artifacts.

Owners can delegate CI management under **Administration → Users → Administrative roles**. Grant `repo.ci` to a trusted user to view builds, scan, create, configure, link and unlink projects in repositories they administer. Direct, group and inherited repository admin grants apply as for `repo.hooks`. Owners retain access to all repositories. Only Owners can grant or revoke `repo.ci`, manage Jenkins connections and API tokens, or link projects in bulk.

CI actions use the shared Jenkins account. Its permissions determine which folders, templates, empty projects and SVN credential names and IDs are available. Grant the account access only to Jenkins resources intended for these users. Choose **Add project** to link multiple projects across Jenkins servers.

The **CI** tab shows the latest build status for `trunk` or the branch or tag you are browsing. This always describes the latest build, even when viewing an older SVN revision. Hover over the tab or focus it to see the branch, projects, build numbers and when Jenkins scheduled each build in your local time. A failed build takes priority across matching projects. A dash means there is no matching job or build, and a question mark means the status is unavailable. The indicator loads once per page without blocking the file browser.

In **Repositories**, the **CI** link next to a linked repository shows the latest `trunk` status. Hover or focus for the same build details, or follow the link to the repository's CI page. Each visible indicator loads once per page visit, with up to three repositories loading at a time. Rows scrolled out of view before loading starts leave the queue. SvnHub limits background checks to four concurrent Jenkins projects per server process across all users. There is no periodic polling or status cache.

- **Link existing → Link** connects a job whose configured SVN sources all point to this repository, including its branches and tags. SvnHub checks the SVN base URL and configured aliases. It reads Freestyle locations from the Jenkins API and needs access to `config.xml` for Pipeline and Multibranch projects. Jobs with unknown sources, including checkouts defined only in scripts, are hidden. Linking starts no builds. SvnHub rechecks the source before showing results or requesting a scan. If a project changes repositories, you can still unlink it.
- **Link existing → Set up SVN** is available for Multibranch Pipelines with no sources and no branch jobs. Review the URL, SVN credentials and branch patterns. **Add SVN source and link** updates that project in Jenkins and requires permission to configure it. SvnHub preserves the pipeline's build settings and triggers. Enabled projects scan immediately and may start builds. Disabled projects stay disabled.
- **Copy project** uses a readable Multibranch Pipeline with exactly one Subversion source on the same Jenkins server. SvnHub replaces the SVN URL and source ID. You can keep or replace the credential ID or choose anonymous access. Review inherited triggers, notifications, branch filters and plugin settings before copying. Shared pipeline scripts work through the template's existing configuration. Disabled projects stay disabled.
- **New pipeline** creates a standard Multibranch Pipeline. Jenkins checks each matching path for a `Jenkinsfile` independently. Scans run on creation and every 15 minutes.

For **New pipeline** and **Set up SVN**, **Include branches** starts with the [Subversion plugin default](https://github.com/jenkinsci/subversion-plugin/blob/master/src/main/java/jenkins/scm/impl/subversion/SubversionSCMSource.java#L770) `trunk,branches/*,tags/*,sandbox/*`. Edit the comma-separated patterns before submitting to limit the first scan. **Copy project** keeps the original filters.

**SVN credentials** lists names and IDs from the [Jenkins Subversion picker](https://github.com/jenkinsci/subversion-plugin/blob/master/src/main/java/jenkins/scm/impl/subversion/SubversionSCMSource.java#L790) for the checkout URL and destination folder or existing project. Passwords and private keys stay in Jenkins. If the list is empty or unavailable, enter the Jenkins credential ID manually. The plugin may restrict listing at the Jenkins root. When copying across folders, check that the destination can use the inherited ID.

For creation, install [Subversion](https://plugins.jenkins.io/subversion/) and [Pipeline: Multibranch](https://plugins.jenkins.io/workflow-multibranch/) and grant the Jenkins account read, create and build access in the destination folder. Check who can commit build scripts. The controller and agents must be able to reach the displayed checkout URL. For private SVN, use HTTPS and a Jenkins credential with SVN read access available in that folder.

**Refresh** loads the latest build per job or branch. For builds with archived artifacts, **Download ZIP** downloads all files with their folder structure and **Browse in Jenkins** opens the artifact root for that build. Revision links appear when Jenkins reports SVN revisions for this repository. **Scan now** requests a Multibranch scan. **Unlink** removes only the selected association in SvnHub. The Jenkins project, its builds and scheduled triggers remain in place.

## SOLIDWORKS preview

Open a `.SLDPRT` part or `.SLDASM` assembly in **Files**. Left-drag to pan, right-drag over the model to orbit around that point, and scroll to zoom. **Reset view** frames the visible objects.

Click an object in the scene or its name in the **Parts** or **Bodies** tree. Choose **Hide** or **Isolate** for the selection, or use the checkboxes to toggle individual objects and groups. **Show all** restores the initial set of objects. Click the background or press **Esc** to clear the selection. These actions only affect the current preview.

SvnHub reads the saved mesh and appearances from `Contents/DisplayLists` at the selected revision. The preview uses embedded assembly placements and checks component visibility when the most recent configuration is available. It never opens referenced files or rebuilds the CAD model. Saved graphics can be incomplete or out of date. Files without a supported mesh still have their usual download action.

The viewer uses the first stored appearance in each display state map. It approximates the saved surface properties with physically based materials, studio lighting and reflections generated in the browser. External textures and custom shaders are unsupported. If the [reader](src/SvnHub.Web/Support/Solidworks/README.md) encounters unknown appearance data, the preview keeps the mesh and warns that colours may differ.

## Altium PCB preview

Open a `.PcbDoc` and select **3D** to load the assembly from the displayed SVN revision. Left-click to select, left-drag to pan and scroll to zoom. Right-drag on the board or a component to orbit around the point under the cursor. **Top**, **Bottom** and **Reset view** frame the board. Switch back to **2D** to inspect the layout.

The 3D view uses the board outline, drills, layer-stack thickness, artwork for both sides, extruded bodies and embedded STEP models. It applies saved colours and opacity and uses STEP surface finishes where available. A status message lists unresolved bodies.

Close-ups rasterize the visible area from vector artwork. The surface normal map uses outer copper and solder-mask thickness from the stack when available. Exposed pads, mask and silkscreen have distinct reflective finishes.

A procedural studio supplies the background and environment reflections. Height maps captured from both sides of the assembly attenuate ambient light and reflections near opaque components.

## Altium viewer backlog

- Open a `.PrjPcb` as a project. List its referenced documents, switch the active schematic or board in one viewer, and open other file types through their existing previews. Keep navigation within the selected SVN revision and the user's read permissions.
- Select a PCB track to inspect its net, layer and width. Highlight that net's copper tracks, arcs, vias and pads across layers and keep the selection when flipping the board.
- Show the schematic and board side by side. Selecting a track or pad should locate its wires and pins on the relevant sheets. Selecting a schematic pin should locate its board pad. Use component identity and pin mapping to verify matches, support multiple sheets and component parts, and keep the current zoom when inspecting large power nets.
- Resolve external component models from SVN libraries and export studio-lit still images.

## Runtime Data

Keep SvnHub runtime data outside the Git checkout. The data directory contains:

- `config.json`
- `data-protection-keys/`
- `users.json`
- `repos.json`
- `groups.json`
- `permissions.json`
- `api-tokens.json`
- `audit.json`
- `authz`
- `htpasswd`

Do not commit `deploy/docker/.env`, generated auth files, or repository contents.

## Deployment Templates

Additional templates are in `deploy/`:

- `deploy/apache/` - host Apache reverse proxy examples.
- `deploy/systemd/` - service unit examples.
- `deploy/sudoers/` - restricted sudo example.
