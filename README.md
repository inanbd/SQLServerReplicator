# SQL Server Replicator

A Windows desktop app that makes SQL Server replication easy to set up and keep an eye on,
for many servers and databases from one place.

SQL Server's own replication is powerful, but setting it up means a long chain of system stored
procedures, agent jobs and security settings. A mistake usually shows up much later as a
cryptic agent error. SQL Server Replicator turns that into short guided wizards. It checks your
servers before anything runs, shows you the exact T-SQL it will execute, and then gives you one
dashboard for everything you have replicated.

> **Status: version 0.8.** Transactional, snapshot, merge and peer-to-peer
> replication on native SQL Server replication, with remote distributors, detailed monitoring
> and alerts, plus the **Sync Engine**: one-way and two-way sync built on Change Tracking, which
> also works for Express and Azure SQL Database sources, and scheduled **backups** of databases on
> any of your servers. Sync Agents can run on other
> servers and be managed from here, setups can be exported and imported, and the app installs
> with Setup.exe and keeps itself up to date. See [docs/ROADMAP.md](docs/ROADMAP.md).

## What you can do

| Area | What it does |
| --- | --- |
| **Servers** | Register any number of SQL Server instances (Windows, SQL login or Microsoft Entra ID sign-in). The app reads each server's version, edition, SQL Server Agent status and replication role, and explains what that server can and can't do. |
| **Dashboard** | Health of every publication, subscription, sync destination and backup across all servers on one page, with problems listed first in plain language. Replication that someone stopped shows as paused. It refreshes automatically (every 30 seconds by default). |
| **Set up distribution** | Turns a server into its own distributor, or connects it to a distributor on another server that several publishers share. It suggests a snapshot folder, creates the database master key that SQL Server recommends, and checks the distributor's version and administrative password before anything changes. |
| **New publication** | Pick a database, a replication type (transactional, snapshot or merge) and the tables, with optional row and column filters. Tables that can't be used are shown with the reason, for example "transactional replication needs a primary key". For merge, choose who wins conflicts and how long subscribers may stay offline. |
| **Change publication** | Add or remove tables and change row and column filters of a publication that is already running, without recreating it. |
| **Peer-to-peer** | Keep the same tables in sync on several servers, with changes allowed on every one. The wizard copies the data to new nodes from a backup it makes and restores for you, sets the node IDs, and asks how conflicts are handled. Add nodes later, or remove one. |
| **New subscription** | Send one publication to one or many subscribers, as push or pull, creating the destination databases if needed. |
| **Replicate databases** | The bulk wizard: replicate several databases to one or more servers in a single run, with destination names from a pattern such as `{Database}_Copy`. Choose continuous copies, scheduled full copies or the Sync Engine; a source that can't publish gets the Sync Engine automatically. |
| **Sync Engine** | Keeps tables in sync without a distributor or SQL Server Agent, so it works with every edition, Express and Azure SQL Database included. **One-way** groups keep read-only copies up to date, with optional row and column filters. **Two-way** groups let the source and every destination change the data; you choose who wins when the same row changes in two places, and each destination gets its own range of identity values. Changes are found with SQL Server Change Tracking and copied every few seconds to once a day. |
| **Procedures, views and other objects** | Sync groups can also copy procedures, functions, views, triggers, user-defined types, sequences and synonyms, and the tables' indexes, check constraints and foreign keys. The wizard lists the source's objects with the ones that belong with the chosen tables ticked, and can take objects created later too. The Sync Agent keeps them up to date: changes at the source reach the destinations on the next run, and objects dropped at the source are dropped there too, if the agent made them. An object the destination already has under the same name is left alone and reported, unless it's identical and the destination was added as already having the data. Triggers are copied switched off to one-way destinations; two-way destinations keep them on, and they skip the changes the Sync Engine brings from other databases. |
| **Column changes** | When columns are added, changed, renamed or dropped at the source, the next run makes the same change at the destinations and fills new columns in from the source, without copying the tables again. Indexes, constraints and views that use a changed column are put back afterwards. Only columns that came from the source are changed: columns added at a destination are left alone. The Sync page history lists each change, for example "Added column Discount to dbo.Orders". A new primary key or identity column still needs a new copy, and the run says so. |
| **Edit sync groups and destinations** | From the Sync page, change a group's name, schedule, how long changes are kept, who wins conflicts, and its tables and row and column filters, without copying everything again: each destination's next run copies only the tables that were added or whose row filter changed, deleting the rows that no longer match. One destination can also be paused on its own, run on its own schedule, get row filters of its own on top of the group's (one-way groups), get its own choice of procedures, functions, triggers and other objects, or move to another database. |
| **Sync Agent** | A Windows service on this computer that runs the sync groups, also while the app is closed. The app installs, starts and removes it, with one Windows administrator prompt (Settings → Sync Agent on this computer), and updates it along with itself. While it runs, the app's icon stays in the notification area, with the agent's state and a menu to open the app or the Sync page; closing the window leaves it there. The app starts with Windows to keep the icon up (Settings → Start with Windows). |
| **Sync Agents on other servers** | Run sync groups on a Windows server that stays on, and manage it from the app like the local one. A wizard sets up a **control database** on any SQL Server you choose and saves a package for the server; run its `Install.cmd` there as an administrator. The agent reads its settings from, and reports to, that database, so no new ports are opened. It can email its own alerts, even when nobody has the app open. |
| **Move your setup** | Export your servers, the Sync Agents on other servers, this computer's sync groups and the alert settings to one file, with the passwords encrypted under a passphrase. Import it on another computer and choose what to take. Sync groups moved this way carry on where they stopped. |
| **Updates** | Install with `Setup.exe`, for your Windows account and without an administrator. New versions come from a web address or file share you choose: the app checks by itself, downloads only what changed and updates when you restart it from Settings → Updates, or open it after exiting it. The Sync Agent on this computer is updated right after the app: Windows asks for administrator permission once. If you say no, *Finish update* in the same place does it later. |
| **Sync page** | Every database that is kept up to date, listed by source server, with the engine that does it: the Sync Engine or SQL Server replication. Servers fold to one line with their number of errors; those with problems come first and start open, and the list can be searched or narrowed to what needs attention or is paused. A server's menu syncs, pauses or resumes everything the Sync Engine takes from it. For each sync destination: its state, the next run, rows copied, where its objects stand and the last error. Sync now, pause a group or one destination, edit a group or a destination, move a destination, copy one again, add or remove destinations, choose the objects a group copies, and review the rows that lost a two-way conflict. |
| **Backups** | Back up databases on a schedule, on one or many servers, Express included: full backups on the days you choose and small differential ones every few hours in between (weekly and every 4 hours unless you change it). SQL Server saves the files to a folder on the server, a shared network folder, Azure Blob Storage or Amazon S3. The Sync Agent makes the backups, also while the app is closed, has SQL Server read each one back to check it, backs up the log of databases that keep one, tries again after a failure, and deletes files that are no longer needed. The page lists the databases by server, with the last and the next backup and what went wrong; *Back up now* works for one database, a server or a whole plan. |
| **Restore** | Turns a backup into a **new database** next to the original, so nothing is overwritten: pick a moment from the list of backups, or enter the path of any SQL Server backup file, whichever tool made it. |
| **Monitoring** | For each publication and subscription: the agent's recent history, changes waiting at the distributor, a chart of the delivery delay, merge sessions, and **Measure delay now**, which times each leg of a change's trip with a tracer token. |
| **Conflicts** | For merge: each conflict's winning and losing versions side by side. Keep the winner, or swap in the losing version everywhere. For two-way sync groups: every losing change, with its values, until you dismiss it. |
| **Alerts** | Windows notifications when something starts failing, a backup included, and when it works again, and optional emails through your own mail server. With *Keep watching*, the app checks from the notification area when its window is closed. For alerts that don't need the app at all, a wizard sets up SQL Server Agent and Database Mail to email you on several servers at once. |
| **Day-to-day actions** | Start or pause synchronization, start or stop the Log Reader Agent, generate a new snapshot, reinitialize a subscriber, and remove subscriptions or publications cleanly. |
| **Activity** | Every action the app ran, with its full log, kept on this computer. |

