# Architecture

SQL Server Replicator is a WPF desktop app on .NET 10. It drives SQL Server's own replication
through the documented replication system stored procedures, and adds its own **Sync Engine**
for what native replication can't do, run by the **Sync Agent** Windows service on the app's
computer or on other servers. This page explains how the pieces fit together and why they were
built that way.

## Projects

```
 ┌────────────────────────────┐  named pipe (this PC)  ┌────────────────────────────┐
 │ SqlServerReplicator.App    │◄──────────────────────►│ SqlServerReplicator.Agent  │
 │ WPF views, view models,    │                        │ Windows service: schedule, │
 │ wizards                    │                        │ store, pipe server         │
 └───┬───────────┬────────┬───┘                        └───┬───────────────────┬────┘
     │           │        │       ┌──────────────────┐     │                   │
     │           │        └──────►│ ….Sync           │◄────┘                   │
     │           │                │ Sync Engine,     │                         │
     │           │                │ agent client     │                         │
     │           │                └────────┬─────────┘                         │
     │           ▼                         ▼                                   │
     │    ┌─────────────────────────────────────────┐                          │
     │    │ ….SqlServer: inspect, run, watch        │                          │
     │    │ Microsoft.Data.SqlClient                │                          │
     │    └───────────────────┬─────────────────────┘                          │
     │                        │         ┌──────────────────────────────┐       │
     └────────────────────────┼────────►│ ….Storage: SQLite + DPAPI    │◄──────┘
                              │         └──────────────┬───────────────┘
                              ▼                        ▼
               ┌──────────────────────────────────────────────────────┐
               │ SqlServerReplicator.Core: models, rules and script   │
               │ builders, no dependencies                            │
               └──────────────────────────────────────────────────────┘
```

| Project | Responsibility |
| --- | --- |
| **Core** | Models (servers, publications, tables, monitoring); capability rules (what each edition and version can do); table eligibility; prerequisite checks; the setup file format (`SetupFile`, `SetupImportPlan`); update location rules; and the **script builders**, which turn a request ("publish these tables to those servers") into an ordered list of T-SQL steps; the Sync Engine's planning, including `SyncObjectPlanner`, which reads T-SQL with Microsoft's parser (ScriptDom); and, under `Backup`, the plans, schedules, retention rules and T-SQL of backups. Pure .NET with no I/O, so all of it is unit-tested. |
| **SqlServer** | Everything that talks to SQL Server. `ServerInspector` reads a server's version, edition, Agent state, distribution role, databases and tables. `ScriptRunner` executes scripts. `ReplicationMonitor` and `ReplicationOverviewService` read replication health, `ReplicationDetailsReader` reads the details of one publication or subscription, and `MergeConflictReader` reads merge conflicts. `BackupRunner` backs up one database, and `BackupReader` reads databases and backup files for the wizards. `SqlErrorTranslator` turns errors into plain language. |
| **Storage** | The local store in `%LOCALAPPDATA%\SQLServerReplicator\replicator.db`: registered servers, the activity log and settings. Passwords are encrypted with DPAPI before they are written. |
| **Sync** | `SyncEngine`, which copies data and changes for one destination of a sync group (and `SyncObjectPass` for its procedures, views and other objects), and `AgentClient` with the protocol the app and the agent share. `AgentStatusText` turns the agent's reports into health and plain words. Under `Control`: `ControlDatabase`, `ControlAgentClient`, `AgentKey` and `AgentPackage`, for agents on other servers. |
| **Agent** | The Sync Agent: a .NET generic host run as a Windows service. `SyncAgent` schedules the runs, `BackupAgent` the backups, `AgentStore` keeps the groups in SQLite, `AgentPipeServer` answers the app, `ControlLink` connects an agent on another server to its control database, and `ServiceInstaller` installs, starts and removes the service. |
| **App** | The WPF shell, pages, wizards and services that glue it together. |

## Why T-SQL procedures instead of RMO

Replication Management Objects (RMO) is the classic .NET API for replication. It is tied to
.NET Framework and to specific SQL Server client versions. The replication system procedures
(`sp_adddistributor`, `sp_addpublication`, `sp_addsubscription` and so on) are the supported
interface underneath RMO and SQL Server Management Studio. Building on them directly means:

- One code path for SQL Server 2016 through 2025 and Azure SQL Managed Instance.
- Every change is a readable script. The Review page shows it, users can save it as a SQLCMD
  script for change control, and the activity log keeps it.
- Nothing extra to install on the servers.

## Scripts: build, review, run

```
Wizard answers ──► *ScriptBuilder ──► ReplicationScript ──► Review page ──► ScriptRunner
                   (Core)             ordered ScriptSteps    preview/export   (SqlServer)
```

**`ScriptStep`** is one batch on one server: a target server, a database, a plain-English
description, the SQL, optional secrets, a timeout and a `ContinueOnError` flag. Steps that
belong to different servers can be mixed in one `ReplicationScript`. The bulk wizard, for
example, configures a publisher and several subscribers in one run.

**`ProcCall`** builds `EXEC` statements with named arguments. Values are written as properly
escaped Unicode literals (`TSql.Literal`) and names are quoted with `TSql.QuoteName`.
**Secrets never appear in script text.** A password becomes a SQL parameter
(`@__secret_N__`) whose value travels separately:

- `ToDisplayText()` shows it as `N'********'` for previews and the activity log.
- `ToSqlCmdScript()` turns it into a `:setvar SECRET_N ""` for the user to fill in. Each step
  gets its own `:CONNECT`, `USE` and `SET QUOTED_IDENTIFIER ON` (sqlcmd.exe has it off); a failed
  switch always stops the script. Steps allowed to fail then run under `:on error ignore`. Azure SQL
  Database can't switch with `USE`, so the script lists the databases to connect to.
- `ScriptRunner` passes the real value as a `SqlParameter`.

**`ScriptRunner`** runs the steps in order, each on a fresh connection to its server and database:

- `PRINT` and informational messages are collected into the step's log.
- The first failure stops the run. The remaining steps are marked *Skipped*, and the error
  is translated into plain language.
- A `ContinueOnError` step that fails is marked *Warning* and the run continues. Best-effort
  steps use this, such as cleanup at a subscriber or pausing an agent before a removal.
- Cancelling is honoured **between** steps. A step that has started always finishes, so a
  replication procedure is never cut off halfway. A cancelled run is reported as cancelled,
  never as a success.

Builders also check their input. Names follow SQL Server's replication rules (`NameRules`).
A request that breaks a replication rule, such as a row filter on a peer-to-peer table, throws an
exception with the reason rather than producing a half-working script. Every wizard checks the
same rules first, so in the app the reason appears before *Next*.

A step can also be marked `AlwaysRun`: clean-up, such as restarting an agent that the script
paused, that runs even after an earlier step failed. Saved SQLCMD scripts label these steps
*Clean-up* and run them with errors ignored.

## Knowing what a server can do

