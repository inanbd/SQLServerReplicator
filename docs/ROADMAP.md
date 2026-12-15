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

## Milestone 3: the Sync Engine (version 0.3, done)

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
  whether or not the app is open. (Milestone 4 adds agents on other servers.)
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

## Milestone 4: agents on other servers, moving setups, installer (version 0.4, this release)

- **Sync Agents on other servers**, managed from the app through a **control database** on a
  SQL Server or Azure SQL Database that both sides reach, so no new ports are opened. A wizard
  creates the database's tables and roles, gives the agent its own sign-in (a generated SQL
  login, a Windows account such as the server's computer account, or a contained user on Azure
  SQL Database) and saves a package with the agent, its join file and `Install.cmd`. Every
  setting and command the agent acts on is signed with a key only the agent and the app know,
  and the passwords it's given are sealed with it, so write access to the database alone can't
  steer the agent. In Settings each agent shows its health; you can turn its email alerts on or
  off, repair its settings, save its package again, or remove it (its groups stop first, then
  its sign-in is removed). Sync groups are added to it from the same wizards as for this
  computer, and its destinations show on the dashboard and the Sync page.
- **Alerts from the agent itself**: it emails when a destination starts failing and when it works
  again, and when it can't reach its control database, so problems are reported even when no
  app is open.
- **Export and import** of a setup: servers, Sync Agents on other servers, this computer's sync
  groups and the alert settings, in one file with passwords encrypted under a passphrase. The
  import shows what's in the file, matches servers that are already here, and lets you choose.
  Sync groups taken from another computer resume where they stopped instead of copying
  everything again.
- **Setup.exe and automatic updates** with Velopack: a per-user install with no administrator,
  shortcuts and an uninstaller; updates from an https address or a file share, checked
  automatically, downloaded as deltas and applied on restart. `build/pack.ps1` makes a release.

### Known limits of 0.4

- In a control database, an agent can read and change the status and run rows of the other
  agents that use the same database (SQL Server has no simple per-row permission for this). It
  can't change their settings or commands, which are signed, or read their passwords, which are
  sealed with each agent's own key. Use separate control databases for agents that mustn't see
  each other's status.
- An agent on another server notices new settings within seconds, but it updates to a new
  version only when its package is installed again. The app says when an agent runs an older
  version.
- The app needs to reach the control database itself to manage the agent; there is no relay.
- When sync groups move to another computer with an import, remove them on the old computer
  first (the import reminds you): two agents running the same group would sync it twice.
- `Setup.exe` and the updates are signed only if you pass a signing command to
  `build/pack.ps1`; otherwise SmartScreen warns about the installer. Updates come only from
  https addresses or file paths.
- Uninstalling the app leaves the Sync Agent on this computer installed; remove it in Settings
  first if it isn't needed any more.
- Alerts to Microsoft Teams are not built yet (see *Later*).

### 0.4.1: the first run on Windows

Everything up to 0.4.0 was built and tested on Linux, where the WPF app can be compiled but not
run. Running it on Windows 11 with SQL Server 2025 Standard found, and 0.4.1 fixes:

- **Every wizard's Review step closed the app** (a style its template couldn't find). A unit test
  now checks the resource lookups that only fail on Windows.
- **Snapshots failed on a default SQL Server 2025 installation**: SQL Server Agent can't write to
  the instance's own ReplData folder. The app now checks the snapshot folder as the Snapshot Agent
  would, and fixes it on this computer with one administrator prompt.
- **Sync groups on a server reached with Windows sign-in couldn't start**: the Sync Agent's account
  isn't let into databases by default. The wizards now give it access.
- A self-signed certificate on a new local SQL Server can be trusted with one click when adding it.
- Screen readers now hear names for lists, fields and buttons, not class names.
- The installer, an update from 0.4.0 to 0.4.1 (a 567 KB delta), the agent's update and the
  uninstall were all tried for real; the uninstall keeps your data.

## Later

- **Change Data Capture** as a second change source for the Sync Engine, where column history is
  needed.
- **Alerts to Microsoft Teams** and other chat tools, next to the Windows notifications and
  emails.
- **Updating agents on other servers from the app**, without installing their package again.
- **Per-agent isolation in a control database**, so agents can't see each other's status.
- **UI tests on Windows** (for example with FlaUI) in CI, next to the existing unit and
  integration tests.