Every wizard ends with a **Review** page that shows the exact T-SQL, step by step, before
anything changes. You can copy it, or save it as a SQLCMD script to run yourself or keep for change
control. Passwords are never shown: in the preview they appear as `********`, and in a saved script
they become SQLCMD variables you fill in when you run it. The script says how to type quotes in them,
and what to do for Azure SQL Database. **Apply** runs the steps one at a time with live progress, and
you can stop between steps.

## Requirements

**To run the app**

- Windows 10 or 11 (x64).
- Nothing else when installed with `Setup.exe`, which brings its own .NET runtime. A build
  from source needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).

**To run a Sync Agent on another server**

- Windows Server 2016 or later (x64), or Windows 10 or 11, and an administrator to run
  `Install.cmd` once. Packages saved from an installed app bring their own .NET runtime; a
  package from a build without it says in its README that the .NET 10 Runtime is needed.
- A **control database** on a SQL Server (any edition, Express included) or on Azure SQL
  Database, which the agent's server and the app's computer can both reach. Setting it up needs
  `sysadmin` (on Azure SQL Database, `db_owner` in a database that already exists).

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
neither a distributor nor SQL Server Agent. Synced tables need a primary key. A sync group is
run by the Sync Agent on the app's computer, which must be on to sync, or by a Sync Agent on
another server.