Before a wizard offers a choice, `ReplicationCapabilities` answers questions such as "can this
server publish transactional replication?" or "can it be a pull subscriber?". Each answer is a
`Capability` with a plain reason when it is "no". The rules encode SQL Server's documented limits:

- Express and Azure SQL Database can only be **push** subscribers. They cannot publish or
  distribute.
- Standard edition has no peer-to-peer.
- Azure SQL Managed Instance supports transactional and snapshot replication only.
- A distributor must be Standard, Enterprise (Developer) or Managed Instance.
- Email alerts from SQL Server need SQL Server Agent, which Express and Azure SQL Database
  don't have. SQL Server Agent on Linux doesn't raise alerts.

`ArticleEligibility` explains why a table can't be published. For example, transactional
replication needs a primary key, and snapshot replication does not. `PrerequisiteChecker`
looks for the problems that otherwise surface much later as agent failures:

- SQL Server Agent is not running.
- The login is missing `sysadmin` or `db_owner`.
- The database has an invalid owner. The publication wizard adds a step to fix this. The check also
  looks at the dbo user inside the database, which a restore brings along from the other server.
- No distributor is configured. With a remote distributor the publisher's own SQL Server Agent
  doesn't matter, because the agents run on the distributor.
- The server was registered by an IP address or alias instead of its `@@SERVERNAME`.

## The snapshot folder

The Snapshot Agent writes each snapshot into the distributor's snapshot folder as the account SQL
Server Agent runs as (`NT Service\SQLSERVERAGENT` by default). If that account can't change the
folder, SQL Server only says so when a snapshot fails, with *Access to the path ... is denied*. A
default SQL Server 2025 installation is like that for its own `ReplData` folder.

Neither SQL Server nor a non-administrator app can read the folder's permissions, so
`SnapshotFolderChecker` does what the Snapshot Agent does: it adds a one-off SQL Server Agent job
whose CmdExec step makes a folder and a file under `unc` in the snapshot folder and removes them,
runs it as that same account, reads the outcome from the job history and deletes the job. The
distribution, publication and bulk wizards run it as a final step (`SnapshotFolderService`), once
per folder per session. When the account can't write and the distributor is this computer, the
app offers to run `icacls <folder> /grant "<account>:(OI)(CI)M"` elevated, one UAC prompt, and
checks again; for another server it shows that command. The Servers page has the same check for
existing distributors, and agent messages with *Access to the path ... is denied* get an
explanation in front (`AgentErrorHints`) wherever they are shown.

## Remote distributors

A publisher can use a distributor on another server (`RemoteDistributorScriptBuilder`). The
order matters, and the integration test against two servers settled the details:

1. On the distributor: set it up first if it isn't one yet, set its administrative password
   (`sp_changedistributor_password`) when that is safe, and register the publisher
   (`sp_adddistpublisher`).
2. On the publisher: `sp_adddistributor` with the administrative password. It calls
   `sp_helpdistributor` on the distributor over the new `repl_distributor` link, so the
   distributor must already list the publisher.

The administrative password is the password of the distributor's `distributor_admin` login.
Every remote publisher stores it in its link, so changing it disconnects the others. The
wizard checks the entered password with `PWDCOMPARE` (as a parameter, without changing
anything). When it doesn't match and other publishers use the distributor, the review blocks;
when no other publisher depends on it, the new password is set.

SQL Server 2025 encrypts the link with the OLE DB driver 19 and validates the certificate, so a
default installation's self-signed certificate fails with "SSL Provider: The handle specified
is invalid". `sp_adddistributor` has `@trust_distributor_certificate` on those versions. The
wizard detects the parameter (`sys.all_parameters`) and offers the option, on by default, with
a note on the review page.

The Log Reader and Snapshot Agents (and push Merge Agents) then run on the distributor and sign
in to the publisher over the network. `AgentSecurity.PublisherConnection` chooses how; the
wizards offer it only when the publisher's distributor is remote. "Stop using the remote
distributor" on the Servers page runs `sp_dropdistributor` on the publisher and
`sp_dropdistpublisher` on the distributor.

## Changing publications

`PublicationChangeScriptBuilder` compares a publication's current tables with the ones the user
wants and changes only the difference, through `ArticleScriptBuilder`
(`sp_addarticle`, `sp_articlecolumn`, `sp_articlefilter`, `sp_articleview`, `sp_droparticle`,
and their merge counterparts). Changing a filter or the columns of a table means dropping and
re-adding its article, which needs a new snapshot. Order matters:

- New tables are added first and removed tables are dropped last. SQL Server ends a
  subscription when its publication loses its last table, so the publication never goes empty.
- With `immediate_sync` off, SQL Server doesn't give a new table to existing subscribers, so the same
  step runs `sp_refreshsubscriptions`. If a subscriber receives only some of the tables, the step stops
  and explains, because that call would give it all of them.
- A publication with a single table is changed in place. The Log Reader Agent is paused
  around the reinitialization and restarted by an `AlwaysRun` step.
- Row filters are a single boolean expression. `FilterRules` refuses statement separators,
  comments and unbalanced quotes or parentheses, because SQL Server stores the filter inside a
  view and a procedure. The inspector also compiles each filter against the table without
  running it, so a typo shows up in the wizard instead of in the Snapshot Agent.

## Merge replication

`MergeScriptBuilder` follows what SQL Server Management Studio scripts: `sp_addmergepublication`,
`sp_addmergearticle` (with column-level tracking and a row filter if chosen), and push or pull
Merge Agents. The review page says what merge adds to the published tables: a `rowguid`
column, triggers, and identity ranges for tables with identity columns. Columns a subscriber
needs for inserts (NOT NULL without a default) can't be filtered out.

Conflicts are read by `MergeConflictReader` from `MSmerge_conflicts_info` and each article's
conflict table. The Conflicts window shows the winning and losing versions side by side.
*Keep current data* removes the conflict record. *Use losing version* updates the row from the
conflict table and removes the record in one transaction. The app deletes the record itself:
`sp_deletemergeconflictrow` can't delete from a table with a persisted computed column, and it also
deletes the losing versions of other subscribers in conflict over the same row.
That update is an ordinary change at the publisher, so merge sends it to every subscriber. If
the row or its losing version no longer exists, nothing changes.

## Peer-to-peer replication

`PeerToPeerScriptBuilder` creates a topology in which every node publishes the same tables
under the same publication name and subscribes to every other node:

1. The source node gets the publication (`@enabled_for_p2p`, conflict detection on, and the
   chosen policy: last writer wins on SQL Server 2019 CU13 and later, otherwise the highest
   node ID wins, or stop and report).
2. With *copy from a backup*, the source is backed up and restored on every new node, with
   the files placed in each server's default data and log folders. The source's subscription
   to a restored node uses `initialize with backup`, so changes made during the copy aren't lost.
  The built-in administrator becomes the copy's owner, because the source's owner may not exist there.
