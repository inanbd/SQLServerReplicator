# Roadmap

## Milestone 1: console and transactional replication (version 0.1, done)

- Register any number of servers: Windows, SQL login and Microsoft Entra ID sign-in, with
  passwords encrypted by DPAPI.
- One dashboard for the health of every publication and subscription on every server.
- Wizards for setting up distribution, creating transactional and snapshot publications,
  adding push and pull subscriptions, and bulk replication of many databases at once.
- Every change previewed as T-SQL, exportable as a SQLCMD script, and recorded in the
  activity log.
- Day-to-day actions: start or stop agents, new snapshot, reinitialize, remove.
- Unit tests, and integration tests against a real SQL Server.

## Milestone 2: more native replication (version 0.2, done)

- **Change existing publications**: add or remove tables, and row and column filters, on a
  running publication.
- **Merge replication**: publications with a conflict policy, column-level tracking and a
  retention period; push and pull subscriptions; reinitialization that uploads subscriber
  changes first; and a conflict viewer that keeps the winner or swaps in the losing version.
- **Peer-to-peer replication** (Enterprise and Developer editions): a topology wizard that
  copies the data to new nodes from a backup, chooses the conflict policy (including last
  writer wins on SQL Server 2019 CU13 and later), adds nodes later and removes them.
- **Remote distributor**: a dedicated distribution server shared by several publishers, with
  version and password checks, and the SQL Server 2025 certificate option.
- **Better monitoring**: delay measured with tracer tokens leg by leg, changes waiting at the
  distributor, agent history with a delay chart, and merge sessions.
- **Alerts**: Windows notifications and emails from the app when replication starts failing
  and when it works again, and a wizard that has SQL Server Agent email the replication alerts
  through Database Mail, even when the app isn't running.

### Known limits of 0.2

- Alerts from the app are found during the status refresh, so they need automatic refresh
  on and the app running (it can keep running in the notification area).
- Email alerts from SQL Server need SQL Server Agent on Windows. Express and Azure SQL
  Database have no SQL Server Agent, and SQL Server Agent on Linux doesn't raise alerts.
- Alerts to Microsoft Teams are not built yet (see *Later*).
- Express and Azure SQL Database can be subscribers, but not sources (a SQL Server limitation
  that the Sync Engine in milestone 3 works around).

## Milestone 3: the Sync Engine (version 0.3, this release)

Native replication can't publish from SQL Server Express or Azure SQL Database, and it needs a
distributor and SQL Server Agent. The Sync Engine needs neither:

- **Change Tracking** finds the changed rows. It is available in every edition, Express and
  Azure SQL Database included. Each run reads the changes inside a snapshot transaction, stages
  them at the other side and applies them in one transaction with the version they bring the
  database up to, so a failed run changes nothing and is simply repeated.
- **One-way sync**: destinations follow the source, with optional row and column filters. The
  first run copies every row (or, for a destination that already has the data, only later
  changes are synced).
- **Two-way sync**: the source and every destination accept changes, and the source passes each
  one on to the others. When the same row changes in two places between runs, the policy decides
  (source wins, destination wins, or latest change wins), and the losing change is kept for
  review. Each destination gets its own range of identity values.
- **The Sync Agent**, a Windows service on the app's computer, runs the groups on their interval
  while the app is closed. The app installs, updates, starts and removes it with one UAC prompt,
  and talks to it over a local named pipe.
- **In the app**: a *New sync group* wizard, a Sync Engine mode in *Replicate databases* (chosen
  automatically for sources that can't publish), a *Sync* page with actions and the conflict
  list, sync health on the dashboard, and alerts when a destination or the agent fails.

### Known limits of 0.3

- The Sync Agent runs on the computer with the app. It syncs while that computer is on,
  whether or not the app is open. It can't be installed on another server from the app yet.
- Two-way conflicts can be reviewed and dismissed, but not applied: there is no *use the losing
  version* as there is for merge.
- In two-way groups, a parent row deleted in one place while a child row is added for it in
  another stops the sync with a foreign key error until the rows are fixed by hand.
- Schema changes at the source are not synced. A destination whose tables no longer match is
  marked to be copied again (*Copy the data again* or *Recreate the tables and copy again* on
  the Sync page).
- Tables need a primary key. Memory-optimized tables, FileTables, system-versioned (temporal)
  tables and columns of user-defined CLR types can't be synced (`geography`, `geometry` and
  `hierarchyid` can).
- The bulk wizard creates one-way groups; create two-way groups with *New sync group*.
- A sync group has one destination database per server per wizard run; run *Add destinations*
  again for more.
- Alerts about sync groups come from the app's status refresh, like every other alert from the
  app: they need the app running, at least in the notification area.

## Later

- **Remote Sync Agents**: install and manage the agent on another Windows server, for syncs
  that must keep running when this computer is off. Alerts sent by the agent itself.
- **Change Data Capture** as a second change source for the Sync Engine, where column history is
  needed.
- **MSIX installer** with code signing and automatic updates.
- **Import and export** of server lists and replication setups, so teams can share a
  configuration. The store is local to each machine today.
- **Alerts to Microsoft Teams** and other chat tools, next to the Windows notifications and
  emails.
- **UI tests on Windows** (for example with FlaUI) in CI, next to the existing unit and
  integration tests.