- SQL Server Agent must be running on the distributor, and on the subscriber for pull
  subscriptions. The app checks this and tells you if it isn't.
- The account SQL Server Agent runs as must be able to change files in the snapshot folder. A
  default SQL Server 2025 installation doesn't allow it for its own `ReplData` folder, so every
  snapshot fails with *Access to the path ... is denied*. The app checks the folder when it sets
  up distribution or creates a publication, and offers to fix it with one administrator prompt
  when the distributor is this computer (also under Servers → **Check snapshot folder**).
- Email alerts from SQL Server need SQL Server Agent on Windows. Alerts from the app work with
  every server.
- Installing the Sync Agent needs a Windows administrator once (one UAC prompt). The agent runs
  as the computer's system account. With Windows sign-in, SQL Server on the same computer sees it
  as `NT AUTHORITY\SYSTEM` and servers elsewhere in the domain as the computer's account
  (`DOMAIN\COMPUTER$`); neither may use a database by default, so the sync wizards add a step
  that gives that account `db_owner` in the databases it syncs. On a computer that isn't in a
  domain, other servers can't accept that sign-in: use SQL logins for them. SQL logins and
  Microsoft Entra passwords work everywhere; interactive Microsoft Entra sign-in can't be used by
  a service.
- For the Sync Engine, the account you connect with needs permission to turn on Change Tracking
  and snapshot isolation at the source (`db_owner` is enough), and to create tables at the
  destinations.
- For backups, the Sync Agent's sign-in needs the `db_backupoperator` role in each database, and
  `CREATE ANY DATABASE` on the server to check backups (SQL Server asks for it, although nothing is
  created). The wizard's script grants both to the agent's Windows account. Making folders and deleting old files on
  another computer needs `sysadmin`; without it, make the folder yourself. SQL Server writes the files, so
  the account its service runs as needs to be allowed to change files in that folder. Azure Blob Storage
  needs SQL Server 2016 or later; S3 needs 2022 or later and not Express. Backup plans are for SQL Server on your own
  or virtual machines: Azure SQL Database and managed instances make their own backups.
- To copy procedures, views and other objects, the Sync Agent's sign-in needs `VIEW DEFINITION` on the
  source database to see their T-SQL (without it the copies stay as they are, and the Sync page says
  so), and to create and change them at the destinations (`db_owner`,
  or the `CREATE` and `ALTER` permissions for each kind of object, and `REFERENCES` for foreign
  keys). Permissions granted on the objects aren't copied.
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
`Agent` folder. The app installs the service from there, and puts it in the packages for other
servers.

### Make the installer and updates