3. Each new node gets the same publication with its own node ID.
4. Every pair of nodes that involves a new node is linked with a push subscription
   (`replication support only`).

Adding nodes later reuses the builder with the existing nodes listed. Only links to the new
nodes are created, and node IDs continue above the highest ID the topology has ever used.
Peer-to-peer tables can't be filtered or renamed, and snapshots and reinitialization don't
apply, so those actions are hidden for peer-to-peer publications.

## Monitoring

`ReplicationOverviewService` asks every registered server, up to six at a time, whether it is a
distributor. On each distribution database it calls `sp_replmonitorhelppublication` and
`sp_replmonitorhelpsubscription` with `@publisher = NULL`, so one query covers every publisher
that uses that distributor. The results become `PublicationStatus` and `SubscriptionStatus`
rows with a health level and agent names. A server that can't be reached becomes a *problem*
entry with a friendly message instead of failing the whole refresh. A continuous agent that isn't
running counts as paused: no alert, but not healthy either. Pull agents run at the subscriber, so
their jobs can't be checked. Replication records times in the server's local time; `ServerClock`
turns them into real moments.

In the app, `OverviewState` holds the latest overview. It refreshes it on a timer (30 seconds
by default; configurable, 0 turns it off) and after every action, so the Dashboard,
Publications and Subscriptions pages always show the same data.

The details of one item are read only when it is selected, by `ReplicationDetailsReader`:

- **Waiting at the distributor**: `sp_replmonitorsubscriptionpendingcmds` gives the commands
  not yet delivered to a transactional subscriber and an estimate of how long they take.
- **Agent history**: the latest rows of `MSdistribution_history`, `MSlogreader_history`,
  `MSsnapshot_history` or `MSmerge_history` for the agent. The Subscriptions page also draws
  the delivery delay the Distribution Agent recorded as a small line chart.
- **Merge sessions**: `MSmerge_sessions` gives what each synchronization uploaded and
  downloaded and how many conflicts it met.
- **Tracer tokens** ("Measure delay now"): `sp_posttracertoken` writes a marker into the
  publication's log, and `sp_helptracertokenhistory` is polled every two seconds for up to 90
  seconds. The result splits the delay into publisher → distributor and distributor →
  each subscriber, so a slow leg points at its agent. If the token doesn't arrive, the
  message says which leg it is stuck on.

## Alerts

There are two independent ways to hear about problems. Most people use one or both.

**From the app.** `AlertMonitor` (Core) looks at each overview the app refreshes and reports
*changes*, not states. A publication, subscription or unreachable server raises one alert when
it starts failing and one when it works again, rather than one on every refresh. Rules that
keep the noise down:

- A *Retrying* agent counts as a problem only if it is still retrying on the next refresh.
  Short network blips often fix themselves.
- *Works again* is sent only for a problem that was announced.
- The same alert isn't repeated within 15 minutes, so something that flaps produces one
  message, not dozens. A problem that is still there when that time is over is reported then.
- Warnings (for example a delay over the threshold) and *works again* messages are optional.
- A server that can't be read leaves its items' alerts as they were. It doesn't clear them.

`AlertService` (App) shows the alerts as Windows notifications through a tray icon
(`TrayService`). At most three appear at once, and more become one summary. It can also email
them through the person's own mail server with MailKit (`EmailSender`), using STARTTLS or SSL,
and signing in if a user name is given. The SMTP password is stored with DPAPI like server
passwords. Problems that already exist when the app starts are shown, but not emailed, because
the previous run most likely sent them.

**The notification-area icon.** `TrayPresence` decides when the icon shows: whenever the Sync
Agent service runs on this computer, while desktop alerts or *Keep watching* are on, and while
the window is hidden. It follows the service with the overview's refresh and checks it itself at
least every 30 seconds, since that refresh can be turned off. While the agent runs or *Keep
watching* is on, closing the window only hides it; **Exit** in the icon's menu quits (and says
that the agent keeps running). The menu also shows the agent's state, opens the Sync page,
starts a stopped agent and turns *Start with Windows* on or off. *Start with Windows* writes the
app to the user's own `Run` key with `--tray`, so it starts hidden at sign-in without an
administrator; it turns itself on once the agent is installed, until the person sets it either
way, and the uninstaller removes the entry. A named mutex (`Local\SqlServerReplicator.App`)
keeps one copy per sign-in: starting the app again signals the running copy to show its window.

**From SQL Server.** App alerts need the app to be running. For around-the-clock alerting,
the *Email alerts from SQL Server* wizard (`ServerAlertScriptBuilder`) has SQL Server Agent send
the email itself, using the replication alerts SQL Server already defines (agent failure,
latency over the threshold, a subscription about to expire, failed validation…). The script:

1. turns on Database Mail;
2. creates or updates a mail account and profile (the password is a script parameter), unless
   SQL Server Agent already has a mail profile;
3. makes that profile SQL Server Agent's mail profile;
4. creates or updates an operator with the recipients' addresses;
5. enables the chosen alerts by message number, with a delay between repeats, and has them
   email the operator;
6. on a distributor, turns on the delay and expiration thresholds for every publication
   (`sp_replmonitorchangepublicationthreshold`), because the warning alerts depend on them;
7. optionally sends a test email.

Every step checks what exists, so running the wizard again changes the settings instead of
failing. SQL Server Agent reads its mail profile only when it starts, so the wizard says to
restart it after a new profile. Express and Azure SQL Database have no SQL Server Agent, and
SQL Server Agent on Linux doesn't raise alerts. For those, the wizard explains that app alerts
are the option.

## Agent jobs and timing

Replication agents are SQL Server Agent jobs, and Agent works asynchronously. The integration
tests surfaced several timing issues that are now handled in `MaintenanceScriptBuilder`:

- **Stop** waits until the job has really stopped, up to a minute. `sp_stop_job` only sends
  a request. Agent also refuses to stop a job whose start is still *pending*, so the stop is
  sent once the job has actually started.
- **Start** and **Stop** do nothing when the job is already in that state, so pressing a
  button twice is harmless.
- **Removing a publication** stops its Snapshot Agent first. If it is the database's last
  transactional publication, it also stops the Log Reader Agent, because SQL Server refuses
  to remove it while the Log Reader is connected. Publishing is switched off for the
  database when no publications are left.
- **Removing a subscription** waits for a snapshot that is still being generated. SQL Server
  refuses the removal during a snapshot, and other subscribers may need that snapshot, so the
  app waits instead of stopping it.
- **Starting a snapshot** while the Snapshot Agent is still running (for example right after a
  reinitialization) lets that run finish instead of failing. Agent refuses the second request
  from an extended procedure, which TRY…CATCH can't intercept, so the script reads the job ID
  the publication records (`snapshot_jobid`) and checks the job first. With a remote
  distributor the job isn't visible from the publisher, and the request is sent as before.

Job state comes from `msdb.dbo.sysjobactivity` for the current Agent session, so leftover rows
from before an Agent restart are ignored.

