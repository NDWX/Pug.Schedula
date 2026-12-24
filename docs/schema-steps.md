# Schema steps

How the schedule store's schema (the tables of the `Pug.Schedula.Data.Postgres` and
`Pug.Schedula.Data.SQLite` providers) is organized, changed, released and applied. The decisions
behind it are D36 in [`DECISIONS.md`](DECISIONS.md).

## Releases, plans and steps

The schema follows the model of the Sqetch migration tool:

- **A release** is named after the package version that ships it: a semantic version such as `0.1.0`
  or `0.2.0-beta.1`, without build metadata. A release is assigned only when that version is
  released. Each release closes with a **marker step**, with the identity `<release>/schema-release`,
  whose three SQL files are in the provider project under `Schema/releases/<release>/`:
  `schema-release.deploy.sql`, `schema-release.verify.sql` and `schema-release.rollback.sql`. The
  marker's deploy writes the release's name into the one row (identifier 1) of the `schedulingSchema`
  table; its verify raises an error unless that row names the release; its rollback restores the
  previous release's name, or deletes the row for the first release. The marker is how a database
  records its release, however it was migrated. Each marker is **guarded by the release the database
  must hold before it**: a later release's deploy is
  `update schedulingSchema set release = '<new>' where identifier = 1 and release = '<previous>'`, so on a
  database at any other release it changes no row and its verify fails the step; the first release's
  deploy inserts the row, which the table's primary key refuses when the database already records a
  release; and each rollback changes the row only while it names the release being rolled back.
  **A release's marker files are frozen like its plans' steps**, and the lock hashes them. They are
  written once, when the release is assigned, by the command
  `dotnet run --project build/Pug.Schedula.SchemaFiles -- release-markers` (or `pwsh build/build.ps1
  -Stage release-markers`), from the provider's template, its `ISchemaReleaseMarker` (`Deploy`,
  `Verify` and `Rollback`); the command writes the files of every release lacking them and never
  overwrites a file. The manifest reads the files and never the template, so a later change to the
  template shapes only the markers of later releases, and a manifest refuses a release whose marker
  files are missing, naming the command. The fourth member, `Precondition`, is not a step: the file for
  database administrators runs it first, so it may change in any version (see "Applying the schema").
- **A plan** groups the steps of one schema change, one issue or task, in the order they run. Its
  name is kebab-case. A plan may require other plans: each required plan must come earlier in the
  manifest, and a released plan may not require an unreleased one.
- **A step** has a kebab-case name and three SQL files per provider, in the provider project:
  `Schema/plans/<plan>/<step>.deploy.sql`, `Schema/plans/<plan>/<step>.verify.sql` and
  `Schema/plans/<plan>/<step>.rollback.sql`. The provider's project file embeds every `Schema/**/*.sql`
  file under a logical name that is its path in the project (`Schema/plans/<plan>/<step>.<kind>.sql`,
  and `Schema/releases/<release>/schema-release.<kind>.sql` for a marker), so a new file needs no
  project change. The SQL is read with its line endings turned into LF, and `.gitattributes` keeps
  `*.sql` and `*.lock` files at LF.

**A step's identity** is `plan/step`, for example `schedule-store/occurrence-table`. It is fixed when
the step is written and never names a release, so the entry that a migration tool's journal keeps for
the step never changes when the step's plan is released. The marker steps are the only identities of
another shape (`0.1.0/schema-release`); a release name is never kebab-case, so the two cannot collide.

**A step's script** (`SchemaStep.Script`) is its deploy SQL, a blank line, then its verify SQL. It is
the one composition of a step's SQL, and every consumer that applies steps uses it: the DbUp adapters,
`GetSchemaUpgradeScripts()` and the file for database administrators. The verify therefore runs in the
deploy's transaction, so a deploy that did not take effect fails its verify and rolls the whole step
back.

**The DDL is provider-specific.** Each provider keeps its own SQL files and its own manifest, with the
same plan and step names on both (`SchemaManifestTests` checks that both manifests list the same
plans, steps and requirements). Only the loader types are shared: `SchemaStep`, `SchemaPlan`,
`SchemaRelease`, `SchemaManifest`, `ISchemaReleaseMarker` and the internal `SchemaLock`, in the
`Pug.Schedula.Data.Schema` project, which holds no SQL of its own.

