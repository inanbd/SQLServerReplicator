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

## Milestone 2: more native replication (version 0.2, this release)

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
  on and the app running (it can keep running in the notification area). The Windows Service
  in milestone 3 will take them over.
- Email alerts from SQL Server need SQL Server Agent on Windows. Express and Azure SQL
  Database have no SQL Server Agent, and SQL Server Agent on Linux doesn't raise alerts.
- Alerts to Microsoft Teams are not built yet (see *Later*).
- Express and Azure SQL Database can be subscribers, but not sources (a SQL Server limitation
  that milestone 3 works around).

## Milestone 3: the sync engine for sources SQL Server can't publish from

SQL Server Express and Azure SQL Database cannot be replication publishers. Milestone 3 adds a
custom engine for them:

- Captures changes with **Change Tracking**, which is available in every edition, Express and
  Azure SQL Database included. **Change Data Capture** is used where it is available and
  column history is needed.
- Runs as a **Windows Service** (*SQL Server Replicator Agent*), so syncing continues when
  the app is closed. The app installs, configures and monitors it.
- Uses the same wizards, dashboard and activity log as native replication. The capability
  rules pick the engine automatically, and the user sees one consistent experience.

## Later

- **MSIX installer** with code signing and automatic updates.
- **Import and export** of server lists and replication setups, so teams can share a
  configuration. The store is local to each machine today.
- **Alerts to Microsoft Teams** and other chat tools, next to the Windows notifications and
  emails.
- **UI tests on Windows** (for example with FlaUI) in CI, next to the existing unit and
  integration tests.