## The app

The app is **view-model-first MVVM**. `NavigationService` switches the current page view
model, and implicit `DataTemplate`s choose the view. This keeps view models free of WPF types
and easy to reason about. Services are registered with `Microsoft.Extensions.DependencyInjection`.

| Service | Role |
| --- | --- |
| `ServerCatalog` | Registered servers plus their latest inspection results. |
| `OverviewState` | Shared monitoring data, refreshed on a timer and after every action. |
| `ScriptExecutionService` | Runs a script, records it in the activity log and shows the result. |
| `QuickActions` | One-click maintenance (start/stop agents, reinitialize, remove) with confirmation, a notification and a refresh afterwards. |
| `WizardLauncher`, `DialogService` | Open wizards and dialogs. |
| `ThemeService`, `ToastService`, `AppSettings` | Light/dark/system theme, notifications, preferences. |
| `AlertService`, `TrayService`, `EmailSender` | Alerts from status changes, the tray icon, and alert emails. |
| `SyncAgentService` | The Sync Agent's state (not installed, stopped, running, unreachable), its status, and installing, updating, starting and removing it. |
| `AgentDirectory`, `AgentPackageService` | The Sync Agents on other servers: their health from the control databases, their settings, commands and email alerts, and saving their packages. |
| `SetupService` | Gathers a setup to export, writes the file, and describes this app for an import. |
| `UpdateService` | Checks for, downloads and applies new versions with Velopack. |
| `AgentUpdateService` | Updates the Sync Agent on this computer once the app runs in its new version. |

### Wizards

Every wizard derives from `WizardViewModel`. It is a list of steps with Back/Next, a step rail,
a loading overlay, and a single **Problem** line that says why *Next* is disabled. Steps load
what they need from the servers when they are entered, for example the table list. The last
two steps are always the same:

1. **Review**: the full script with masked passwords, plus *Copy* and *Save as SQLCMD script*.
2. **Apply** (`ExecutionStep`): runs the script with live per-step progress. *Stop* cancels
   between steps. When it finishes, the wizard offers a sensible next action, for example
   *Add subscribers* after creating a publication.

| Wizard | Steps |
| --- | --- |
| Set up distribution | Server → Options → Review → Apply |
| New publication | Source → Replication type → Tables → Settings → Review → Apply |
| Change publication | Tables → Review → Apply |
| New peer-to-peer topology | Source → Tables → Nodes → Settings → Review → Apply (adding nodes: Nodes → Settings → Review → Apply) |
| New subscription | Publication → Subscribers → Options → Review → Apply |
| Replicate databases (bulk) | Source (with the mode) → Destinations → Options → Review → Apply |
| New sync group | Source → How to sync → Tables → Destinations → Review → Apply (adding destinations: Destinations → Review → Apply) |
| Email alerts from SQL Server | Servers → Mail server → Recipients → Review → Apply |
| Add a Sync Agent on another server | Control database → Sign-in → Review → Apply, then *Save the agent's package* |
| Import a setup | File → Choose → Review → Apply |

The bulk wizard uses `BulkReplicationPlanner`. It checks the whole plan up front: every
database has tables to replicate, names are valid, each database gets its own destination, and
nothing replicates into itself. It then builds a single script that
publishes each selected database and subscribes every destination. In Sync Engine mode it
builds one one-way sync group per database instead.

Wizards that end with the Sync Agent add one more step after the script: `ExecutionStep` runs
`FinalAction`s that hand the planned groups to the agent the wizard's `AgentPicker` chose, on
this computer or on another server. The script is idempotent, so if the agent refuses, running
the wizard again is safe. The import wizard has no script at all: its actions only change this
app and the agents, and its Review page says so.

The capability rules decide where the Sync Engine is offered. When a source can't publish
(Express, Azure SQL Database), the New publication wizard points to it, and the bulk wizard
switches to it by itself.

## The Sync Engine

Native replication needs a publisher, a distributor and SQL Server Agent, and Express and Azure
SQL Database can't publish at all. The Sync Engine needs only **Change Tracking**, which every
edition has, and a connection to each database.

**Setup is T-SQL like everything else.** `SyncScriptBuilder` makes the script the wizards show:
Change Tracking (with the chosen retention) and snapshot isolation at the source, Change Tracking
on the synced tables, and at each destination the tables, created from the source's definitions
(`SyncTableSchema`), plus the `replicator.sync_state` table. Two-way destinations also get Change
Tracking, and the source gets `replicator.sync_conflicts`. The engine runs the same idempotent
destination script again before each first copy, so a destination that changed since is still
ready.

**A run** (`SyncEngine`) brings one destination up to date:

1. Read the changes since the stored version, with `CHANGETABLE(CHANGES …)`, inside a snapshot
   transaction, so the rows and the version they belong to agree.
2. Stage them in temporary tables on the other side with `SqlBulkCopy`.
3. Apply them in one transaction: deletes children first, then updates and inserts parents
   first (`SyncTableOrder`), and write the new version into `replicator.sync_state` in the same
   transaction.

A failed run changes nothing in the database it failed in, so it is simply repeated at the next
interval. If a destination falls further behind than the source keeps changes
(`CHANGE_TRACKING_MIN_VALID_VERSION`), or if tracking was switched off and on again, the
destination is marked to be copied again instead of being synced with gaps.

**Tables emptied with `TRUNCATE TABLE`.** Change Tracking doesn't record it, but it makes the
table's tracking begin again. The position in `replicator.sync_state` therefore carries a mark per
table, `id:began` (the id of its tracking table and `begin_version`). Another id means tracking was
off for a while; another beginning means the table was emptied, and a one-way run copies it whole.
In a two-way group the person has to decide, so the sync stops and asks for a new copy. Where
nothing was changed in the whole database since a table's tracking began, truncating it moves no
version. The mark then also has the table's `modify_date`; when that moved and no unchanged row is
left, the rows the other side has besides the run's changes are the ones that were emptied away.

**"It already has the same data".** The wizard notes the source's version (and for two-way groups
the destination's) with the destination when it hands the group over (`SyncMember.StartVersion`),
so changes made before the agent's first run aren't missed. That first run records which tables
and columns the destination has and then is an ordinary run: tables and columns it lacks are
created and filled like ones added to the group later.

**Column changes.** Before each run the engine compares the source's tables with the
destination's and with what it recorded after the last run (`SyncKnownColumns`, JSON in
`replicator.sync_state.source_columns`): per table, the source's object id and primary key, and
per column the source's `column_id` and a hash of its definition. `SyncColumnPlanner.Compare`
turns the differences into changes. A column whose definition hash moved is altered
(`ALTER COLUMN`), or dropped and added again for what `ALTER COLUMN` can't do (a new computed
definition, sparse, `text`/`image`, CLR types). A column with a known name but another `column_id`
was dropped and made again, so its values are copied again. A known column gone from the source whose
`column_id` now has another name was renamed (`sp_rename`), as long as the table's object id is
the same; otherwise it was dropped, and is dropped at the destination too. New columns are added,
allowing nulls first when they're NOT NULL without a default. Columns the record doesn't know
are never touched, so a destination's own columns stay; before there is a record (an older agent's
destination) only missing columns are added. A new primary key or identity column can't be
followed this way, and the run says to copy again with the tables recreated.

