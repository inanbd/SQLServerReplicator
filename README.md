# SQL Server Replicator

A Windows desktop app that makes SQL Server replication easy to set up and keep an eye on,
for many servers and databases from one place.

SQL Server's own replication is powerful, but setting it up means a long chain of system stored
procedures, agent jobs and security settings. A mistake usually shows up much later as a
cryptic agent error. SQL Server Replicator turns that into short guided wizards. It checks your
servers before anything runs, shows you the exact T-SQL it will execute, and then gives you one
dashboard for everything you have replicated.

> **Status: milestone 3 (version 0.3).** Transactional, snapshot, merge and peer-to-peer
> replication on native SQL Server replication, with remote distributors, detailed monitoring
> and alerts, plus the **Sync Engine**: one-way and two-way sync built on Change Tracking, which
> also works for Express and Azure SQL Database sources. See [docs/ROADMAP.md](docs/ROADMAP.md).

## What you can do

| Area | What it does |
| --- | --- |
| **Servers** | Register any number of SQL Server instances (Windows, SQL login or Microsoft Entra ID sign-in). The app reads each server's version, edition, SQL Server Agent status and replication role, and explains what that server can and can't do. |
| **Dashboard** | Health of every publication and subscription across all servers on one page, with problems listed first in plain language. It refreshes automatically (every 30 seconds by default). |
| **Set up distribution** | Turns a server into its own distributor, or connects it to a distributor on another server that several publishers share. It suggests a snapshot folder, creates the database master key that SQL Server recommends, and checks the distributor's version and administrative password before anything changes. |
| **New publication** | Pick a database, a replication type (transactional, snapshot or merge) and the tables, with optional row and column filters. Tables that can't be used are shown with the reason, for example "transactional replication needs a primary key". For merge, choose who wins conflicts and how long subscribers may stay offline. |
| **Change publication** | Add or remove tables and change row and column filters of a publication that is already running, without recreating it. |
| **Peer-to-peer** | Keep the same tables in sync on several servers, with changes allowed on every one. The wizard copies the data to new nodes from a backup it makes and restores for you, sets the node IDs, and asks how conflicts are handled. Add nodes later, or remove one. |
| **New subscription** | Send one publication to one or many subscribers, as push or pull, creating the destination databases if needed. |
| **Replicate databases** | The bulk wizard: replicate several databases to one or more servers in a single run, with destination names from a pattern such as `{Database}_Copy`. Choose continuous copies, scheduled full copies or the Sync Engine; a source that can't publish gets the Sync Engine automatically. |
| **Sync Engine** | Keeps tables in sync without a distributor or SQL Server Agent, so it works with every edition, Express and Azure SQL Database included. **One-way** groups keep read-only copies up to date, with optional row and column filters. **Two-way** groups let the source and every destination change the data; you choose who wins when the same row changes in two places, and each destination gets its own range of identity values. Changes are found with SQL Server Change Tracking and copied every few seconds to once a day. |
| **Sync Agent** | A Windows service on this computer that runs the sync groups, also while the app is closed. The app installs, updates, starts and removes it, with one Windows administrator prompt (Settings → Sync Engine). |
| **Sync page** | Every sync group and destination with its state, the next run, rows copied and the last error. Sync now, pause, copy a destination again, add or remove destinations, and review the rows that lost a two-way conflict. |
| **Monitoring** | For each publication and subscription: the agent's recent history, changes waiting at the distributor, a chart of the delivery delay, merge sessions, and **Measure delay now**, which times each leg of a change's trip with a tracer token. |
| **Conflicts** | For merge: each conflict's winning and losing versions side by side. Keep the winner, or swap in the losing version everywhere. For two-way sync groups: every losing change, with its values, until you dismiss it. |
| **Alerts** | Windows notifications when something starts failing and when it works again, and optional emails through your own mail server. With *Keep watching*, the app checks from the notification area when its window is closed. For alerts that don't need the app at all, a wizard sets up SQL Server Agent and Database Mail to email you on several servers at once. |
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

Peer-to-peer needs Enterprise or Developer edition on every node. Last-writer-wins conflict
handling needs SQL Server 2019 CU13 or later.

The **Sync Engine** works with all of them, as source and as destination: SQL Server 2016 to
2025 in every edition, Express, Azure SQL Database and Azure SQL Managed Instance. It needs
neither a distributor nor SQL Server Agent. Synced tables need a primary key. The Sync Agent runs
on the computer with the app, which must be on to sync.

