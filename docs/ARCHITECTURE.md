# Architecture

SQL Server Replicator is a WPF desktop app on .NET 10. It drives SQL Server's own replication
through the documented replication system stored procedures, and adds its own **Sync Engine**
for what native replication can't do, run by the **Sync Agent** Windows service. This page
explains how the pieces fit together and why they were built that way.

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
| **Core** | Models (servers, publications, tables, monitoring); capability rules (what each edition and version can do); table eligibility; prerequisite checks; and the **script builders**, which turn a request ("publish these tables to those servers") into an ordered list of T-SQL steps. Pure .NET with no I/O, so all of it is unit-tested. |
| **SqlServer** | Everything that talks to SQL Server. `ServerInspector` reads a server's version, edition, Agent state, distribution role, databases and tables. `ScriptRunner` executes scripts. `ReplicationMonitor` and `ReplicationOverviewService` read replication health, `ReplicationDetailsReader` reads the details of one publication or subscription, and `MergeConflictReader` reads merge conflicts. `SqlErrorTranslator` turns errors into plain language. |
| **Storage** | The local store in `%LOCALAPPDATA%\SQLServerReplicator\replicator.db`: registered servers, the activity log and settings. Passwords are encrypted with DPAPI before they are written. |
| **Sync** | `SyncEngine`, which copies data and changes for one destination of a sync group, and `AgentClient` with the protocol the app and the agent share. `AgentStatusText` turns the agent's reports into health and plain words. |
| **Agent** | The Sync Agent: a .NET generic host run as a Windows service. `SyncAgent` schedules the runs, `AgentStore` keeps the groups in SQLite, `AgentPipeServer` answers the app, and `ServiceInstaller` installs, starts and removes the service. |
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
  gets its own `:CONNECT`, and steps allowed to fail run under `:on error ignore`.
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
- The database has an invalid owner. The publication wizard adds a step to fix this.
- No distributor is configured. With a remote distributor the publisher's own SQL Server Agent
  doesn't matter, because the agents run on the distributor.
- The server was registered by an IP address or alias instead of its `@@SERVERNAME`.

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
*Keep the winner* removes the conflict record (`sp_deletemergeconflictrow`). *Use the losing
version* updates the row from the conflict table and removes the record in one transaction.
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
entry with a friendly message instead of failing the whole refresh.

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
  message, not dozens.
- Warnings (for example a delay over the threshold) and *works again* messages are optional.
- A server that can't be read leaves its items' alerts as they were. It doesn't clear them.

`AlertService` (App) shows the alerts as Windows notifications through a tray icon
(`TrayService`). At most three appear at once, and more become one summary. It can also email
them through the person's own mail server with MailKit (`EmailSender`), using STARTTLS or SSL,
and signing in if a user name is given. The SMTP password is stored with DPAPI like server
passwords. Problems that already exist when the app starts are shown, but not emailed, because
the previous run most likely sent them. With *Keep watching when the window is closed*, closing
the window hides it in the tray, and **Exit** in the tray menu quits.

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

The bulk wizard uses `BulkReplicationPlanner`. It checks the whole plan up front: every
database has tables to replicate, names are valid, each database gets its own destination, and
nothing replicates into itself. It then builds a single script that
publishes each selected database and subscribes every destination. In Sync Engine mode it
builds one one-way sync group per database instead.

Wizards that end with the Sync Agent add one more step after the script: `ExecutionStep` runs a
`FinalAction` that hands the planned groups to the agent. The script is idempotent, so if the
agent refuses, running the wizard again is safe.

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

A failed run changes nothing, so it is simply repeated at the next interval. If a destination
falls further behind than the source keeps changes (`CHANGE_TRACKING_MIN_VALID_VERSION`), if
tracking was switched off and on again (the engine compares the ids of the tracking tables), or
if its tables no longer have the source's columns, the destination is marked to be copied again
instead of being synced with gaps.

**Two-way groups** are a hub: the source and each destination sync with each other, and the
source passes changes on to the other destinations. Every write carries a
Change Tracking context (`SyncContext`), so the engine can tell its own writes from everyone
else's: changes are never sent back where they came from. Rows changed on both sides since the
last run are settled by the group's policy (source wins, destination wins, or latest change wins
by commit time, which Change Tracking records in UTC); the losing change is dropped from its
staging table and written to `replicator.sync_conflicts` with its values. Writes happen inside
the snapshot transactions, so a row changed while a run is in progress stops the run (error 3960)
instead of being overwritten; the next run picks it up. Identity columns get their own range per
destination (`IdentityRanges`: a block of 100,000,000 values for `int` and 10¹⁵ for `bigint`,
counted down from the type's maximum), so rows inserted in different places never collide.

## The Sync Agent

The Sync Agent is a Windows service (`SQLServerReplicatorAgent`, *SQL Server Replicator Agent*)
that runs as LocalSystem with delayed automatic start. The app ships it in its `Agent` folder.
`SyncAgentService` installs it into `%ProgramFiles%\SQL Server Replicator\Agent` by running
`SqlServerReplicator.Agent.exe install --allow-user <SID>` elevated, which is the only UAC
prompt. The elevated process writes its outcome to a file the app reads, because the app can't
read an elevated process's output. Update, start and remove work the same way.

- **Store**: `%ProgramData%\SQL Server Replicator\Agent\agent.db` (SQLite) holds the groups,
  the servers they use, each destination's state and recent runs. The folder is limited to the
  system and the administrators. The agent keeps its own copy of each server's password,
  encrypted with DPAPI for its own account, because it can't read the app's. The app sends a
  server again when you edit it.
- **Scheduling**: each destination runs on its group's interval, counted from the end of one run
  to the start of the next. Destinations of one group run one after another, so two runs never
  write to the same source at once; different groups run side by side. *Sync now* skips the wait.
- **Protocol**: a local named pipe (`SQLServerReplicator.Agent.v1`), one request per connection,
  one line of JSON each way. The pipe admits the system, the administrators and the user who
  installed the agent, and rejects remote clients. Requests are validated (names, tables,
  intervals, retention, members) before anything is stored, and error replies never repeat the
  request, which can carry passwords.
- **Monitoring**: `OverviewState` asks the agent for its status with every refresh. The
  dashboard, the Sync page, the tray icon and the alerts show the sync destinations next to
  publications and subscriptions, and an alert fires when the agent stops or can't be reached.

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

## Testing

- **Unit tests** cover capabilities, naming rules, schedules, every script builder, script
  output (masking, SQLCMD export, error handling), storage (with a fake protector) and error
  translation.
- **Integration tests** (`tests/…/Integration`) run against a real SQL Server when
  `REPLICATOR_TEST_SQL_SERVER` is set. They exercise the same builders and runner the app uses:
  - transactional replication end to end (initial snapshot, live changes, the monitor, agent
    history, commands waiting while the agent is paused, a tracer token, agent start and stop,
    reinitialization, removal during a snapshot);
  - snapshot replication of tables without primary keys;
  - changing a live publication: adding and removing tables, row and column filters;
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
    process.

  The fixture removes every database, agent job and distributor entry it creates, even after
  a failure. The tests are serialized because they share the server's distributor.
