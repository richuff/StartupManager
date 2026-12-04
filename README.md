English | [简体中文](README.zh-CN.md)

# StartupManager

A Windows startup-item and execution-queue manager. Built with native **C# / .NET 10 + WPF** and
zero third-party dependencies, it ships a **GUI**, a **CLI**, and an **MCP server** for LLM clients.

## Features

### Startup item management

- List all startup items on the machine (unified view across multiple locations)
- Enable / disable / delete existing startup items
- Add new startup items to a chosen location
- Show each program's real icon and a colored status badge
- Click column headers to sort (click again to toggle direction, with an arrow indicator)

### Delayed launch

Manage programs that should start "N seconds after login" so boot load is staggered:

- The delay counts from login time; **items do not accumulate delays**
- Optionally start the delay launcher automatically at login
- "Launch once now" for testing

### Execution queue

Group multiple programs and start them one by one with per-item delays:

- Multiple queues with persistent configuration
- **Drag rows to reorder**, or use the context menu to move up/down
- A live timeline shows each step's status (pending / waiting / starting / started / failed)
- **Failures show a dialog with the specific reason** (missing file / access denied / no associated program + Win32 error code); failed steps are marked red in the timeline, a persistent error summary is shown after the run, and the MCP/CLI side writes diagnostics to stderr
- Automatically deduplicate by executable path so the same program cannot appear twice in a queue
- Right-click "Edit…" to change the name, command, delay, and enabled state
- Watch for disk changes so external edits (for example, writes from MCP) refresh automatically

## Covered startup locations

| Location | Enum value | Requires |
| --- | --- | --- |
| Registry: current user Run | `CurrentUserRun` | Normal user |
| Registry: local machine Run | `LocalMachineRun` | **Administrator** |
| Registry: current user RunOnce | `CurrentUserRunOnce` | Normal user |
| Registry: local machine RunOnce | `LocalMachineRunOnce` | **Administrator** |
| Startup folder: current user | `StartupFolder` | Normal user |
| Startup folder: all users | `CommonStartupFolder` | **Administrator** |
| Delayed launch (managed by this tool) | `Delayed` | Normal user |

> Disabling a Run item moves it to a sibling `StartupManagerDisabled` subkey, so the command is preserved and can be restored.
> Disabling a startup-folder item moves its shortcut to `%LocalAppData%\StartupManager\Disabled\<location>`, which is also reversible.
> **Items must be moved out of the startup folder itself**: at login Windows "opens" every entry in the
> startup folder, so a renamed `.lnk.disabled` file or an `.sm-disabled` subdirectory still causes an
> Explorer window to pop up on every boot. RunOnce is one-shot, so disabling it deletes the value.

## Architecture

```
StartupManager.slnx
├── src/StartupManager.Core      Core library (models + providers + services), no NuGet dependencies
├── src/StartupManager.Cli       CLI (net10.0-windows, no WPF)
├── src/StartupManager.Gui       WPF GUI (WinExe)
└── src/StartupManager.Mcp       MCP server (stdio, for LLM clients)
```

The core library uses only the BCL plus P/Invoke:

- Registry: `Microsoft.Win32.Registry`
- Startup-folder shortcuts: COM `IShellLink` / `IPersistFile` (STA thread)
- Icon extraction: `SHGetFileInfo` (no `System.Drawing.Common`, with caching)
- Process identity diagnostics: `GetTokenInformation` (integrity level / UAC elevation type)

## Build

```powershell
dotnet build StartupManager.slnx -c Release
```

## Package and publish

```powershell
powershell -ExecutionPolicy Bypass -File .\publish.ps1
```

The default output is `D:\StartupManager` and **includes the .NET runtime**, so the target machine
needs no additional dependencies.

| Parameter | Default | Description |
| --- | --- | --- |
| `-OutputDir` | `D:\StartupManager` | Publish target directory |
| `-SingleFile` | off | Single-file mode (not recommended for MCP child processes) |
| `-NoClean` | off | Keep existing files in the target directory |
| `-SkipTests` | off | Skip the startup smoke test |

> The script runs `dotnet clean` before every publish to avoid leaving stale binaries from
> incremental builds.

## Register as a startup app

```powershell
# Register (writes HKCU\...\Run; no administrator required)
powershell -ExecutionPolicy Bypass -File .\register-startup.ps1

# Remove
powershell -ExecutionPolicy Bypass -File .\register-startup.ps1 -Remove
```

The script also corrects the delayed launcher's (`--delayed-launch`) path to the current publish
location so it does not point at a deleted output directory.

## MCP server (LLM integration)

`src/StartupManager.Mcp` exposes the core capabilities as a standard **MCP (Model Context Protocol)**
server over **JSON-RPC 2.0 on stdio**, with zero third-party dependencies. Any MCP-capable client can
connect.

### Run

