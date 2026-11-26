# CoffeeMoon Store Sync

A Windows 11 system-tray utility that publishes approved product copy from a Notion database to a
Naver Smart Store product detail page, then writes the result back to Notion.

Korean documentation is the primary reference: see **[README_KO.md](README_KO.md)** and
**[docs/](docs/)**. This file is a short English overview for developers.

## What it does

1. Polls a Notion data source every 60 seconds for rows where the publish request is ticked and the
   copy has reached the approved editorial state.
2. Claims one row at a time, renders its plain-text copy to safe HTML, and reads the current Naver
   origin product.
3. Backs up the complete product payload, then builds an update that changes
   **only `originProduct.detailContent`** and proves it with a structural deep diff.
4. Sends the update, reads the product back to verify it, and only then marks Notion complete.

## What it deliberately does not do

- No local HTTP server, no inbound port, no webhook, no public domain.
- No Tailscale, VPN, cloud server, or Docker.
- No administrator account for installation or daily use.
- No changes to price, stock, options, images, product name, category, or notices — a deep-diff
  guard aborts the update if any of those would change.
- No start before Windows sign-in. The app launches silently *after* the configured user signs in.
  While the PC is off, Notion requests simply stay queued.

## Architecture

| Project | Target | Contents |
| --- | --- | --- |
| `CoffeeMoon.StoreSync.Core` | `net10.0` | Domain logic: HTML rendering and sanitizing, content hashing, JSON deep diff, managed-region composition, Notion schema and query building, error classification, backoff, the sync orchestrator. No I/O. |
| `CoffeeMoon.StoreSync.Infrastructure` | `net10.0-windows` | Notion and Naver HTTP clients, DPAPI secret store, SQLite operation journal, backups, templates, public-IP discovery, startup registry, logging. |
| `CoffeeMoon.StoreSync.App` | `net10.0-windows` | WPF tray application: five-step setup wizard, status dashboard, property mapping, diff preview, history, backup and restore. |
| `CoffeeMoon.StoreSync.Tests` | `net10.0-windows` | 250 unit and integration tests. Integration tests drive the real API clients against an in-process `HttpMessageHandler`, so no socket is opened and no credential is required. |

## Build

Requires the .NET 10 SDK on Windows.

```bash
dotnet restore CoffeeMoon.StoreSync.sln
dotnet format CoffeeMoon.StoreSync.sln --verify-no-changes
dotnet build CoffeeMoon.StoreSync.sln -c Release
dotnet test  CoffeeMoon.StoreSync.sln -c Release
```

Produce a self-contained build:

```bash
dotnet publish src/CoffeeMoon.StoreSync.App/CoffeeMoon.StoreSync.App.csproj \
  -c Release -r win-x64 --self-contained true -o artifacts/publish
```

Build the installer (requires [Inno Setup 6](https://jrsoftware.org/isdl.php)):

```bash
iscc /DAppVersion=0.1.0 /DSourceDir=..\artifacts\publish installer\CoffeeMoon.StoreSync.iss
```

## Safety model

The publish path is ordered so that each step protects the next:

```
read live product ─▶ back it up ─▶ build proposal from that same read
      │
      ├─▶ managed-region check: preserved prefix/suffix must still match their stored SHA-256
      ├─▶ deep diff: abort unless originProduct.detailContent is the only difference
      ├─▶ journal the intent (durable) before the request leaves the process
      ├─▶ PUT
      └─▶ read back and verify ─▶ only then write "완료" to Notion
```

Dry-run mode is **enabled by default** and runs every step except the PUT.

If the process dies between journalling and the response, recovery reads the product back to
determine the outcome. It never re-sends the update.

## Credentials

Notion and Naver credentials are encrypted with Windows DPAPI at `CurrentUser` scope and stored in
`%LOCALAPPDATA%\CoffeeMoon\StoreSync\credentials.dat`. They are never written to settings, logs,
crash reports, or test fixtures, and are redacted from any logged API response.

Naver requires the caller's public IPv4 address to be registered in the API Center. The app reports
that address, refuses to report a private or CGNAT (`100.64.0.0/10`) address, and stops all
publishing with a clear Korean message on `GW.IP_NOT_ALLOWED` until a manual connection test
succeeds.

## Security reporting

See [SECURITY.md](SECURITY.md).
