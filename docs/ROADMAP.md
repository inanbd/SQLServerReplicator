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

## Milestone 4: agents on other servers, moving setups, installer (version 0.4, done)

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

## Version 0.8: backups

- **Backup plans**: databases on one or many servers, Express included, are backed up on a schedule. Full
  backups on chosen days and differential ones every 1 to 24 hours in between; a week and 4 hours to start with.
- **Four places**: a folder on each server, a shared network folder, Azure Blob Storage, or Amazon S3 and
  storage that works like it.
- **Run by the Sync Agent**, also while the app is closed. Each backup is checked, failed ones are tried again,
  the log is kept short, and old files are deleted without breaking a backup that still needs them.
- **Restore as a new database**, from the list of backups or from any backup file. Nothing is overwritten.
- **A Backups page** by server, like the Sync page, with *Back up now* for a database, a server or a plan.
  The dashboard, the tray icon and the alerts include backups.
- **The dashboard fits narrow windows**: its headline and numbers were cut off there.

### Known limits of 0.8

- You can restore to the moment of a full or differential backup, not to a moment in between. The log
  backups keep the log file small.
- System databases (`master`, `msdb`) aren't included, so logins and jobs aren't either.
- Only the Sync Agent on the app's computer makes backups, not agents on other servers. That computer has to be on;
  backups it missed are made up for when it's back.
- Files in the cloud aren't deleted by the app: give the storage a rule for that. The wizard says after how many days.
- A backup in the cloud is one file of up to about 195 GB, compressed.
- Azure Blob Storage and S3 were built from Microsoft's documentation and haven't been tried with a real account
  yet. Neither have servers on Linux.
- Exported setups don't contain backup plans.

## Version 0.7: the Sync page by server, one update, and objects for one destination

- **The Sync page lists databases by source server.** Each server folds to one line that says how its
  databases are doing. Servers with problems come first and start open. The list can be narrowed to
  what needs attention or is paused, and a server's menu syncs, pauses or resumes everything the
  Sync Engine takes from it.
- **Both engines in one list**: databases that SQL Server's own replication keeps up to date are on the
  Sync page too, and every row says which engine it uses.
- **One update for the app and the Sync Agent.** Settings → Updates is the only place: after the app
  has updated itself it updates the Sync Agent on this computer too, with one Windows permission
  prompt. *Finish update* is there when the prompt was refused.
- **Destinations that had to be copied again try again after an update** of the agent. Agents before
  0.6 stopped at every new column at the source; newer ones add the column and carry on.
- **A destination's own objects.** *Edit this destination* chooses the procedures, functions, views,
  triggers, indexes and constraints of that destination: the same as the group, its own choice, or
  only the tables.
- **Row filters of a destination are a list** with a search box. The filter of a table opens when you
  ask for it, instead of a text box for every table.

### Known limits of 0.7

- Agents on other servers are still updated by installing their package again.
- Triggers are chosen all together, not one by one.
- The Sync page shows how often the Sync Engine syncs a database, but not the schedule of SQL Server's
  replication agents. Those are also started and stopped one by one, not from a server's menu.

## Version 0.6.1: fixes from a full test

No new features: the whole app was tested against SQL Server 2025, and what went wrong was fixed.

- **Two-way groups**: a run that fails or is stopped no longer leaves an identity counter in another
  database's range. A failure on one side loses no changes and no conflicts, and changes users make
  while a new copy commits reach the source. *Latest change wins* goes by when a change was made,
  not when it was synced.
- **Rows that move**: a row moved to a new parent keeps the rows below it when the old parent is deleted
  with `ON DELETE CASCADE`, tables that point at each other sync, and a deleted row's unique value
  can be used again in the same run.
- **`TRUNCATE TABLE` is noticed**: one-way groups copy the table again, two-way groups stop and ask.
- **Column changes**: a column that takes an old column's name gets its own values, columns a failed run
  didn't fill in are filled in by the next one, and a narrowed column waits for the rows to fit. A
  row that doesn't fit is named with its table, column and key.
