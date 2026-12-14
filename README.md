# SQL Server Replicator

A Windows desktop app that makes SQL Server replication easy to set up and keep an eye on,
for many servers and databases from one place.

SQL Server's own replication is powerful, but setting it up means a long chain of system stored
procedures, agent jobs and security settings. A mistake usually shows up much later as a
cryptic agent error. SQL Server Replicator turns that into short guided wizards. It checks your
servers before anything runs, shows you the exact T-SQL it will execute, and then gives you one
dashboard for everything you have replicated.

> **Status: milestone 1 (version 0.1).** Transactional and snapshot replication on native SQL
> Server replication. Merge, peer-to-peer and a custom sync engine for Express and Azure SQL
> Database sources are planned; see [docs/ROADMAP.md](docs/ROADMAP.md).

## What you can do

| Area | What it does |
| --- | --- |
| **Servers** | Register any number of SQL Server instances (Windows, SQL login or Microsoft Entra ID sign-in). The app reads each server's version, edition, SQL Server Agent status and replication role, and explains what that server can and can't do. |
| **Dashboard** | Health of every publication and subscription across all servers on one page, with problems listed first in plain language. It refreshes automatically (every 30 seconds by default). |
| **Set up distribution** | Turns a server into its own distributor in one wizard. It suggests a snapshot folder and creates the database master key that SQL Server recommends. |
| **New publication** | Pick a database, a replication type (transactional or snapshot) and the tables. Tables that can't be used are shown with the reason, for example "transactional replication needs a primary key". |
| **New subscription** | Send one publication to one or many subscribers, as push or pull, creating the destination databases if needed. |
| **Replicate databases** | The bulk wizard: replicate several databases to one or more servers in a single run, with destination names from a pattern such as `{Database}_Copy`. |
| **Day-to-day actions** | Start or pause synchronization, start or stop the Log Reader Agent, generate a new snapshot, reinitialize a subscriber, and remove subscriptions or publications cleanly. |
| **Activity** | Every action the app ran, with its full log, kept on this computer. |

Every wizard ends with a **Review** page that shows the exact T-SQL, step by step, before
anything changes. You can copy it, or save it as a SQLCMD script to run yourself or keep for change
control. Passwords are never shown: in the preview they appear as `********`, and in a saved script
they become SQLCMD variables you fill in when you run it. **Apply** runs the steps one at a time
with live progress, and you can stop between steps.

## Requirements

**To run the app**

- Windows 10 or 11 (x64).
- The [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

**Servers**

| Server | Publisher / distributor | Subscriber |
| --- | --- | --- |
| SQL Server 2016, 2017, 2019, 2022, 2025: Enterprise, Standard, Developer | Yes | Push and pull |
| SQL Server Express | No (SQL Server limitation) | Push only |
| Azure SQL Managed Instance | Transactional and snapshot | Push and pull |
| Azure SQL Database | No (SQL Server limitation) | Push only |

- SQL Server Agent must be running on the distributor, and on the subscriber for pull
  subscriptions. The app checks this and tells you if it isn't.
- The account you connect with needs `sysadmin` to set up distribution, and `db_owner` on the
  databases you publish or subscribe to. The checks before each wizard tell you what's missing.
- Register servers by their real name (`@@SERVERNAME`), not an IP address or alias, because
  replication refuses aliases. The app warns you when the name doesn't match.

## Build

You need the .NET 10 SDK. The WPF app only runs on Windows, but the whole solution also builds on
Linux and macOS (useful for CI).

```bash
dotnet build
```

Run the app (Windows):

```bash
dotnet run --project src/SqlServerReplicator.App
```

Make a self-contained build to copy to another machine:

```bash
dotnet publish src/SqlServerReplicator.App -c Release -r win-x64 --self-contained
```

## Tests

```bash
dotnet test --project tests/SqlServerReplicator.Tests
```

The unit tests need nothing else. The **integration tests** set up real replication end to end:
distribution, transactional, snapshot, merge, peer-to-peer, pull and bulk replication, a remote
distributor, the monitor, agent control, reinitialization and removal. They run only when you point them at a SQL Server you don't mind
changing. Otherwise they are skipped.

| Variable | Meaning |
| --- | --- |
| `REPLICATOR_TEST_SQL_SERVER` | Server to test against, for example `localhost`. Use a disposable or developer instance with SQL Server Agent running. |
| `REPLICATOR_TEST_SQL_USER` | SQL login with `sysadmin`. Leave it unset to use Windows authentication. |
| `REPLICATOR_TEST_SQL_PASSWORD` | Password for that login. |
| `REPLICATOR_TEST_SQL_SERVER2` | Optional second server, for the remote distributor test. It must not have distribution set up, must accept the same login, and both servers must reach each other by their `@@SERVERNAME`. The test publishes on it through the first server's distributor, then disconnects it again. |

The tests configure the server as its own distributor if it isn't one yet. They create
databases named `ReplTest_*` and remove them, with their agent jobs, when they finish. To run
only the integration tests:

```bash
dotnet test --project tests/SqlServerReplicator.Tests -- --filter-namespace "SqlServerReplicator.Tests.Integration"
```

The .NET 10 SDK runs tests on Microsoft.Testing.Platform (switched on in `global.json`), which is
why the test project is passed with `--project`.

## Where your data lives

Everything stays on this computer, in `%LOCALAPPDATA%\SQLServerReplicator\replicator.db`
(SQLite): the servers you registered, the activity log and your settings. Passwords are encrypted
with Windows DPAPI for your Windows account, so the file is useless on another machine or account.
**Settings → Open data folder** takes you there.

## Project layout

```
src/
  SqlServerReplicator.Core       Rules and T-SQL script builders. No UI and no database access.
  SqlServerReplicator.SqlServer  Talks to SQL Server: inspect servers, run scripts, monitor.
  SqlServerReplicator.Storage    Local SQLite store, with DPAPI-encrypted passwords.
  SqlServerReplicator.App        WPF app (WPF-UI Fluent design, MVVM).
tests/
  SqlServerReplicator.Tests      Unit tests, plus integration tests against a real server.
docs/
  ARCHITECTURE.md                How it fits together and why.
  ROADMAP.md                     What comes next.
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the design.