`build/pack.ps1` builds `Setup.exe` and the update packages with
[Velopack](https://velopack.io). Pass the version and where installed copies should look for
updates, an https address or a file share:

```powershell
./build/pack.ps1 -Version 0.8.0 -UpdateSource \\fileserver\share\Replicator -Upload
```

It fetches the latest release from that location, so the new one gets a small delta package,
publishes the app and the Sync Agent self-contained, packs them, and with `-Upload` copies the
release to the file share. For a web address, copy the files in `releases` to the web server
(the packages first, `releases.win.json` last). Each release needs a higher version than the
last. Pass `-SignTemplate` with your code-signing command to sign the files; without it, Windows
SmartScreen warns about `Setup.exe` the first time it runs.

The script needs PowerShell and the .NET 10 SDK. It runs on Windows, and on Linux or macOS with
PowerShell 7 and the `zstd` tool installed. `vpk`, Velopack's packer, is pinned in
`.config/dotnet-tools.json` to the Velopack library's version.

## Tests

```bash
dotnet test --project tests/SqlServerReplicator.Tests
```

The unit tests need nothing else. The **integration tests** set up real replication end to end:
distribution, transactional, snapshot, merge, peer-to-peer, pull and bulk replication, changing
live publications, merge conflicts, a remote distributor, the monitor and its details (agent
history, waiting changes, tracer tokens), agent control, reinitialization, removal, and email
alerts from SQL Server. They also run the Sync Engine: one-way and two-way sync, conflicts,
copying procedures, views, triggers and the other objects and keeping them up to date, groups
moved to another agent, the Sync Agent running groups in the test process, and an agent
managed through a control database (settings, commands, status, email alerts and removal). They
run only when you point them at a SQL Server you don't mind changing. Otherwise they are skipped.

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
sync groups and backup plans, the servers they use, where each destination and each database's backups stand and
the recent runs. Its copies
of the passwords are encrypted with DPAPI for the system account, and only the system and the
administrators can open the folder. If the folder belongs to somebody else, the agent doesn't start
and tells you what to do. In the databases, the Sync Engine adds a `replicator` schema:
`replicator.sync_state` at each destination records how far it has synced (and which of its
columns came from the source, and each table's row filter),
`replicator.sync_objects` there lists the objects the agent made (it only ever changes or drops those), and
`replicator.sync_conflicts` at the source of a two-way group keeps the losing changes. Where the
latest change wins, `replicator.sync_change_times` at the source notes when changes were made at
the destinations.

A Sync Agent on another server keeps the same store on that server. How it reaches its control
database (with its password and its key, encrypted for its own account) is in its settings file
there. The control database holds, in the `replicator` schema, each agent's settings (signed with
the agent's key, passwords sealed with it), the commands sent to it, its status and its recent
runs. The app keeps the agents' keys with your other passwords.

The app itself is installed in `%LOCALAPPDATA%\SqlServerReplicatorApp`, separate from your data,
so uninstalling it keeps your servers and settings. *Start with Windows* is an entry under your
own `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` key; uninstalling removes it. Uninstalling
leaves the Sync Agent on this computer in place: remove it first in Settings if you don't need it
any more.

Backup files are wherever the plan puts them, and stay there when a plan is deleted or the app is
uninstalled. The key of cloud storage is kept by the SQL Servers themselves, as a credential; the app and the agent
don't store it.

An exported setup (`.replicator.json`) is plain JSON. Backup plans aren't in it. With passwords included, they are encrypted
with AES-256-GCM under a key made from your passphrase (PBKDF2-SHA256, 600,000 rounds); the rest,
such as server names, can be read by anyone with the file.

## Project layout

```
src/
  SqlServerReplicator.Core       Rules and T-SQL script builders. No UI and no database access.
  SqlServerReplicator.SqlServer  Talks to SQL Server: inspect servers, run scripts, monitor.
  SqlServerReplicator.Storage    Local SQLite store, with DPAPI-encrypted passwords.
  SqlServerReplicator.Sync       The Sync Engine, the agent client, and control databases for agents
                                 on other servers.
  SqlServerReplicator.Agent      The Sync Agent Windows service: scheduler, store, named pipe.
  SqlServerReplicator.App        WPF app (WPF-UI Fluent design, MVVM).
tests/
  SqlServerReplicator.Tests      Unit tests, plus integration tests against a real server.
build/
  pack.ps1                       Setup.exe and update packages, with Velopack.
docs/
  ARCHITECTURE.md                How it fits together and why.
  ROADMAP.md                     What comes next.
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the design.