- **Destinations that already have the data** get the tables and columns they lack and every change
  since they were added, also after a move.
- **Objects**: the destination's own objects with a wanted name are left alone and reported, copies stay
  when their source can't be read, and renamed or moved modules are followed.
- **Many tables**: a run's version check takes one query, not one per table.
- **Sync Agent**: a failed update puts the old version back, every group gets its turn while first copies
  run, two people editing a group keep each other's changes, and requests the agent refuses are
  shown.
- **Native replication**: subscribers of publications without `immediate_sync` get added and changed
  tables, setting up distribution again does what an unfinished setup left out, a step stopped by a
  deadlock runs again, and replication someone stopped shows as paused.
- **Merge conflicts** can be settled in tables with computed columns, without touching the conflicts of
  other subscribers.
- **The app**: lists are read again after every action, a refresh never selects another item in place of
  the chosen one, and saved SQLCMD scripts run as they are in sqlcmd.

### Known limits of 0.6.1

- On SQL Server 2025, a `db_owner` who isn't a sysadmin may be unable to start a snapshot, because the
  connection to the distributor doesn't trust the server's certificate.
- Pull agents run at the subscriber, so the app can't see when someone stopped one.
- Rows that an older version lost aren't found by themselves; *Copy again* brings them back.

## Version 0.6: column changes, editing and the tray icon

- **Column changes without copying again**: columns added, changed, renamed or dropped at the
  source are added, altered, renamed or dropped at the destinations by the next run, and new
  columns are filled in from the source, in one-way and two-way groups. Indexes, statistics,
  defaults, check constraints, foreign keys and computed columns that use a changed column are
  dropped and made again around the change; schema-bound views the agent copied are made again
  by the objects pass. Only columns the engine knows came from the source are changed: columns
  added at a destination are never touched, and before the first record only missing columns are
  added. Each change is listed in the Sync page's history, for example "Added column Discount to
  dbo.Orders".
- **Edit sync groups from the Sync page**: name, schedule, how long changes are kept, the
  conflict rule of two-way groups, and the tables with their row and column filters. Nothing is
  copied again as a whole: each destination's next run copies only the tables that were added,
  whose row filter changed or that are missing there, inside the run's transaction, deleting the
  rows that no longer match and updating the rest in place. Review lists what changes, from what
  to what, and the T-SQL for the source when it needs any.
- **Edit one destination**: pause it while the rest of the group goes on, give it its own
  schedule, give it row filters of its own on top of the group's (one-way groups), or move it to
  another database, which then gets a first copy.