SQL Server won't change, drop or rename a column that defaults, indexes, statistics, check
constraints, foreign keys (from either side), computed columns or schema-bound modules use, and
says so one object at a time (errors 5074 and 4922). `SyncColumnDependentReader` reads them all
for the changed tables from `sys.sql_expression_dependencies` and the catalog views, and
`SyncColumnPlanner.Script` drops them (with what uses the computed columns among them), changes
the columns, and creates them again from their own definitions with renamed columns renamed in
them, unless they used a column that's gone; those are reported. A rename only needs the ones
that name the column in their text (check constraints, computed columns, index filters,
schema-bound modules). Schema-bound views and functions the agent copied are dropped and left to
the objects pass, which the run then forces; anyone else's stop the change with a message saying
what to drop. All of it runs in one transaction, before the run's snapshot transactions (DDL
isn't allowed in those), so a failure leaves the tables as they were, and the next run tries again.
When a change fails because the destination's rows don't fit it (a column made narrower, say, after
the rows were cleaned up at the source), the run leaves that change out, brings the rows, and the
next run makes it. Only if there are no more rows to come does it stop with the reason; until then
each run's history says what is waiting. In a two-way run, the destination's changes are staged with
the destination's own types meanwhile, so a row that doesn't fit yet can still lose to the source's
change of it. A changed row that doesn't fit the other side's table stops the run with its table,
column and key, because only a person can correct it.

The run then fills in the new columns: it reads the keys and the columns from the source in its
snapshot transaction, stages them at the destination and updates every row, with the run's
Change Tracking context so a two-way destination doesn't send the values back. What still has to
be filled in is recorded as unknown in the transaction that changes the table, and as known with
the run's position, so a run that fails in between fills the column in next time. NOT NULL columns that were added allowing nulls are
made NOT NULL once no row is left without a value. Each change is reported with the run
(`SyncRunResult.TableChanges`) and listed in the Sync page's history.

**Editing a group.** An edit never starts a destination over. The destination's record
(`SyncKnownColumns`) also keeps, per table, the row filter it was copied with (`"r"`), and before
each run `SyncTableRefresh.Find` compares the group's tables with it: a table with no entry was
added to the group, one whose filter differs is copied again for its new filter, and one missing
at the destination is created again. Those tables are copied *inside* the run: the engine stages
every source row that matches (`SyncSql.CopyQuery`) next to the run's changes, adds the
destination's rows that aren't among them as deletes (`SyncSql.StageMissingRows`), and applies
the staging tables like any other changes, in the run's one transaction. Rows that no longer
match are deleted, the others are updated in place, the group's other tables sync as usual, and
a failure changes nothing. Their tracking versions aren't checked, since the copy brings
everything. In a two-way group a copied table comes from the source, nothing is sent back for it
in that run, its identity range is set up first, and both sides' positions are written so it is
tracked from there. Tables taken out of a group stay at the destinations with their rows; column
filter changes go through column changes. An older record without filters copies nothing.

**A destination's own settings.** A member can be paused, run on its own interval and, in
one-way groups, have row filters of its own, which `SyncGroup.TablesFor` combines with the
group's: `(group filter) AND (own filter)`. They are part of the group's definition, so they
reach agents on other servers with the group, and `SyncGroupRules` validates them with it. A
member's `Objects` replaces the group's choice of objects for that destination: null follows the
group, and empty options mean only the tables and their rows (`SyncGroup.ObjectsFor`). A
destination moved to another database keeps its id and settings but gets a new record and a
first copy there; the old database is left as it is. If the new one already has the data, both
positions start again from where the wizard noted, as the source still has the old database's. Saving a changed group makes every
destination due at once. Agents older than 0.6 don't know these settings, so the app blocks
destination edits and moves for them and warns that they copy the whole group again after a
table change; agents older than 0.7 would give a destination the group's objects, so its own
choice is blocked for them.

**Two-way groups** are a hub: the source and each destination sync with each other, and the
source passes changes on to the other destinations. Every write carries a
Change Tracking context (`SyncContext`), so the engine can tell its own writes from everyone
else's: changes are never sent back where they came from. Rows changed on both sides since the
last run are settled by the group's policy (source wins, destination wins, or latest change wins
by commit time, which Change Tracking records in UTC); the losing change is dropped from its
staging table and written to `replicator.sync_conflicts` with its values. For latest change wins,
the source also notes when each change it got from a destination was committed there
(`replicator.sync_change_times`), since its own commit only says when the change was synced. Writes
happen inside the snapshot transactions, so a row changed while a run is in progress stops the run
(error 3960) instead of being overwritten; the next run picks it up.

A run commits the source's half first. If the destination's half then fails, the source's changes
still wait for the next run. The other way round, changes would be lost: what the engine writes at
the destination takes the place of the user's change in Change Tracking, and nothing would show it
again.

The first copy of a two-way destination locks its tables until it commits, so its users' changes
are either replaced by the copy or come after it. A one-row table of the engine's own, written in
the same transaction and dropped afterwards, tells which version the copy was committed as; the
destination's own changes begin there. The agent marks the destination ready as soon as the rows
are there, before the other objects, so a restart in between doesn't copy again.