```powershell
StartupManager.Mcp.exe                    # use the default %LocalAppData% queue store
StartupManager.Mcp.exe --store <path>     # use a specific queue store
StartupManager.Mcp.exe --direct-write     # overwrite directly instead of using a temp file
StartupManager.Mcp.exe --whoami           # print process identity (user / integrity level)
StartupManager.Mcp.exe --version          # print the version
```

stdout carries only protocol frames (one JSON object per line); diagnostics go to stderr.

### Protocol capabilities

**Version negotiation**: the server supports multiple MCP versions and echoes the client's request:

| Client request | Response |
| --- | --- |
| `2024-11-05` | `2024-11-05` |
| `2025-03-26` | `2025-03-26` |
| `2025-06-18` | `2025-06-18` |
| `2025-11-25` | `2025-11-25` |
| Other valid `YYYY-MM-DD` (for example, a future 2026 version) | Echoed as-is |
| Unrecognized / omitted | Falls back to `2025-06-18` / `2024-11-05` |

Supported methods:

- `initialize` / `notifications/initialized` / `ping`
- `tools/list` / `tools/call`
- `resources/list` / `resources/templates/list` / `prompts/list` (empty lists for newer clients to probe)

### Tools (18)

| Tool | Purpose |
| --- | --- |
| `list_startup_entries` | List all startup items |
| `get_startup_entry` | Get one startup item (by id or name+location) |
| `add_startup_entry` | Add a startup item (with a location) |
| `remove_startup_entry` | Remove a startup item |
| `set_startup_enabled` | Enable / disable a startup item |
| `set_startup_delay` | Set the delayed-launch seconds |
| `startup_stats` | Statistics (total / enabled / disabled / delayed / uptime) |
| `delayed_status` | Delay launcher autostart state + delayed items |
| `set_delayed_self_starter` | Toggle "start the delay launcher at login" |
| `launch_delayed_now` | Launch all delayed items now (test) |
| `list_queues` | List execution queues |
| `add_queue` | Create a queue |
| `rename_queue` | Rename a queue |
| `remove_queue` | Delete a queue |
| `add_queue_item` | Add an app to a queue (deduplicated by exe) |
| `update_queue_item` | Update a queue item's enabled state / delay |
| `remove_queue_item` | Remove an app from a queue |
| `start_queue` | Start a queue and return the execution plan |

### Client configuration example

Replace `<INSTALL_DIR>` with the actual install directory. You can also use "Settings → MCP
service…" in the main app to copy a generated configuration with the correct path.

```json
{
  "mcpServers": {
    "startup-manager": {
      "command": "<INSTALL_DIR>\\StartupManager.Mcp.exe",
      "args": []
    }
  }
}
```

## Data locations

| Content | Path |
| --- | --- |
| Execution queues | `%LOCALAPPDATA%\StartupManager\Queues\queues.json` |
| Delayed-launch manifest | `%LOCALAPPDATA%\StartupManager\Delayed\manifest.json` |

Write strategy: by default a temporary file is created in `%TEMP%` and atomically replaced; on
failure it falls back to in-place overwrite. Failures include the **exception type and Win32 error
code** (`5` = permission, `32/33` = in use) and never silently lose data.

## UI

- Left icon navigation: Startup items / Delayed items / Execution queues
- Top bar shows the app icon; menus: Edit / Settings (MCP service, open data directory) / About
- Lists support header sorting, context-menu actions, and drag-to-reorder queue items
- Add, About, MCP, and other dialogs use an Electron-style look (borderless rounded corners + shadow)
- **The window close button minimizes to the system tray** instead of exiting; double-click the tray
  icon or right-click "Show main window" to restore. To exit, use the tray menu's "Exit" or
  "Edit → Exit". (If the tray is unavailable, the close button exits normally to avoid leaving an
  unrestorable background process.)

## Permissions and signing

- Modifying `HKCU` and the user startup folder **does not require administrator rights**; `HKLM` and the common startup folder do.
- Unsigned executables show "Unknown publisher". A code-signing certificate is required to remove the warning:

```powershell
# Self-signed (local machine only)
powershell -ExecutionPolicy Bypass -File .\sign.ps1 -SelfSigned -TrustCert

# Production certificate (for distribution)
powershell -ExecutionPolicy Bypass -File .\sign.ps1 -PfxPath <cert.pfx> -PfxPassword <pwd>
```

- The process must run at **medium integrity** to write user directories. If started at low integrity
  (for example, inside some sandboxes), writes fail with `Win32=5`. Use `--whoami` to check the
  current process integrity level.

## Scope (not included in this release)

Scheduled tasks, system services, and driver-level autostart are "full edition" features and are not
implemented here. To add them, implement a new `IStartupProvider` in `StartupService` (scheduled
tasks require the COM `TaskScheduler`, services require `ServiceController`; restore the relevant
packages before extending).

See [DEPLOY.md](DEPLOY.md) for details.