- **The app's icon stays in the notification area while the Sync Agent runs** on this computer,
  with the agent's state, the Sync page and starting a stopped agent in its menu. Closing the
  window leaves the app there. **Start with Windows** (Settings, or the icon's menu) opens it
  hidden at sign-in; it turns itself on once the agent is installed, until you set it. Starting
  the app again brings the running copy forward instead of opening a second one.

### Known limits of editing

- Two-way groups can't have destinations with row filters of their own.
- Tables taken out of a group stay at the destinations with their rows, and a database a
  destination moved away from is left as it is.
- A table added to a two-way group is copied from the source: rows the destination already had
  in a table of that name are replaced by the source's.
- Merging destinations of several groups into one group isn't offered.
- Sync Agents older than 0.6 can't take a destination's own settings or a move (the app says to
  update them first), and copy the whole group again after its tables or filters change.

### Known limits of column changes

- A new primary key or identity column, or a key column with a new type, still needs a copy with
  the tables recreated; the run says so.
- A schema-bound view or function the agent didn't copy stops a change to a column it uses,
  until it's dropped or loses `WITH SCHEMABINDING`; the run says which.
- XML, spatial and full-text indexes on a changed column aren't made again; the run asks for
  them to be dropped first.
- A column renamed at the source in a group with a column filter drops out of the filter; add it
  again in the group's tables.
- A NOT NULL column added at a two-way destination keeps allowing nulls if rows written there
  meanwhile have no value.

## Version 0.5: procedures, views and other objects

- **Sync groups copy objects as well as rows**: procedures, functions, views, triggers,
  user-defined types (alias and table types), sequences and synonyms, and the tables' indexes,
  unique constraints, check constraints, foreign keys and sequence defaults.
- **Chosen in the wizard**: a new *Objects* step lists the source's objects with the ones that
  belong with the chosen tables ticked (what uses them, directly or through other objects, and
  what those need), with a reason for each. *Also take objects created at the source later*
  keeps new ones coming. Existing groups get the same step from the Sync page
  (*Procedures, views and other objects…*), and the bulk wizard has one tick box for everything.
- **Kept up to date**: each run compares a cheap fingerprint of both databases' objects and only
  reads them when something changed (and every six hours regardless). Changed modules are
  altered in place, keeping the permissions granted at the destination; types and other objects
  that can't be altered are dropped and made again, with schema-bound views and functions in the
  way moved aside and made again. Objects dropped at the source are dropped at the destinations
  only if the agent made them: it notes each one in `replicator.sync_objects`, and never touches
  the destination's own objects. At a destination added as already having the data, identical objects
  are noted as the agent's, so later changes follow.
- **Triggers by direction**: one-way copies get them switched off, because what they do at the
  source arrives with the synced rows. Two-way copies keep them on, with a first line that skips
  the changes the Sync Engine applies (it marks its own sessions with `SESSION_CONTEXT`), so a
  change is handled by triggers once, where it was made.
- **Two-way sequences** start in each destination's own range at the top of the type, as identity
  columns do, so numbers taken in different databases don't collide.
- **Foreign keys at destinations**: deletes and updates are applied in an order that keeps them
  valid, and a row that's still referenced waits until the updates of the same run have moved
  what points at it.
- **The Sync page** shows where each destination's objects stand, which ones couldn't be copied
  and why (SQL Server's own message), and which aren't copied (encrypted, CLR, using a column
  that isn't synced, or a name the destination already uses for its own object).

### Known limits of 0.5

- Encrypted modules, CLR objects and natively compiled modules aren't copied; the wizard and the
  Sync page say which.
- Tables at the destinations keep base types for columns declared with an alias type.
- Code is copied as written, so a procedure or view that names a table renamed at the
  destinations still uses its source name. Triggers are moved to the renamed tables.
- At the source of a two-way group, triggers still run for changes that come from destinations
  (only the copies at destinations skip the Sync Engine's changes).
- A function used by a computed column or a plain default at a destination can't be changed there; the
  Sync page names the column.
- An object encrypted at the source after it was copied keeps its last copy.
- With `ON DELETE CASCADE` keys, a row moved to a new parent that also takes over a unique value of the
  deleted parent loses the rows below it at the destination (*Copy again* brings them back).
- A table emptied with `TRUNCATE TABLE` between adding a destination that already has the data and its
  first run isn't noticed.
- Permissions, users, roles, statistics, full-text indexes and partitioning aren't copied.
- A one-way copy's sequence follows the source's position at most every six hours (or on the
  next object change), not with every number taken.
- Foreign keys are copied only between the group's tables, and not to a table whose rows are
  filtered. Indexes, check constraints and keys that use a column that isn't synced are skipped.
- Agents older than 0.5 sync the rows of a group but don't copy its objects; Review warns about it.

## Later

- **Change Data Capture** as a second change source for the Sync Engine, where column history is
  needed.
- **Point-in-time restore**: log backups every few minutes, and restoring to any moment.
- **Backups by agents on other servers**, so the app's computer needn't be on.
- **Alerts to Microsoft Teams** and other chat tools, next to the Windows notifications and
  emails.
- **Updating agents on other servers from the app**, without installing their package again.
- **Per-agent isolation in a control database**, so agents can't see each other's status.
- **UI tests on Windows** (for example with FlaUI) in CI, next to the existing unit and
  integration tests.
