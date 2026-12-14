# Roadmap

## Milestone 1: console and transactional replication (version 0.1, this release)

- Register any number of servers: Windows, SQL login and Microsoft Entra ID sign-in, with
  passwords encrypted by DPAPI.
- One dashboard for the health of every publication and subscription on every server.
- Wizards for setting up distribution, creating transactional and snapshot publications,
  adding push and pull subscriptions, and bulk replication of many databases at once.
- Every change previewed as T-SQL, exportable as a SQLCMD script, and recorded in the
  activity log.
- Day-to-day actions: start or stop agents, new snapshot, reinitialize, remove.
- Unit tests, and integration tests against a real SQL Server.

### Known limits of 0.1

- Distribution is set up locally: each publisher is its own distributor. Publishers that
  already use a remote distributor are still monitored when that distributor is registered
  in the app.
- A publication's tables are chosen when it is created. Adding or removing tables later, and
  row or column filters, come in milestone 2.
- Merge and peer-to-peer are shown in the wizards as "coming in a later version".
- Express and Azure SQL Database can be subscribers, but not sources (a SQL Server limitation
  that milestone 3 works around).

## Milestone 2: more native replication

- **Merge replication**: publications, subscriptions, conflict resolution policies and a
  conflict viewer.
- **Peer-to-peer replication** (Enterprise edition): a topology wizard that sets up and
  extends the peer ring, with conflict detection.
- **Change existing publications**: add or remove tables, and row and column filters.
- **Remote distributor**: a dedicated distribution server shared by several publishers.
- **Better monitoring**: latency measured with tracer tokens, undistributed commands,
  history charts, and alerts by email or Microsoft Teams when a subscription falls behind or
  an agent fails.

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
- **UI tests on Windows** (for example with FlaUI) in CI, next to the existing unit and
  integration tests.