Identity columns get their own range per destination (`IdentityRanges`: a block of 100,000,000
values for `int` and 10¹⁵ for `bigint`, counted down from the type's maximum), so rows inserted in
different places never collide. `SyncMemberNumbers` gives out the ranges across all two-way groups
that pass each other rows. Undoing a failed run doesn't undo what its inserts did to the identity
counters. It does undo a `DBCC CHECKIDENT … RESEED`, so the engine reseeds to the current value
before such an insert too: undone last, while the table is still locked, that puts the counter back
before anyone who waited gets a number. The engine checks the counters again after a failed run and
before each run, and stops when the source has used every number below the destinations' ranges.

**Foreign keys at destinations.** Once a group copies foreign keys, the order within a run matters:
orders moved to another customer and that customer deleted arrive in the same run, or a deleted
customer's e-mail address given to another one. The engine applies the deletes, updates and inserts
of each table as separate statements; one that a constraint stops (errors 547, 2601 and 2627) waits,
and those that wait are tried again as long as another one got through. New rows in tables that
point at each other go in without their nullable references first and get them with an update. If
nothing gets further, the run fails with SQL Server's reason. If the database has keys with `ON DELETE
CASCADE`, updates and inserts go first and deletes last: a deleted customer would take the moved order
and its lines along, and nothing would bring the lines back. Such an error undoes only its
statement, so the run stays one transaction. Turning the keys off during a run isn't possible: DDL
isn't allowed in a snapshot transaction.

### Procedures, views and other objects

A group's `Objects` (`SyncObjectOptions`), or a destination's own, chooses what it gets besides the rows: modules
by name (or every one but those unticked, including new ones), and indexes, check constraints,
foreign keys and triggers of the synced tables. After the first copy and then on every run,
`SyncObjectPass` brings each destination in line:

1. **Is there anything to do?** A one-row fingerprint of each database (counts and
   `CHECKSUM_AGG` over `modify_date` in `sys.objects`, types, triggers, keys, indexes and schemas)
   is compared with the last run's. Only when it changed, the choice of objects changed, the last
   check failed (after 15 minutes) or six hours passed are the catalogs read.
2. **Read** (`SyncObjectReader`): one batch with many result sets reads modules with their T-SQL
   and settings, types, sequences, synonyms, indexes, constraints, sequence defaults and the
   dependencies between them (`sys.sql_expression_dependencies`, with constraints mapped to their
   table and column types added).
3. **Plan** (`SyncObjectPlanner`, pure and unit tested): compare source and destination and make
   ordered steps. Modules are made in dependency order and dropped in reverse. Changed modules
   are altered, which keeps the permissions granted at the destination; a module whose kind
   changed, a type, a synonym or an index is dropped and made again. Schema-bound views and
   functions, check constraints and sequence defaults the agent made that would stop a change are
   dropped first and made again if wanted; if something else is in the way, the change is skipped and
   reported. A view made again gets its indexes and triggers back. Copies whose source can't be read
   now stay as they are.
4. **Apply**: each object's statements in turn, with the `ANSI_NULLS` and `QUOTED_IDENTIFIER`
   settings it was made with, repeating failed steps while others succeed (an object may need
   one made later). Each step and its note in `replicator.sync_objects` (group, destination,
   kind, name, table) are one transaction. Only noted objects are ever changed or dropped, so the
   destination's own objects are safe, and objects dropped at the source go only if the agent made
   them.

**The T-SQL is the source's own** (`SyncModuleScript`): ScriptDom parses it only to find the
`CREATE` (or `CREATE OR ALTER`) header, the module's name (replaced when it was renamed or moved), a
trigger's table, and its first statement; the text is spliced at those offsets, so comments and formatting stay as written. Comparisons use the
same splice, so a copy and its source compare equal whatever form made them.

**Triggers** at one-way destinations are made and then switched off: what they did at the source
arrives with the synced rows. At two-way destinations they stay on, with a first statement
`IF CONVERT(int, SESSION_CONTEXT(N'SqlServerReplicator.Sync')) = 1 RETURN;`. Every connection the
engine opens sets that key, so a trigger runs once, where the change was made. `INSTEAD OF`
triggers on two-way tables are skipped, as the engine's own writes would go through them.

**Before a new copy** (`PrepareForCopyAsync`), the keys, check constraints and schema-bound modules
the agent made on the group's tables are dropped, so tables can be emptied or recreated; types
and the functions computed columns may need (but not ones that use the group's tables) are made
first. Everything else comes back in the pass after the copy. The copy is refused if the source's
definitions can't be read, as what's dropped couldn't be made again.

Each destination's result (`SyncObjectStatus`: how many objects, what changed, what isn't copied
and what failed, with SQL Server's message) goes into the agent's status, so the Sync page shows
it, and a run that changed objects is kept in the history.

## The Sync Agent

The Sync Agent is a Windows service (`SQLServerReplicatorAgent`, *SQL Server Replicator Agent*)
that runs as LocalSystem with delayed automatic start. The app ships it in its `Agent` folder.
`SyncAgentService` installs it into `%ProgramFiles%\SQL Server Replicator\Agent` by running
`SqlServerReplicator.Agent.exe install --allow-user <SID>` elevated, which is the only UAC
prompt. The elevated process writes its outcome to a file the app reads, because the app can't
read an elevated process's output. Update, start and remove work the same way. An update copies the
new files next to the old ones before it stops the service, and puts the old version back and starts
it again if any step fails.

The agent notes its version in its own settings. When another version starts, destinations that had to
be copied again get one new try (`RetryStoppedAsync`): agents before 0.6 stopped at every new column,
which later ones follow. Each starts in the state it had before its last run stopped it, so nothing is
copied that wasn't going to be, and what still can't carry on stops again with its reason.

With Windows sign-in, the agent reaches SQL Server on its own computer as `NT AUTHORITY\SYSTEM`
and other servers as the computer's domain account, and SQL Server lets neither into databases by
default. `SyncScriptBuilder.GrantAgentAccess` makes the step the sync and bulk wizards add for
each database the agent on this computer will use: a login if there is none, a user, and
`db_owner` (nothing for a sysadmin or the database's owner), safe to run again. `ThisComputer`
decides the account; without a domain, a server on another computer gets a blocking check
instead, since it can't accept the agent's sign-in at all.

- **Store**: `%ProgramData%\SQL Server Replicator\Agent\agent.db` (SQLite) holds the groups,
  the servers they use, each destination's state and recent runs. The folder is limited to the
  system and the administrators. It must also belong to them: the agent refuses a folder that somebody
  else made or that is a link, and says how to take it over. The agent keeps its own copy of each server's password,
  encrypted with DPAPI for its own account, because it can't read the app's. The app sends a
  server again when you edit it.
- **Scheduling**: each destination runs on its group's interval, or on its own, counted from the
  end of one run to the start of the next. Paused groups and paused destinations don't run. Destinations of one group run one after another, so two runs never
  write to the same source at once; different groups run side by side, the one that has waited longest
  first. First copies never take every place, so the other groups keep syncing. *Sync now* skips the
  wait; asked for during a run, another run follows. When the computer's clock is set back, the
  planned runs move back with it.
- **Protocol**: a local named pipe (`SQLServerReplicator.Agent.v1`), one request per connection,
  one line of JSON each way. The pipe admits the system, the administrators and the user who
  installed the agent, and rejects remote clients. Requests are validated (names, tables,
  intervals, retention, members) before anything is stored, and error replies never repeat the
  request, which can carry passwords.
- **Monitoring**: `OverviewState` asks the agent for its status with every refresh. The
  dashboard, the Sync page, the tray icon and the alerts show the sync destinations next to
  publications and subscriptions, and an alert fires when the agent stops or can't be reached.
- **The Sync page's list** (`SyncViewModel`) holds one row per destination, whichever engine serves it:
  `SyncDestinationRow` for the agents' groups and `NativeSyncRow` for subscriptions, both a
  `SyncListRow`. They're grouped by source server (`SyncServerGroup`, by its id in the server list, or its
  name when it isn't there) and then by sync group or publication. `SyncServerSummary` counts what a
  server's heading says and decides its order and whether it starts open. Rows and servers stay the
  same objects from one refresh to the next, so what is open and selected does too; the list is
  only filled again when rows come, go or move.

## Backups

The Sync Agent also makes backups, because it runs while the app is closed and SQL Server Agent isn't
part of Express. SQL Server writes the files itself (`BACKUP DATABASE … TO DISK` or `TO URL`), so nothing
passes through this computer, and a plan's place is one the *servers* can reach.

- **A plan** (`BackupPlan`) has databases on any number of servers, one place, a schedule and how long to keep
  the files. A database can be in one plan only: each full backup starts a new series of
  differential ones, so two plans would keep breaking each other's.
- **Schedule** (`BackupSchedule`): full backups on chosen days at a set time, and differential ones every
  few hours counted from that time, on the clock of the agent's computer. What was missed while the computer was off is
  made up for once, right after it's back on. A failed backup is tried again after 10 minutes, then 20, up to
  every 4 hours.
- **Which kind** (`BackupRules.Choose`): a differential backup is only made when the full one it builds on
  is the agent's own and its file is still there. `differential_base_guid` in `sys.database_files` says
  which full backup SQL Server would use; when another tool made one since, the agent makes a full backup instead and
  says why.
- **The log**: a database in the full or bulk-logged recovery model keeps its log from its first full backup on, until
  the log is backed up. So the agent backs it up along with the data, unless
  another tool did so in the last week: two tools would each have only a part. These log backups keep the log
  file small; restoring to a moment between two backups isn't built.
- **Checking**: every backup is written with `CHECKSUM` and read back with `RESTORE VERIFYONLY`. One that can't
  be read is deleted and counts as failed.
- **Deleting** (`BackupRetention`): a full backup goes together with everything that builds on it, once the
  last of those is older than the plan keeps. The newest full backup and what belongs to it always stay.
  `xp_delete_file` only deletes real backups; where the agent isn't a sysadmin it deletes the file itself if it can
  reach it, after looking at how it starts. SQL Server can't delete from cloud storage, so the wizard says how many days
  a rule there has to keep files.
- **Load**: one server backs up one database at a time, and a few servers do so side by side.
- **Cloud keys** become a credential on each server (`CREATE CREDENTIAL`, named after the container or
  bucket), made by the wizard's script. They're masked like passwords, and neither the app nor the agent keeps them.
- **Setting up** (`BackupSetup`): the script makes the folders, writes a small test backup of `model` (copy-only,
  deleted right away) so that a folder SQL Server can't write to shows before the plan exists, and lets the agent's
  Windows account in with `db_backupoperator`.
- **Restoring** (`BackupSql.Restore`) always makes a new database. `RESTORE FILELISTONLY` gives the files,
  each gets a new name in the server's own data and log folders, and the script stops when the name is taken. The new database gets
  `sa`'s login as its owner, as a restored one would otherwise belong to whoever restored it.
- **Compatibility**: agents before 0.8 leave `Backups` out of their status. The page then says that the agent has
  to be updated, instead of showing an empty list.

## Sync Agents on other servers

A sync group should keep running when the app's computer is off, so the Sync Agent can also run
on a server. The app and that agent never talk directly: both connect to a **control database**,
an ordinary database on a SQL Server (or Azure SQL Database) they can both reach. This opens no
ports, works through the same firewalls as the SQL connections the agent already needs, and lets
several consoles manage the same agents.

```
 App (any computer) ──SQL──► control database ◄──SQL── Sync Agent (server)
   writes settings, commands   [replicator] schema       reads them every 5 seconds,
   reads status and runs                                 writes status, heartbeat, runs
```

**The database.** `ControlScriptBuilder` creates `replicator.agents` (each agent's settings
document and its revision), `replicator.agent_status` (its report and a heartbeat stamped with
the server's own `SYSUTCDATETIME()`, so clocks don't matter), `replicator.agent_commands` and
`replicator.agent_runs`, and two roles. `replicator_agent` may read the settings and commands,
mark commands done, and write status and runs. `replicator_console` may do everything with the
four tables. Each agent gets its own sign-in in that role: a SQL login with a generated
password, a Windows account (usually the server's computer account, `DOMAIN\SERVER$`), or a
contained user on Azure SQL Database.

**Trust.** Write access to the database must not be enough to steer an agent, so each agent has
a 256-bit key (`AgentKey`) that only it and the consoles hold. Two keys are derived from it with
HKDF: one signs (HMAC-SHA256) the settings document and every command, and one seals
(AES-256-GCM) each password the agent is given, with its place (the agent and, for example,
the server it belongs to) bound in as associated data, so a sealed value can't be moved. Settings carry a
revision that only goes up: the agent applies each revision once and never goes back. Commands
expire and are carried out once. The agent writes why it refused one, and the Sync page shows that,
also for a request it never picked up. Anything the agent can't verify is refused and reported in its
status, never used.

**Joining.** The wizard registers the agent, writes its first settings and saves a package: the
agent's files, `join.json` (the control database, the sign-in and the key), `Install.cmd`,
`Uninstall.cmd` and a README. `Install.cmd` runs `SqlServerReplicator.Agent.exe install --join`
as an administrator: the agent stores the join details encrypted with DPAPI for its own account,
and starts in control-database mode; the installer then deletes the file from the package. Installing the package again updates the
agent in place.

**Running.** `ControlLink` polls every 5 seconds: it applies a new settings revision (the groups,
their servers with the passwords unsealed, the alert email settings), carries out commands
(*sync now*, *copy again*), sends the runs that did something, and writes
its status. The app's `ControlAgentClient` reads and writes the settings as a whole; a write that
raced another console's is retried on the newer settings. An edit carries the group it started from
(`SyncGroupMerge`), so what others changed meanwhile is kept; when both changed the same thing, it is
refused. The status the app shows is the
agent's last report with the newest settings filled in, so a change shows at once. An agent not
heard from for two minutes is shown as late.

**Alerts.** An agent with email alerts sends them itself through the mail server in its
settings: when a destination starts failing and when it works again, and when it can't reach
its control database, which is the one problem no console could see.

**Removal.** An agent whose row disappeared would keep running its last settings, so removal
first writes empty settings, waits for the agent to report that it stopped its groups, and only
then deletes its rows and, if no other agent uses them, its user and login.

**Moving groups.** Every destination's position is stored in its own database
(`replicator.sync_state`), not in the agent. A group moved to another agent (by an import, or
from this computer to a server) is saved with `SyncInitialization.Resume`: the new agent checks
that the stored position and the tables are there and carries on from it. If the position is
missing, it asks for the destination to be copied again instead of guessing.

## Moving a setup

`SetupFile` writes one JSON document (`format: sql-server-replicator-setup`, version 1): the
servers, the Sync Agents on other servers, this computer's sync groups and the alert settings.
Secrets (server passwords, agent keys and passwords, the mail password) are only included with a
passphrase of at least 10 characters. Each is sealed with AES-256-GCM under a key derived from
the passphrase with PBKDF2-SHA256 (600,000 rounds, random salt); the format and version are bound
in as associated data. A wrong passphrase, a damaged file and a file from a newer version each
get a plain message that never quotes the file.

`SetupImportPlan` compares the file with this app: servers already here (same id, or same
address, sign-in and user) are matched instead of added, and everything that refers to them is
mapped. Each item says whether it can be imported and why not, and sync groups are never
selected by default, because the same group must not run on two computers.

## Installer and updates

The app is installed and updated with [Velopack](https://velopack.io). `Program.Main` calls
`VelopackApp.Build().Run()` before WPF starts, so Setup.exe, the updater and the uninstaller can
run their steps (and exit) inside the app's own executable. Setup.exe installs per user into
`%LOCALAPPDATA%\SqlServerReplicatorApp` with no administrator. That is deliberately not the data
folder (`%LOCALAPPDATA%\SQLServerReplicator`): uninstalling deletes the install folder, and a
test checks the two never match.

`UpdateService` reads the update location from Settings or, failing that, the one built in with
`-p:UpdateSource` (assembly metadata). `UpdateSource.Problem` accepts only https addresses and
full folder paths: plain http could be changed on the way, and a password in an address would
sit in plain sight. Checks run 45 seconds after start and every 12 hours; a new version is
downloaded in the background (as a delta when one is published) and applied from *Restart to update*
(refused while the app is changing a server) or when the app is opened with no other copy running.

The Sync Agent on this computer is installed into `%ProgramFiles%`, outside the app's folder, so
an update never replaces files of a running service. The app's new version brings the new
agent, and `AgentUpdateService` puts it in place the first time that version's window is open and the
agent has answered (`AgentUpdate.StartsByItself`). Windows asks for permission, and has to: the app's
folder belongs to the user, so an agent that took a new version from there unasked would let any
program of that user replace a service that runs as LocalSystem. The app tries by itself once per
version; after a refusal or a failure, *Finish update* in Settings → Updates does it. A stopped agent
stays stopped and is updated when it's started, one that another copy of the app brought in a newer
version is left alone, and a build folder never touches the installed service. Opened hidden at
sign-in, the app only shows a notification until its window is opened.

`build/pack.ps1` publishes the app and the agent self-contained for win-x64, fetches the latest
release from the update location (`vpk download`) so a delta can be made, packs the release with
`vpk pack`, and copies it to a file share with `vpk upload local`, which writes the release list
last. `vpk` is pinned in `.config/dotnet-tools.json` to the library's version.

## Security

- **Passwords at rest** are encrypted with Windows DPAPI (`CurrentUser` scope, with
  app-specific entropy). The database file is useless to another Windows account or machine.
- **Passwords in transit to scripts** are SQL parameters, never literals. They are masked in
  every preview and log, and become SQLCMD variables in exported scripts.
- **Connections** use `Encrypt=Mandatory` by default (`Strict` is available). *Trust server
  certificate* is a visible, per-server choice, not a silent default.
- **Replication agents** run under the SQL Server Agent service account by default. A
  Windows account can be entered per agent; its password is handled like any other secret.
- The app connects with `Application Name=SQL Server Replicator`, so its sessions are easy to
  spot in server monitoring.
- **The Sync Agent** keeps its passwords encrypted for the system account, in a folder only the
  system and administrators can open. Its pipe accepts local clients only: the system, the
  administrators and the user who installed it. It refuses interactive Microsoft Entra sign-in,
  which a service can't show. Windows sign-ins from the agent use the computer's account, which
  the app says on the Review page.
- **Sync Engine SQL** is generated from table metadata with quoted names, and every value is a
  parameter.
- **Agents on other servers** act only on settings and commands signed with their own key, and
  get passwords sealed with it. Their sign-in to the control database can only read their
  instructions and write status and runs. The limit: agents sharing a control database can read
  and change each other's status rows, so give agents that mustn't see each other separate
  databases. An agent's package holds its key: the app warns before saving it.
- **Setup files** hold secrets only when you choose a passphrase, and then only encrypted.
- **Updates** come only from https addresses or folders. Sign the releases with
  `build/pack.ps1 -SignTemplate` so Windows can check who made them.

## Testing

- **Unit tests** cover capabilities, naming rules, schedules, every script builder, script
  output (masking, SQLCMD export, error handling), storage (with a fake protector), error
  translation, backup schedules, retention, scripts and the agent's handling of plans, the agent's protocol and pipe, control documents and keys, agent packages, setup
  files and import plans, update locations, scheduling with a test clock, merging of edits, replacing
  the agent's files, who may own its data folder, and that the installer stays out of the app's data
  folder.
- **Integration tests** (`tests/…/Integration`) run against a real SQL Server when
  `REPLICATOR_TEST_SQL_SERVER` is set. They exercise the same builders and runner the app uses:
  - transactional replication end to end (initial snapshot, live changes, the monitor, agent
    history, commands waiting while the agent is paused, a tracer token, agent start and stop,
    reinitialization, removal during a snapshot);
  - snapshot replication of tables without primary keys;
  - changing a live publication: adding and removing tables, row and column filters;
  - what the app asks a server about itself: the snapshot folder check, server times, a db_owner
    starting a snapshot, a restored database's owner, and conflicts with spatial columns;
  - merge replication: two-way sync, filters, conflicts (keep the winner and use the losing
    version), upload-first reinitialization and removal while subscribed;
  - a peer-to-peer topology: two nodes from a backup, two-way sync, conflict detection, a third
    node added later, and every node removed again;
  - a remote distributor, with `REPLICATOR_TEST_SQL_SERVER2` set: a second server publishes
    through the first server's distributor, replicates, and disconnects;
  - pull subscriptions and the bulk planner;
  - removal while agents are busy;
  - the runner's secret handling, stop-at-first-error and cancellation;
  - friendly errors for unreachable servers;
  - email alerts from SQL Server: Database Mail, the operator, replication alerts and thresholds
    set up, set up again with changes, and removed. The test puts back the server's own alert
    settings afterwards;
  - the Sync Engine: one-way sync (first copy, then only changes; a destination that already has
    the data), two-way sync (changes both ways that never come back, changes from one member
    reaching the others, on the second server when there is one), conflicts under each policy
    with the conflict log read and dismissed, and the Sync Agent running groups in the test
    process;
  - backups: full, differential and log backups that are restored as new databases, another tool's backup in
    between, a file that is gone, places SQL Server can't write to, deleting old files, stopping
    halfway, and a sign-in with only the rights the wizard grants;
  - groups moved to another agent, one-way and two-way, which carry on where they stopped and
    keep the changes made on both sides in the meantime;
  - an agent managed through a control database: the database probed before and after setup,
    the agent joining, groups saved and run, commands, the agent's login refused everything but
    its part, settings changed outside the app refused and repaired,
    email alerts for a failing destination, its recovery and a lost control database, and
    removal down to the login.

  The fixture removes every database, agent job and distributor entry it creates, even after
  a failure. The tests are serialized because they share the server's distributor.
