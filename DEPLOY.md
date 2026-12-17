# Deployment Guide

## Overview

This project targets Windows deployment:

* `LanAdmin.Server` runs as a Windows Service on an always-on machine in the LAN.
* `LanAdmin.Console` is a WPF desktop client for administrators.
* `LanAgent` runs as a Windows Service on each managed endpoint.

Requirements:

* Windows 10 or Windows 11
* `.NET 8 SDK` for build and publish
* `Inno Setup` for generating installer `.exe` packages

Current installer shape:

* `LanAdminServerSetup.exe`: installs `Server` and bundled `Console`
* `LanAgentSetup.exe`: installs `LanAgent`

After `LanAdminServerSetup.exe` finishes, it also exports a configured agent package under the server install directory:

* `C:\Program Files\LanAdmin\agent-package\LanAgentSetup.exe`

`Server` and `Agent` packaging are independent. `LanAgent` uses the packaged `Bootstrap:ServerBaseUrl` directly. There is no UDP discovery and no `runtime.json` cache.

## Publish

Publish individual components:

```powershell
.\scripts\publish-server.ps1
.\scripts\publish-console.ps1
.\scripts\publish-agent.ps1
.\scripts\publish-setup-worker.ps1
```

Publish all artifacts:

```powershell
.\scripts\publish-all.ps1 `
  -ServerListenUrl "http://0.0.0.0:5000" `
  -ServerBaseUrl "http://192.168.1.10:5000"
```

Default publish output:

* `artifacts\server`
* `artifacts\console`
* `artifacts\agent`
* `artifacts\setup-worker`

## Build Installers

Build the server installer:

```powershell
.\scripts\build-inno-server.ps1 `
  -ServerListenUrl "http://0.0.0.0:5000" `
  -ServerBaseUrl "http://192.168.1.10:5000"
```

This command now also builds a generic `LanAgentSetup.exe` first so the server installer can export a configured agent package after installation.

Build the agent installer:

```powershell
.\scripts\build-inno-agent.ps1 `
  -Version "1.2.6" `
  -ServerBaseUrl "http://192.168.1.10:5000"
```

If `-ServerBaseUrl` is omitted when building or publishing the agent, it defaults to `http://127.0.0.1:5000`.

Generated installer output:

* `artifacts\installer\LanAdminServerSetup.exe`
* `artifacts\installer\LanAgentSetup.exe`

Current defaults:

* all installers are `self-contained`
* default runtime is `win-x64`
* target machines do not need a preinstalled `.NET 8 Runtime`
* overwrite upgrade is supported for both installers

## Recommended Deployment Flow

1. Build `LanAdminServerSetup.exe` with the correct LAN-facing `ServerBaseUrl`.
2. Install `LanAdminServerSetup.exe` on the server machine.
3. After setup completes, collect the generated files from `C:\Program Files\LanAdmin\agent-package`.
4. Confirm the `LanAdminServer` service is running.
5. Distribute the generated `LanAgentSetup.exe` to endpoint machines and run it directly.
6. Open `LanAdmin.Console` and verify devices appear online.

## Server Install Flow

Run `LanAdminServerSetup.exe` on the server machine.

During setup, the installer asks for:

* `Server listen URL`
* `Console server base URL`
* `Database path`
* `Offline threshold (seconds)`

The installer then:

* copies `Server`, `Console`, and `SetupWorker`
* writes configuration into `server\appsettings.json` and `console\appsettings.json`
* exports `agent-package\LanAgentSetup.exe` with the configured `ServerBaseUrl` embedded into the installer
* registers or updates the `LanAdminServer` Windows Service
* starts the `LanAdminServer` service

Default install directory:

* `C:\Program Files\LanAdmin`

Installed subdirectories:

* `server\`
* `console\`
* `tools\`

## Agent Install Flow

Run `LanAgentSetup.exe` on the endpoint machine.

If the installer contains an embedded bootstrap payload, it writes that `ServerBaseUrl` into the local `appsettings.json` before the service starts.

The installer:

* installs files into `C:\Program Files\LanAdmin\Agent`
* registers or updates the `LanAgent` Windows Service
* starts the `LanAgent` service

At runtime, `LanAgent` does this:

1. reads `Bootstrap:ServerBaseUrl` from its packaged `appsettings.json`
2. calls `GET /api/bootstrap/agent`
3. connects to the returned WebSocket URL
4. sends `register` and periodic `heartbeat` messages

There is no UDP broadcast discovery and no runtime address cache file.

## Remote Agent Upgrade

Remote upgrade uses the same `LanAgentSetup.exe` installer as a normal installation.

1. Build a package with a version greater than the version reported by existing agents.
2. Open `LanAdmin.Console` and upload the installer in the `Agent Upgrade` section.
3. Select one or more devices and request the update.
4. Online agents start immediately. Offline agents retain a pending task and start after reconnecting.
5. The agent downloads the package under `%ProgramData%\LanAdmin\Agent\updates`, verifies its SHA-256, and starts the installer silently.
6. The installer stops and replaces the service files while preserving the existing Agent `appsettings.json`.
7. After restart, the new Agent reports `Succeeded` or `Failed` to the server.

Server-side release metadata, packages, and assignment state are stored under `server\agent-updates`.
The upload endpoint accepts packages up to 500 MB. The console previews the version and uploads only the installer. The server derives the release version from the uploaded file and ignores any version query parameter from older consoles. It also checks previously stored packages for inconsistent metadata. Replacing the package supersedes unfinished assignments.

Offline devices wait for reconnection. Agents older than 1.1 require a manual upgrade. Online devices have five minutes to respond and each active stage has thirty minutes to report progress. Retry a failed, timed out or superseded assignment from the task list to send the current release. Registration and heartbeat versions confirm completion after restart.

The current implementation verifies transport size and SHA-256 integrity. Before exposing LanAdmin outside a trusted LAN, add API authentication, HTTPS, and Authenticode or another package-signature verification mechanism.

## Print Audit

The Agent scans queues as a Windows service and also launches a collector in each active Windows user session, including RDP sessions. Session collectors see printer connections available to the signed-in user. They send queue observations to the service, which merges observations of the same job and uploads the audit record.

The Agent also reads completion event 307 from the local `Microsoft-Windows-PrintService/Operational` log. It attempts to enable this log at service startup and continues using queue scans if the log is unavailable. The first event read starts at service startup. Subsequent starts resume from the saved position while events remain in the Windows log.

Event 307 captures short jobs and jobs in redirected queues when the Windows instance running the Agent logs the event. Queue observations supply additional driver settings when they match the event. If a redirection product exposes neither a Windows queue nor a completion event in the virtual desktop, collect on the Windows endpoint or print server that processes the job. The Agent log reports which sessions connected, how many queues each session sees, and any queue access failures.

Print audit records report:

* printer and Windows user
* document name reported by the Windows print job
* submitted/completed time
* total and printed pages
* copies and simplex/duplex mode when available
* color mode selected by the print job: `Color`, `Monochrome`, or `Unknown`

Event 307 supplies the Windows completion time and page count when available. If there is no matching queue observation, copies default to one, color and duplex are unknown, and the event time is also used for the submission time. Queue scans still infer the outcome for tasks without a matching event.

Color pages are calculated from the print task's selected color mode. The Agent does not inspect document content and cannot determine which individual pages contain color. Document names are collected from the Windows print job metadata and may contain sensitive business information.

Pending audit records and the event read position are stored together in `%ProgramData%\LanAdmin\Agent\print-audit-outbox.json`. The Agent preserves pending records in the previous list format when it upgrades. The Server de-duplicates records by `AuditId`.

### Agent Silent Install

```powershell
LanAgentSetup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

```powershell
Start-Process -FilePath .\LanAgentSetup.exe -Verb RunAs -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -Wait
```

Recommended post-install validation:

```powershell
Get-Service LanAgent
Test-Path 'C:\Program Files\LanAdmin\Agent'
```

## Config Files

### Server

Source template: `src\LanAdmin.Server\appsettings.json`

Published file: `artifacts\server\appsettings.json`

Important fields:

* `Database:Path`: SQLite file location, relative to the service executable directory
* `Agent:OfflineThresholdSeconds`: offline timeout threshold
* `Agent:HeartbeatSeconds`: heartbeat interval returned by `/api/bootstrap/agent`
* `Bootstrap:ServerBaseUrl`: HTTP base URL used by the bundled console and expected by packaged agents
* `Kestrel:Endpoints:Http:Url`: server listen URL
* `FileLogging:Path`: server log file path
* `FileLogging:MinimumLevel`: minimum file log level

### Agent

Source template: `src\LanAgent\appsettings.json`

Published file: `artifacts\agent\appsettings.json`

Important fields:

* `Agent:HeartbeatSeconds`: default heartbeat fallback
* `Bootstrap:ServerBaseUrl`: configured server API base URL
* `Bootstrap:EndpointPath`: bootstrap API path, default `/api/bootstrap/agent`
* `FileLogging:Path`: agent log file path
* `FileLogging:MinimumLevel`: minimum file log level

### Console

Source template: `src\LanAdmin.Console\appsettings.json`

Published file: `artifacts\console\appsettings.json`

Important fields:

* `Console:ServerBaseUrl`: server API base URL

## Logs

Default log files:

* `logs\lanadmin-server.log`
* `logs\lanagent.log`

Paths are resolved relative to the published executable directory.

## Validation Checklist

1. Confirm both services exist in `services.msc`.
2. Confirm the server is listening on the configured port.
3. Confirm `LanAdmin.Console` can reach the configured server API.
4. Confirm the agent log shows a successful bootstrap request and WebSocket connection.
5. Confirm the device appears as `Online` in `LanAdmin.Console`.
6. Stop the agent service and confirm the device transitions to `Offline`.