- SQL Server Agent must be running on the distributor, and on the subscriber for pull
  subscriptions. The app checks this and tells you if it isn't.
- Email alerts from SQL Server need SQL Server Agent on Windows. Alerts from the app work with
  every server.
- Installing the Sync Agent needs a Windows administrator once (one UAC prompt). The agent runs
  as the computer's system account: SQL logins and Microsoft Entra passwords work everywhere,
  and Windows sign-in to another server uses the computer's domain account (`DOMAIN\COMPUTER$`).
  Interactive Microsoft Entra sign-in can't be used by a service.
- For the Sync Engine, the account you connect with needs permission to turn on Change Tracking
  and snapshot isolation at the source (`db_owner` is enough), and to create tables at the
  destinations.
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

The Sync Agent (`src/SqlServerReplicator.Agent`) is built and published with the app into its
`Agent` folder. The app installs the service from there.

## Tests

```bash
dotnet test --project tests/SqlServerReplicator.Tests
```

The unit tests need nothing else. The **integration tests** set up real replication end to end:
distribution, transactional, snapshot, merge, peer-to-peer, pull and bulk replication, changing
live publications, merge conflicts, a remote distributor, the monitor and its details (agent
history, waiting changes, tracer tokens), agent control, reinitialization, removal, and email
alerts from SQL Server. They also run the Sync Engine: one-way and two-way sync, conflicts, and
the Sync Agent running groups in the test process. They run only when you point them at a SQL
Server you don't mind changing. Otherwise they are skipped.

| Variable | Meaning |
| --- | --- |
| `REPLICATOR_TEST_SQL_SERVER` | Server to test against, for example `localhost`. Use a disposable or developer instance with SQL Server Agent running. |
| `REPLICATOR_TEST_SQL_USER` | SQL login with `sysadmin`. Leave it unset to use Windows authentication. |
| `REPLICATOR_TEST_SQL_PASSWORD` | Password for that login. |
| `REPLICATOR_TEST_SQL_SERVER2` | Optional second server, for the remote distributor test and for syncing between two servers. It must not have distribution set up, must accept the same login, and both servers must reach each other by their `@@SERVERNAME`. The test publishes on it through the first server's distributor, then disconnects it again. |

The tests configure the server as its own distributor if it isn't one yet. They create
databases named `ReplTest_*` and remove them, with their agent jobs, when they finish. The
alerts test turns on Database Mail and changes replication alerts and thresholds, then puts
the server's own settings back. To run
only the integration tests:

```bash
dotnet test --project tests/SqlServerReplicator.Tests -- --filter-namespace "SqlServerReplicator.Tests.Integration"
```

The .NET 10 SDK runs tests on Microsoft.Testing.Platform (switched on in `global.json`), which is
why the test project is passed with `--project`.

## Where your data lives

Everything stays on this computer, in `%LOCALAPPDATA%\SQLServerReplicator\replicator.db`
(SQLite): the servers you registered, the activity log and your settings, including the alert
email settings. Passwords, the mail server's included, are encrypted with Windows DPAPI for your
Windows account, so the file is useless on another machine or account.
**Settings → Open data folder** takes you there.

The Sync Agent keeps its own store in `%ProgramData%\SQL Server Replicator\Agent\agent.db`: the
sync groups, the servers they use, where each destination stands and the recent runs. Its copies
of the passwords are encrypted with DPAPI for the system account, and only the system and the
administrators can open the folder. In the databases, the Sync Engine adds a `replicator` schema:
`replicator.sync_state` at each destination records how far it has synced, and
`replicator.sync_conflicts` at the source of a two-way group keeps the losing changes.

## Project layout

```
src/
  SqlServerReplicator.Core       Rules and T-SQL script builders. No UI and no database access.
  SqlServerReplicator.SqlServer  Talks to SQL Server: inspect servers, run scripts, monitor.
  SqlServerReplicator.Storage    Local SQLite store, with DPAPI-encrypted passwords.
  SqlServerReplicator.Sync       The Sync Engine, and the client the app talks to the agent with.
  SqlServerReplicator.Agent      The Sync Agent Windows service: scheduler, store, named pipe.
  SqlServerReplicator.App        WPF app (WPF-UI Fluent design, MVVM).
tests/
  SqlServerReplicator.Tests      Unit tests, plus integration tests against a real server.
docs/
  ARCHITECTURE.md                How it fits together and why.
  ROADMAP.md                     What comes next.
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the design.
