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
