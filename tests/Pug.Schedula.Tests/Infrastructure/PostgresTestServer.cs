using Dapper;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Pug.Schedula.Tests.Infrastructure;

/// <summary>
/// The one PostgreSQL container of a test run, started on first use and shared by every Postgres
/// fixture; each fixture gets a database of its own in it. Testcontainers' resource reaper
/// removes the container when the test process exits.
/// </summary>
internal static class PostgresTestServer
{
	// The container image, PostgreSQL 17 unless the environment variable names another image, such as
	// postgres:9.5-alpine, the oldest version the Postgres store supports (DECISIONS D39). build/build.ps1's
	// test stage sets it for its second run of the Postgres tests; on a developer's machine:
	//   PUG_SCHEDULA_TEST_POSTGRES_IMAGE=postgres:9.5-alpine dotnet test tests/Pug.Schedula.Tests --filter Category=Postgres
	// SQL in the tests' helpers must work on every version from 9.5, like the store's own.
	public const string ImageVariable = "PUG_SCHEDULA_TEST_POSTGRES_IMAGE";

	public const string DefaultImage = "postgres:17-alpine";

	private static readonly Lazy<Task<PostgreSqlContainer>> Container =
		new( StartAsync, LazyThreadSafetyMode.ExecutionAndPublication );

	private static async Task<PostgreSqlContainer> StartAsync()
	{
		string? image = Environment.GetEnvironmentVariable( ImageVariable );

		PostgreSqlContainer container =
			new PostgreSqlBuilder( string.IsNullOrWhiteSpace( image ) ? DefaultImage : image )
				// Fixtures of concurrently running classes each keep their own connection pools.
				// Durability is irrelevant to a throwaway database.
				.WithCommand( "-c", "max_connections=500", "-c", "fsync=off", "-c", "synchronous_commit=off" )
				.Build();

		await container.StartAsync().ConfigureAwait( false );

		return container;
	}

	/// <summary>Creates an empty, uniquely named database and returns its connection string.</summary>
	public static async Task<string> CreateDatabaseAsync( string prefix )
	{
		PostgreSqlContainer container = await Container.Value.ConfigureAwait( false );

		string database = $"{prefix}_{Guid.NewGuid():N}";

		await using( NpgsqlConnection connection = new( container.GetConnectionString() ) )
		{
			await connection.OpenAsync().ConfigureAwait( false );

			await using NpgsqlCommand command = new( $"create database \"{database}\";", connection );

			await command.ExecuteNonQueryAsync().ConfigureAwait( false );
		}

		return new NpgsqlConnectionStringBuilder( container.GetConnectionString() ) { Database = database }
				.ConnectionString;
	}

	// Drops the database whatever is still connected to it: a pool the tests did not clear (the migration
	// tests' other connection strings), a connection a test leaked. 'drop database … with (force)' does
	// this in one statement, but needs PostgreSQL 13, so the three statements below do it on 9.5 too. The
	// first refuses every new connection to the database (datallowconn, superusers included), so none can
	// arrive between the second, which ends the database's sessions, and the drop. pg_terminate_backend
	// only signals a session; drop database itself waits up to 5 seconds for the signalled sessions to
	// exit before it fails with "being accessed by other users".
	public static async Task DropDatabaseAsync( string connectionString )
	{
		PostgreSqlContainer container = await Container.Value.ConfigureAwait( false );

		NpgsqlConnectionStringBuilder builder = new( connectionString );

		await using( NpgsqlConnection pooled = new( connectionString ) )
			NpgsqlConnection.ClearPool( pooled );

		await using NpgsqlConnection connection = new( container.GetConnectionString() );

		await connection.OpenAsync().ConfigureAwait( false );

		await connection.ExecuteAsync( $"alter database \"{builder.Database}\" allow_connections false;" ).ConfigureAwait( false );

		await connection.ExecuteAsync(
							"select pg_terminate_backend( pid ) from pg_stat_activity where datname = @database and pid <> pg_backend_pid();",
							new { database = builder.Database } )
						.ConfigureAwait( false );

		await connection.ExecuteAsync( $"drop database if exists \"{builder.Database}\";" ).ConfigureAwait( false );
	}

	// Whether a table exists, for the schema tests' assertions. A name qualified by its schema
	// ("b.schedule") is looked up in that schema; an unqualified one in the schemas of the connection's
	// search_path, where an unqualified statement finds it. Both parts are folded to lower case, as
	// PostgreSQL folded the unquoted names of the DDL. The catalog rather than to_regclass( @table ), which
	// needs PostgreSQL 9.6 for a text parameter, as the store's own TableExistsQuery explains (DECISIONS
	// D39); unlike that query this one accepts only tables, since a test asserting that a step created a
	// table means a table.
	public static async Task<bool> TableExistsAsync( string connectionString, string table )
	{
		int dot = table.IndexOf( '.' );
		string? schema = dot < 0 ? null : table[ ..dot ];
		string name = dot < 0 ? table : table[ ( dot + 1 ).. ];

		await using NpgsqlConnection connection = new( connectionString );

		return await connection.ExecuteScalarAsync<bool>(
					"select exists( select 1 from pg_catalog.pg_class c join pg_catalog.pg_namespace n on n.oid = c.relnamespace " +
					"where c.relkind = 'r' and c.relname = lower( @name ) " +
					"and ( n.nspname = lower( @schema ) or @schema is null and n.nspname = any( current_schemas( false ) ) ) );",
					new { name, schema } )
				.ConfigureAwait( false );
	}
}