**The manifest** is each provider's `ScheduleStoreSchema.Manifest`
(`Pug.Schedula.Data.Postgres.ScheduleStoreSchema`, `Pug.Schedula.Data.SQLite.ScheduleStoreSchema`):
the releases in order, each with its plans, then the plans no release has shipped yet. The manifest,
not the file names, decides the order the steps run in and their names. The `.sql` files hold SQL
only; the reasons for the schema's shape are written as comments in `ScheduleStoreSchema.cs`, beside
the step they explain. The manifest is built and validated on first use, and reports every problem it
finds (a name not in kebab-case, a duplicate plan, step or release, a release not named after a later
version than the release before it, a missing or later requirement, a missing resource, an empty deploy,
a plan without steps, a release without plans) at once, in one
`InvalidOperationException`.

**Today** one release has shipped, `0.1.0`, the first, and it holds every plan, on both providers; no
plan is unreleased:

| Release | Plan | Requires | Steps |
|---|---|---|---|
| `0.1.0` | `schedule-store` | | `schedule-table`, `occurrence-table`, `run-table`, `domain-settings-table` |
| `0.1.0` | `domain-exclusions` (#54) | `schedule-store` | `domain-exclusion-table` |
| `0.1.0` | `schema-release` (#66) | | `schema-release-table` (the `schedulingSchema` table) |

The release closes with its marker step, `0.1.0/schema-release` (its files in
`Schema/releases/0.1.0/`), which records `0.1.0` in the `schedulingSchema` table.

**`GetSchemaUpgradeScripts()`**, the providers' public API from `Pug.Application.Data`, is built from
the manifest (`SchemaManifest.ToSchemaVersions()`). Each release becomes a `SchemaVersion` numbered by
its position (1 for the first release), and the unreleased plans, when there are any, become the
version after the last release. Each step is one `UpgradeScript` named by its identity, whose script
is the step's script and whose rollback is the step's rollback. The order is the list's order: the
`SchemaUpgradeScript.Sequence` property is always 0 (NDWX/Pug.Application.Data#1), so nothing here
relies on it.

## The rules of a step

1. **One transaction per step.** A step's SQL holds no statement that starts or ends a transaction
   (`begin`, `commit`, `rollback`, `end`, `start transaction`, `savepoint`, `release`). The DbUp
   adapters run each step in a transaction of its own, together with its journal row, and the file for
   database administrators wraps each step in `begin;` and `commit;`. `SchemaManifestTests` reads the
   first word of each statement, after removing comments and the bodies of `do $$ … $$` blocks (whose
   PL/pgSQL `begin` and `end` are not statements of the step).
2. **The verify is read-only, cheap, and raises an error when the deploy did not take effect.** It
   reads the catalog, selects with a predicate that matches nothing, or reads the one row of
   `schedulingSchema`, and it fails by raising an error, never by returning something for a tool to
   inspect. The techniques:

   | Check | PostgreSQL | SQLite |
   |---|---|---|
   | The table and its columns | `select <every column> from <table> where false;` | the same with `where 0` |
   | An index | `select '<index>'::regclass;`, which fails when the index is missing (the names are unquoted, so Postgres folds them to lower case in the cast as in the DDL) | `select 1 from <table> indexed by <index> where <leading column> = ''`, repeating a partial index's predicate word for word so that the index fits the query; SQLite refuses to prepare the statement with "no such index", or with "no query solution" when the index does not fit |
   | A value | `do $$ begin if <condition> then raise exception '<message>'; end if; end $$;` | `select json( case when <condition> then '1' else '<message>' end );`, which fails with "malformed JSON" on the message, since SQLite has no statement that raises an error on a condition |

   On PostgreSQL a verify may hold several statements. On SQLite it is one statement (rule 3): the
   column check and the index checks are joined with `union all` and the statement ends with
   `limit 0`, as in the SQLite provider's `Schema/plans/schedule-store/occurrence-table.verify.sql`. A verify
   may be blank only where no cheap check exists (a data change whose check would scan a large table,
   say); every step of today's schema has one, and so has every marker step.
3. **On SQLite, a verify is ONE statement and a deploy returns no rows.** Microsoft.Data.Sqlite's
   `ExecuteNonQuery`, which DbUp calls, stops at the first statement that returns columns and runs the
   statements after it while disposing its reader, discarding their errors. In a step's script (the
   deploy, then the verify) the verify must therefore be the first and only statement that returns
   columns: a deploy holds no statement starting with `select`, `with`, `values` or `pragma` (a
   comment before the statement included) and no `returning` clause, and a verify that is not blank
   holds exactly one semicolon, at its end. `SchemaManifestTests` checks both, and
   `SqliteSchemaRenderApplyTests.ExecuteNonQueryWouldHideTheFailingVerify` shows the failure the rule
   prevents.

`SchemaManifestTests` runs every rule over each provider's manifest, whose release `0.1.0` closes with
the first release's marker step, and over a manifest that splits today's plans into two releases, whose
second marker the tests write from the provider's real template, so a later release's marker step and
the marker's preconditions keep the rules before a second release ships.
4. **The rollback is the exact inverse of the deploy:** it drops what the deploy created and restores
   what the deploy changed. DbUp never runs rollbacks; they are kept correct for the Sqetch adapter
   (#67), whose continuous integration can prove them.
5. **No `$word$` token** (such as `$body$`) anywhere in a step's SQL: DbUp reads it as a variable. The
   adapters disable DbUp's variables, and `SchemaManifestTests` refuses the token anyway. Postgres's
   untagged dollar quoting, `$$`, is not such a token.
6. **On SQLite, no line holding only `;`.** DbUp's SQLite connection manager splits a script at such a
   line, which would run the verify as a command of its own and break rule 3.
7. **Status literals** in partial indexes are the values of `OccurrenceStatuses`, written as in the
   claim's SQL in `DapperDataSessionBase`, so the planner matches the indexes.
8. **A statement that cannot run in a transaction** (such as Postgres's `create index concurrently`)
   goes in a step of its own, and needs support from the adapters first: today the DbUp adapters and
   the file for database administrators run every step in a transaction, so such a step would fail.
9. **On PostgreSQL, a step runs on 9.5**, the oldest version the store supports (DECISIONS D39): its
   deploy, verify and rollback use nothing that a later version added, such as identity columns (10),
   stored generated columns (12), `alter table … add column if not exists` or `to_regclass` with a
   text argument (9.6; `to_regclass` with a literal and the `'<index>'::regclass` cast of rule 2 work on
   9.5). `build/build.ps1`'s test stage migrates the test databases on PostgreSQL 9.5 as well as 17 and
   runs the Postgres tests there, so a step that needs a later version fails the build.

## Adding a plan in a branch

1. Name the plan in kebab-case after its issue or task, and name its steps.
2. For each step, write its three files on **both** providers, under the same names:
   `src/Pug.Schedula.Data.Postgres/Schema/plans/<plan>/<step>.{deploy,verify,rollback}.sql` and
   `src/Pug.Schedula.Data.SQLite/Schema/plans/<plan>/<step>.{deploy,verify,rollback}.sql`.
3. Append `new SchemaPlan( "<plan>", <required plans>, new[] { "<step>", … } )` to the unreleased
   plans of both `ScheduleStoreSchema.cs` files, with a comment explaining the shape of the change.
4. Change the store's SQL in `DapperDataSessionBase` as the plan needs (SQL changes go in the base; a
   provider overrides only its dialect).
5. Update the tests that list today's plans: `SchemaManifestTests` (the plan names, `ExpectedIdentities`,
   and `GetSchemaUpgradeScriptsListsTheStepsInManifestOrder`, in which the unreleased plans form the
   schema version after the last release; `EachRollbackDropsWhatItsDeployCreated` expects each step
   to create one table, which a step that alters a table does not). Every store-backed test database is migrated through the DbUp adapters,
   so the gate runs every deploy and verify on both providers.

Until it is released, a plan may still be edited in place. A development database that ran an earlier
form of the plan must then be dropped and recreated: the journal records the plan's steps as applied
and would not run them again.

## Releasing

A package release that ships schema changes releases them in its release commit, made by hand on
the release branch `release/<version>`, which is cut from `develop`, merged into `main` and tagged there,
then merged back into `develop` (`RELEASING.md`, "Releasing a version, step by step"):

1. In both `ScheduleStoreSchema.cs` files, move every unreleased plan, in order, into a new
   `new SchemaRelease( "<package version>", new[] { … } )` at the end of the releases (the
   `Releases` list). The unreleased plans become empty.
2. Write the new release's marker files: `dotnet run --project build/Pug.Schedula.SchemaFiles --
   release-markers` (or `pwsh build/build.ps1 -Stage release-markers`). It writes
   `Schema/releases/<version>/schema-release.{deploy,verify,rollback}.sql` in both provider projects
   from each provider's template, and never overwrites a file, so the earlier releases' files stay as
   they are. Review the files and commit them with the release; from then on they never change. Until
   they exist, every test that loads a provider's manifest fails with "Release '<version>' lacks its
   marker files", naming the command.
3. Run the tests. `SchemaLockTests.TheLockHoldsExactlyTheReleasedSteps` fails for each provider with
   "Release '<version>' is not in the lock yet. Append these lines to the lock:" and the lines.
4. Append those lines, as printed, to each provider's `Schema/schema.lock`, and run the tests again.
   A later fix on the release branch that edits the release's steps makes the test print the release's
   complete lines instead, which replace its lines in the lock (see "After a release: the freeze").
   A lock line is `<release> <plan>/<step> <sha256 deploy> <sha256 verify> <sha256 rollback>`: the
   lower-case SHA-256 of each script's UTF-8 text with LF line endings, for every step of the release,
   its marker step included. Blank lines and lines starting with `#` are ignored.
5. Update the tests that list today's releases: `SchemaManifestTests.TheManifestListsTodaysReleasesAndSteps`
   and `GetSchemaUpgradeScriptsListsTheStepsInManifestOrder` (each release's plans, its marker step and
   its schema version) and `TheEmbeddedResourcesAreExactlyTheStepsFiles` (the release's marker files).
   The tests of a package with no release, such as the `BeforeTheFirstRelease…` tests of
   `SchemaMigrationTests`, build their own manifest or release list, and need no change.

A package version that changes no schema gets no schema release: its packages need the last release.
A release always holds at least one plan.

**The release build.** `dotnet test -p:SchemaRelease=true` turns on
`SchemaReleaseTests.NoSchemaPlanIsUnreleased`, which fails while any plan of either provider is
unreleased; without the property the test is skipped. The property is compiled into the test assembly
as assembly metadata, so the mode is fixed when the tests are built: the continuous integration must
not reuse test binaries built in one mode for a run in the other (for example `dotnet test --no-build`
after a build without the property).

**The release version guard.** `dotnet test -p:SchemaRelease=true` also turns on
`SchemaReleaseTests.NoSchemaReleaseIsNewerThanThePackageVersion`, which fails when either provider's
newest schema release (`SchemaManifest.CurrentRelease`) is named after a version newer than the version
the provider assembly was built at (its informational version, which is the package version): a release
named `0.2.0` in a `0.1.0` package is a mistyped name. The comparison is of `X.Y.Z`, numerically, ignoring
pre-release labels and build metadata; it is unit-tested on every run. A pre-release package of an
`X.Y.Z` may therefore ship the schema release named `X.Y.Z` (`0.1.0` in `0.1.0-pre.<stamp>`), which is
the release it is a pre-release of, but not a later one (`0.2.0` in `0.1.0-pre.<stamp>`). An older newest
release is correct: a package version that changes no schema ships the last schema release.

**The release pack.** `dotnet pack -p:SchemaRelease=true` of either provider package fails while the
provider embeds a schema step that its `Schema/schema.lock` does not list, naming those steps. The check
is an MSBuild target, `src/SchemaReleaseGuard.targets`, imported by both provider projects and run
before the package's `.nuspec` is generated: it reads the embedded deploy resources (a plan's
`Schema/plans/<plan>/<step>.deploy.sql`, which names the step `<plan>/<step>`, and a release's
`Schema/releases/<release>/schema-release.deploy.sql`, which names its marker step) and the lock as
files, and loads nothing that was built. A step missing from the lock is an unreleased one, since the lock lists exactly the released steps (`SchemaLockTests`) and the embedded
steps are exactly the manifest's (`SchemaManifestTests`); the tests stay the authority. Without the
property, packing is not checked. The migration packages (`.DbUp`) hold no schema of their own and are
not checked: each depends on its provider's package.

**Which builds are release builds.** The release workflow (`RELEASING.md`) runs `build/build.ps1` with
`-SchemaRelease`, which passes `-p:SchemaRelease=true` to the build, the tests and the pack, for every
release tag (`schedula-v<X.Y.Z>`) and every pre-release tag (`schedula-pre-v<X.Y.Z>`), and for a dry run
of the workflow that asks for it (its `schema-release` input), which then builds `<Version>` itself, as
the tag will, and publishes nothing: it checks a release commit on the release branch before the branch
is merged into `main` and tagged. Locally, `pwsh build/build.ps1 -Stage test -SchemaRelease` does the
same. The build script builds the tests and the packages once, in that mode, so the tests' mode and the
pack's always agree. Continuous integration and any other dry run build without it. A pre-release
therefore fails while any plan is unreleased, as the release does, so its tag goes on the release
branch after the release commit; it never ships an unreleased plan, and its GitHub release attaches the
SQL files for database administrators, named after the pre-release's version.

**The releases' order.** In every build, not only a release build, the manifest refuses a release whose
name is not a later version than the release before it, in semantic versioning's precedence (`0.2.0-beta.2`
before `0.2.0-beta.11` before `0.2.0`): releases are listed in the order they shipped, each named after a
later package version, so a release named `0.1.5` after `0.2.0` is a mistyped name. The version guard
above cannot see that mistake, since `0.1.5` is not newer than the package.

**The SQL files of a release.** The GitHub release of a release or of a pre-release attaches, for each
provider, the files for database administrators that `build/Pug.Schedula.SchemaFiles` renders from the
tested build (`build/build.ps1 -Stage schema-files`): `pug-schedula-<provider>-<version>.sql`,
`Render( null )`, for a new database, and `pug-schedula-<provider>-<release>-to-<version>.sql`,
`Render( release )`, for each schema release before the newest. `<version>` is the package version
being published: `X.Y.Z` for a release, `X.Y.Z-pre.<stamp>` for a pre-release (such as
`pug-schedula-postgres-0.1.0-pre.202612190600.sql`). See "Applying the schema" below for how they are run.

## After a release: the freeze

- **The freeze starts when the release is tagged.** A schema release `X.Y.Z` is still being prepared
  while its release branch `release/X.Y.Z` builds the package version `X.Y.Z` (`<Version>` in
  `Directory.Build.props`), and its steps and its list of plans may change there: a pre-release is a
  preview, and its consumers expect changes. It ships when the release tag `schedula-vX.Y.Z` is pushed;
  from then on it never changes.
- **The lock test decides by version.** `SchemaLock.Check` takes the package version being built (in
  `SchemaLockTests`, the provider assembly's informational version). The schema release named after its
  `X.Y.Z`, the pre-release label and build metadata ignored (`0.1.0` for `0.1.0-pre.<stamp>`), is the
  release being prepared: a changed, added, removed or reordered step of it, or a duplicate line, still
  fails the test, so an accidental edit is noticed, but the failure lists the changes and prints the
  release's complete lock lines, to replace its lines in the lock with (`RELEASING.md`, step 2). A
  release whose name carries a pre-release label is never the release being prepared. Every other
  release is frozen: the test fails when a frozen step's SQL no longer has its locked hashes, when a
  frozen step is missing from the lock, disappeared from the manifest, moved to another release or runs
  in another order, and when the lock holds a release the manifest does not list (for the release being
  prepared, the message advises removing its lines when the manifest dropped it on purpose). A step
  moved between two releases is always refused, since one of them is frozen. So on `develop`, once
  bumped to `0.2.0`, the release `0.1.0` is frozen even though it is the newest.
- **The release tags are the backstop.** The test cannot tell a shipped step edited together with its
  lock line from the release being prepared. The test stage of `build/build.ps1`, which runs in the
  continuous integration on every push and in every release run, therefore reads each provider's
  `Schema/schema.lock` at every release tag (`schedula-vX.Y.Z`; pre-release tags are not compared) and
  fails when any of its lines is missing from the current lock or differs from it. With no release tag it
  passes. The workflows check out the whole history with its tags, and the stage refuses a shallow clone.
- **Never edit a frozen release's lock line or its steps.** A release's marker files are released steps
  too: never edit or regenerate a frozen release's marker files, and change the `ReleaseMarker` template
  only for releases still to come (the release-markers command never overwrites a file).
- **A fix of a frozen release is a corrective plan**: a new plan in a later release, never an edit of a
  frozen step.
- **A pre-release database may miss an edit.** A database migrated by a pre-release of `X.Y.Z` never
  runs a later edit of a step it already applied, since the migration journal records steps by name, and
  the start-up check, which reads only the release's name, still reports it current. Such a database may
  need recreating, or fixing by hand, before it is used with the release; each pre-release's notes say
  so.
- **D30's rule ended with release 0.1.0, the first.** Until then, schema changes went into the
  unreleased plans, edited in place, and every pre-release database had to be recreated. Once 0.1.0 is
  tagged, every schema change is a new plan, and an existing database is migrated forward, never
  recreated.
- **Versioning.** A schema change bumps at least the provider package's minor version. A change that
  the old code cannot run against bumps the major version.
- **The deployment order.** For a change that the old code cannot run against, stop every old host,
  migrate the database, then start the new hosts; the release notes say so. With the start-up check
  enabled (`AddScheduleStoreSchemaValidation()`), **every** schema release needs that order, an additive
  change included: once the database is migrated it is ahead of the old hosts, so an old host that
  restarts (a crash, a scale-out, a deployment that replaces hosts one at a time) does not start. Without
  the check, an old host keeps running against an additive change.

## Applying the schema

**One migration tool per database, for the database's whole life.** Each tool keeps its own record of
what it applied: DbUp its journal table, Sqetch (#67) a record of its own, and a database migrated by
hand none at all. A tool that did not migrate a database from the start finds no record of the steps
already applied and would run them again. Switching tools is not supported.

**With DbUp.** The packages `Pug.Schedula.Data.Postgres.DbUp` and `Pug.Schedula.Data.SQLite.DbUp`
each hold `DbUpSchemaMigration.MigrateSchedulingSchema( connectionString, ILogger? logger = null,
DbUpSchemaMigrationOptions? options = null )`, in the provider's namespace. Call it before the host starts. It applies, in manifest order, every step
the journal does not list yet, the unreleased plans included (development and test databases need
them; a released package has none). Each step runs in a transaction of its own with its journal row,
with DbUp's variables disabled. It returns the identities it applied, and throws an
`InvalidOperationException` naming the failed step when a step fails (the steps before it stay applied
and journaled), or when the database cannot be reached.

- On PostgreSQL the journal is the table `schedulingschemajournal`, in the connection's current schema
  (`current_schema()`): the first schema of its `search_path` that exists, where the steps' unqualified
  `create table` statements put the store's tables. The journal is qualified with that schema, so a
  store migrated with `Search Path=b,public` keeps its journal in `b` and never reads the journal of
  another store in `public`. When no schema of the `search_path` exists, the migration throws an
  `InvalidOperationException` before it applies anything.
- On PostgreSQL a non-pooled connection holds a session-level advisory lock (`pg_advisory_lock`, key
  `DbUpSchemaMigration.AdvisoryLockKey`) around the upgrade, so hosts that start at once migrate one
  after the other. **The migration must connect to PostgreSQL directly or through a pooler in session
  mode**, never through one in transaction or statement mode (PgBouncer's `pool_mode = transaction`):
  such a pooler runs the lock and the unlock on different server connections, so migrations are no
  longer serialized and the lock can stay held, stopping the next migration. When the unlock finds the
  lock not held by its session, the migration throws an `InvalidOperationException` saying so, even
  though its steps were applied and journaled (migrating again after correcting the connection applies
  nothing more); when the upgrade itself failed, its failure is reported, with the lock problem added.
- On SQLite the journal is the table `schedulingSchemaJournal`. The migration takes no lock (a SQLite
  store belongs to one host) and sets the database's journal mode to WAL afterwards; an in-memory
  database cannot be in WAL mode, which is logged as a warning.

**The migration's time limits** (`DbUpSchemaMigrationOptions`, one type per adapter; each limit null by
default, which keeps the behaviour without it, and positive when given):

| Option | PostgreSQL | SQLite |
|---|---|---|
| `CommandTimeout` | each statement of a step (DbUp's execution timeout, whole seconds rounded up); null: Npgsql's command timeout | each step's wait for the database's lock, and each command (the migration's connections' Default Timeout, whole seconds rounded up); null: the connection string's Default Timeout |
| `LockTimeout` | each step's wait for a table or row lock (`set local lock_timeout` prepended to the step as it is handed to DbUp, not part of its SQL or its locked hashes); null: the database's `lock_timeout` | none |
| `AdvisoryLockTimeout` | the wait for another migration's advisory lock (`lock_timeout` on the lock's session); when it passes, the migration throws an `InvalidOperationException` and applies nothing; null: no limit | none |

A step that exceeds a limit fails and rolls back, unjournaled, like any failing step.

**By hand, for a database administrator.** `ScheduleStoreSchema.Manifest.Render( afterRelease )`
writes one SQL file: the steps of every release after `afterRelease` (of every release when it is
null, for a new database), each preceded by `-- step <identity> (release <release>)` and run between
`begin;` and `commit;`. Its header names the store, the releases it applies and the release the
database must already hold. Before the first step, outside any transaction, the release marker's
precondition (`ISchemaReleaseMarker.Precondition`) raises an error unless the database is at
`afterRelease`, or, for a new database, unless it records no release (on PostgreSQL the
`schedulingSchema` table is missing or empty; on SQLite, which cannot read a table that may not exist
in one statement, it is missing). A file run on a database at another release therefore stops before
any step commits. It holds released steps only: a plan no release has shipped is never in it. Run it with a client that stops at the first error, so the failed step rolls back and nothing
after it runs: `psql -v ON_ERROR_STOP=1 -f <file>` on PostgreSQL, the `sqlite3` shell with `-bail` (or
`.bail on`) on SQLite. Never run it through Microsoft.Data.Sqlite's `ExecuteNonQuery`, which would
discard the errors of every statement after the first one that returns rows. Such a database has no
journal, so it is migrated by hand, with each later release's file, for its whole life; on SQLite the
administrator also sets WAL mode (`PRAGMA journal_mode=WAL;`). Each release on GitHub attaches these
files ready-made, for both providers: `pug-schedula-<provider>-<version>.sql` for a new database, and
`pug-schedula-<provider>-<release>-to-<version>.sql` for a database at each earlier schema release (see
"Releasing" above, and `RELEASING.md`).

**The start-up check (optional).** A host that migrates with this schema may call
`AddScheduleStoreSchemaValidation()` from `Pug.Schedula.Data.Dapper.SchemaValidation`. The check
reads the release that the `schedulingSchema` table records, however the database was migrated, and
fails the host's start when the database is behind the release the provider package needs, ahead of
it, or cannot be read (its message advises on the connection when the database cannot be reached, and
on the database user's grants and the schema otherwise). Every package from 0.1.0 on carries a release,
so a database that records no release is behind it; only a package with no release, as before 0.1.0
shipped, passes such a database, having nothing to check it against. D36 describes the check.
