using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Npgsql;
using Pug.Application.Data;
using Pug.Schedula.Data.Schema;
using PostgresSchema = Pug.Schedula.Data.Postgres.ScheduleStoreSchema;
using SqliteSchema = Pug.Schedula.Data.SQLite.ScheduleStoreSchema;

namespace Pug.Schedula.Tests;

// The schema manifests (issue #66): each provider's ScheduleStoreSchema, the steps' embedded SQL, the
// manifest's validation, the release marker steps it loads from their files, and the writing of those
// files (SchemaReleaseMarkerFiles). No database: the SQL is checked as text, and the test databases of
// the store-backed suites run it.
public class SchemaManifestTests
{
	// Every plan's step of today's schema, in the order it runs, on both providers: the steps of release
	// 0.1.0's plans, without its marker step.
	private static readonly string[] ExpectedIdentities =
	{
		"schedule-store/schedule-table",
		"schedule-store/occurrence-table",
		"schedule-store/run-table",
		"schedule-store/domain-settings-table",
		"domain-exclusions/domain-exclusion-table",
		"schema-release/schema-release-table"
	};

	public static TheoryData<string> Providers => new() { "Postgres", "SQLite" };

	internal static SchemaManifest Manifest( string provider ) =>
		provider == "Postgres" ? PostgresSchema.Manifest : SqliteSchema.Manifest;

	internal static Assembly ProviderAssembly( string provider ) =>
		provider == "Postgres" ? typeof( PostgresSchema ).Assembly : typeof( SqliteSchema ).Assembly;

	internal static ISchemaReleaseMarker ReleaseMarker( string provider ) =>
		provider == "Postgres" ? new PostgresSchema.ReleaseMarker() : new SqliteSchema.ReleaseMarker();

	// Release 0.1.0, the first release, holds every plan, and no plan is unreleased; its marker step
	// closes it.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void TheManifestListsTodaysReleasesAndSteps( string provider )
	{
		SchemaManifest manifest = Manifest( provider );

		Assert.Equal( new[] { "0.1.0" }, manifest.Releases.Select( release => release.Name ) );
		Assert.Equal( "0.1.0", manifest.CurrentRelease );
		Assert.Equal( new[] { "schedule-store", "domain-exclusions", "schema-release" },
					manifest.Releases[ 0 ].Plans.Select( plan => plan.Name ) );
		Assert.Empty( manifest.Unreleased );
		Assert.Equal( ExpectedIdentities.Append( "0.1.0/schema-release" ), manifest.Steps.Select( step => step.Identity ) );
	}

	[Fact]
	public void BothProvidersListTheSamePlansStepsAndRequirements()
	{
		// Each plan with the release that holds it ("unreleased" for the plans no release has shipped).
		static IEnumerable<string> Shape( SchemaManifest manifest ) =>
			manifest.Releases.SelectMany( release => release.Plans.Select( plan => ( Release: release.Name, Plan: plan ) ) )
					.Concat( manifest.Unreleased.Select( plan => ( Release: "unreleased", Plan: plan ) ) )
					.Select( entry => $"{entry.Release}: {entry.Plan.Name} <- [{string.Join( ",", entry.Plan.Requires )}]: " +
									$"{string.Join( ",", entry.Plan.Steps )}" );

		Assert.Equal( Shape( PostgresSchema.Manifest ), Shape( SqliteSchema.Manifest ) );
		Assert.Equal( new[] { "schedule-store" }, PostgresSchema.Manifest.Releases[ 0 ].Plans[ 1 ].Requires );
	}

	// The resources' logical names use forward slashes whatever the build's operating system, and the
	// assembly embeds no schema resource the manifest does not list: the plans' steps' files, and release
	// 0.1.0's marker files.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void TheEmbeddedResourcesAreExactlyTheStepsFiles( string provider )
	{
		string[] expected = ExpectedIdentities
							.SelectMany( identity => new[] { "deploy", "verify", "rollback" }
														.Select( kind => $"Schema/plans/{identity}.{kind}.sql" ) )
							.Concat( new[] { "deploy", "verify", "rollback" }
										.Select( kind => $"Schema/releases/0.1.0/schema-release.{kind}.sql" ) )
							.Order( StringComparer.Ordinal )
							.ToArray();

		string[] embedded = ProviderAssembly( provider ).GetManifestResourceNames()
														.Where( name => name.StartsWith( "Schema", StringComparison.Ordinal ) )
														.Order( StringComparer.Ordinal )
														.ToArray();

		Assert.Equal( expected, embedded );
	}

	// The manifests the rule tests check, per provider: the provider's own manifest, whose one release
	// (0.1.0) closes with the first release's marker step (an insert, from its frozen files), and a
	// manifest that splits today's plans into the releases 0.1.0 (schedule-store, domain-exclusions) and
	// 0.2.0 (schema-release), whose 0.2.0 marker files are written from the provider's real template, so a
	// later release's marker step (an update) keeps the rules before a second release ships.
	public static TheoryData<string, bool> ProvidersWithOneAndTwoReleases => new()
	{
		{ "Postgres", false }, { "Postgres", true }, { "SQLite", false }, { "SQLite", true }
	};

	internal static SchemaManifest RuleManifest( string provider, bool twoReleases )
	{
		SchemaManifest manifest = Manifest( provider );

		if( !twoReleases )
			return manifest;

		SchemaPlan[] plans = manifest.Releases.SelectMany( release => release.Plans ).Concat( manifest.Unreleased ).ToArray();

		return Build( ProviderResources( provider, new Dictionary<string, string>() ),
					new[]
					{
						new SchemaRelease( "0.1.0", plans.Take( 2 ).ToArray() ),
						new SchemaRelease( "0.2.0", plans.Skip( 2 ).ToArray() )
					},
					Array.Empty<SchemaPlan>(), ReleaseMarker( provider ) );
	}

	[Fact]
	public void TheReleasedRuleManifestHoldsBothKindsOfMarker()
	{
		Assert.Equal( new[] { "0.1.0/schema-release", "0.2.0/schema-release" },
					RuleManifest( "SQLite", true ).Steps.Where( step => step.Plan is "0.1.0" or "0.2.0" ).Select( step => step.Identity ) );
	}

	[Theory]
	[MemberData( nameof( ProvidersWithOneAndTwoReleases ) )]
	public void AStepsScriptIsItsDeployThenItsVerify( string provider, bool twoReleases )
	{
		foreach( SchemaStep step in RuleManifest( provider, twoReleases ).Steps )
		{
			Assert.Equal( step.Deploy + "\n\n" + step.Verify, step.Script );
			Assert.False( string.IsNullOrWhiteSpace( step.Rollback ), $"{step.Identity} has no rollback SQL." );
			Assert.DoesNotContain( "\r", step.Script + step.Rollback );
		}
	}

	// Every SQL text a provider's schema runs, per step: its deploy, verify and rollback. With two
	// releases, the release marker's preconditions too, which the file for database administrators runs before its
	// first step.
	private static IEnumerable<(string Name, string Sql)> RuleTexts( string provider, bool twoReleases )
	{
		foreach( SchemaStep step in RuleManifest( provider, twoReleases ).Steps )
		{
			yield return ( $"{step.Identity} deploy", step.Deploy );
			yield return ( $"{step.Identity} verify", step.Verify );
			yield return ( $"{step.Identity} rollback", step.Rollback );
		}

		if( twoReleases )
		{
			yield return ( "the new-database precondition", ReleaseMarker( provider ).Precondition( null ) );
			yield return ( "the release precondition", ReleaseMarker( provider ).Precondition( "0.1.0" ) );
		}
	}

	// The rules every step's SQL keeps: no "$word$" token, which DbUp would read as a variable; on
	// SQLite no line holding only ";", which DbUp's SQLite executor would split the script at; and the
	// stage-1 index ixOccurrenceOldestDue, folded away before the first release, appears nowhere.
	[Theory]
	[MemberData( nameof( ProvidersWithOneAndTwoReleases ) )]
	public void TheStepsSqlKeepsTheRulesOfASchemaStep( string provider, bool twoReleases )
	{
		foreach( ( string name, string sql ) in RuleTexts( provider, twoReleases ) )
		{
			Assert.False( Regex.IsMatch( sql, @"\$\w+\$" ), $"{name} holds a $word$ token." );
			Assert.DoesNotContain( "ixOccurrenceOldestDue", sql, StringComparison.OrdinalIgnoreCase );

			if( provider == "SQLite" )
				Assert.False( Regex.IsMatch( sql, @"^\s*;\s*$", RegexOptions.Multiline ), $"{name} holds a line holding only ';'." );
		}
	}

	// --- Statements, as the rule tests read them ---

	// Comments ("-- …" to the end of the line, "/* … */") and the bodies of dollar-quoted blocks
	// ("do $$ … $$"), removed before a statement's first word is read: a block's inner statements
	// (PL/pgSQL's begin, end if) are not statements of the step.
	private static readonly Regex NotStatements = new( @"--[^\n]*|/\*.*?\*/|\$\$.*?\$\$", RegexOptions.Singleline );

	// The first word of each statement of sql: the text before the first ";", and each text after one.
	internal static IEnumerable<string> StatementKeywords( string sql ) =>
		NotStatements.Replace( sql, " " )
					.Split( ';' )
					.Select( statement => Regex.Match( statement, @"^\s*([A-Za-z]+)\b" ) )
					.Where( match => match.Success )
					.Select( match => match.Groups[ 1 ].Value.ToLowerInvariant() );

	private static readonly string[] TransactionControl = { "begin", "commit", "rollback", "end", "start", "savepoint", "release" };

	private static readonly string[] RowReturning = { "select", "with", "values", "pragma" };

	[Theory]
	[InlineData( "create table t( c integer );\nselect 1;", "create,select" )]
	[InlineData( "create table t( c integer ); -- a comment\n-- another; with a semicolon\nwith x as ( select 1 ) select 1;", "create,with" )]
	[InlineData( "/* select */ insert into t values ( 1 );", "insert" )]
	[InlineData( "do $$ begin if true then raise exception 'x'; end if; end $$;\nselect 1;", "do,select" )]
	[InlineData( "create table beginning( commit_time integer, rollback_count integer );", "create" )]
	[InlineData( "BEGIN;\nupdate t set c = 1;\nCommit;", "begin,update,commit" )]
	public void StatementKeywordsReadEachStatementsFirstWord( string sql, string expected )
	{
		Assert.Equal( expected.Split( ',' ), StatementKeywords( sql ) );
	}

	// One transaction per step: the adapters and the file for database administrators give each step its
	// transaction, so a step's SQL starts no transaction and ends none (PostgreSQL's "end" commits).
	[Theory]
	[MemberData( nameof( ProvidersWithOneAndTwoReleases ) )]
	public void NoStepControlsItsTransaction( string provider, bool twoReleases )
	{
		foreach( ( string name, string sql ) in RuleTexts( provider, twoReleases ) )
		{
			string[] control = StatementKeywords( sql ).Intersect( TransactionControl ).ToArray();

			Assert.True( control.Length == 0, $"{name} holds the transaction statements {string.Join( ", ", control )}." );
		}
	}

	// On SQLite, Microsoft.Data.Sqlite's ExecuteNonQuery discards the errors of every statement after the
	// first one that returns columns (see the SQLite ScheduleStoreSchema). So a step's deploy holds no
	// statement that returns rows (one starting with a row-returning keyword, or with a returning clause),
	// and its verify, when it is not blank (no cheap check exists), is a single statement: one semicolon,
	// at its end. (The SQL holds no semicolon inside a literal.) The release marker's preconditions are
	// single statements too.
	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void OnSqliteAVerifyIsOneStatementAndADeployReturnsNoRows( bool twoReleases )
	{
		foreach( SchemaStep step in RuleManifest( "SQLite", twoReleases ).Steps )
		{
			string[] returning = StatementKeywords( step.Deploy ).Intersect( RowReturning ).ToArray();

			Assert.True( returning.Length == 0, $"{step.Identity}'s deploy holds a statement starting with {string.Join( ", ", returning )}." );
			Assert.False( Regex.IsMatch( NotStatements.Replace( step.Deploy, " " ), @"\breturning\b", RegexOptions.IgnoreCase ),
						$"{step.Identity}'s deploy has a returning clause." );

			if( !string.IsNullOrWhiteSpace( step.Verify ) )
				AssertOneStatement( step.Identity + "'s verify", step.Verify );
		}

		if( twoReleases )
		{
			AssertOneStatement( "the new-database precondition", ReleaseMarker( "SQLite" ).Precondition( null ) );
			AssertOneStatement( "the release precondition", ReleaseMarker( "SQLite" ).Precondition( "0.1.0" ) );
		}
	}

	private static void AssertOneStatement( string name, string sql )
	{
		Assert.True( sql.Count( character => character == ';' ) == 1, $"{name} is not one statement." );
		Assert.EndsWith( ";", sql.TrimEnd() );
	}

	// Each rollback of a plan's step drops the table its deploy created (a release's marker step writes
	// a row instead, EachReleaseClosesWithItsMarkerStep); the store-backed suites run every deploy and
	// verify on both providers.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void EachRollbackDropsWhatItsDeployCreated( string provider )
	{
		SchemaManifest manifest = Manifest( provider );

		foreach( SchemaStep step in manifest.Steps.Where( step => manifest.Releases.All( release => release.Name != step.Plan ) ) )
		{
			string table = Regex.Match( step.Deploy, @"^create table (\w+)\(" ).Groups[ 1 ].Value;

			Assert.NotEqual( string.Empty, table );
			Assert.Equal( $"drop table {table};\n", step.Rollback );
		}
	}

	// GetSchemaUpgradeScripts() is the store's public API: one version per release, numbered by its
	// position, then one for the unreleased plans when there are any (ToSchemaVersions), with each step's
	// identity, script and rollback in manifest order. Today the one release, 0.1.0, is version 1, and its
	// marker step is its last script.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void GetSchemaUpgradeScriptsListsTheStepsInManifestOrder( string provider )
	{
		IApplicationData<Data.Abstractions.IDataSession> data = provider == "Postgres"
			? new Data.Postgres.DapperData( "Host=unused", NpgsqlFactory.Instance )
			: new Data.SQLite.DapperData( "Data Source=unused", SqliteFactory.Instance );

		SchemaUpgradeScript[] scripts = data.GetSchemaUpgradeScripts().ToArray();
		SchemaStep[] steps = Manifest( provider ).Steps.ToArray();

		Assert.Equal( ExpectedIdentities.Append( "0.1.0/schema-release" ), scripts.Select( script => script.UpgradeScript.Name ) );
		Assert.All( scripts, script => Assert.Equal( 1, script.SchemaVersion ) );
		Assert.Equal( steps.Select( step => step.Script ), scripts.Select( script => script.UpgradeScript.Script ) );
		Assert.Equal( steps.Select( step => step.Rollback ), scripts.Select( script => script.UpgradeScript.RollbackScript ) );
	}

	// --- Manifests built from in-memory resources, through the manifest's internal seam (the lock
	// and render tests build theirs with these helpers too) ---

	// The marker of the manifests whose release markers no test reads.
	internal static readonly ISchemaReleaseMarker AnyMarker = new SqliteSchema.ReleaseMarker();

	// The three resources of each named step ("plan/step"), each holding its own name as SQL.
	internal static Dictionary<string, string> Resources( params string[] steps ) =>
		steps.SelectMany( step => new[] { "deploy", "verify", "rollback" }
										.Select( kind => $"Schema/plans/{step}.{kind}.sql" ) )
			.ToDictionary( name => name, name => $"-- {name}\n" );

	internal static SchemaManifest Build( Dictionary<string, string> resources, SchemaRelease[] releases,
										SchemaPlan[] unreleased, ISchemaReleaseMarker? marker = null ) =>
		Build( name => resources.GetValueOrDefault( name ), releases, unreleased, marker ?? AnyMarker );

	// A manifest over readResource, with the marker files of each release it lacks written from marker's
	// template, as the release-markers command would write them: a resource readResource holds (such as
	// the provider assembly's frozen 0.1.0 marker files) is read as it is.
	internal static SchemaManifest Build( Func<string, string?> readResource, SchemaRelease[] releases, SchemaPlan[] unreleased,
										ISchemaReleaseMarker marker )
	{
		Dictionary<string, string> markerFiles = new();

		// A release listed twice (a test of the duplicate's refusal) keeps its first files.
		foreach( ( string resource, string sql ) in SchemaReleaseMarkerFiles.Generate( releases, marker ) )
			markerFiles.TryAdd( resource, sql );

		return new SchemaManifest( name => readResource( name ) ?? markerFiles.GetValueOrDefault( name ), "test store",
									releases, unreleased, marker );
	}

	// A manifest over resources alone, without the marker files the Build helpers add.
	internal static SchemaManifest BuildWithoutMarkerFiles( Dictionary<string, string> resources, SchemaRelease[] releases ) =>
		new( name => resources.GetValueOrDefault( name ), "test store", releases, Array.Empty<SchemaPlan>(), AnyMarker );

	internal static SchemaPlan Plan( string name, string[] requires, params string[] steps ) => new( name, requires, steps );

	// The provider assembly's resources, with the test's own resources (extra) beside them: the source of
	// a manifest that releases today's plans and adds steps of the test's.
	internal static Func<string, string?> ProviderResources( string provider, IReadOnlyDictionary<string, string> extra )
	{
		Assembly assembly = ProviderAssembly( provider );

		return name =>
		{
			if( extra.TryGetValue( name, out string? sql ) )
				return sql;

			using Stream? stream = assembly.GetManifestResourceStream( name );

			if( stream is null )
				return null;

			using StreamReader reader = new( stream );

			return reader.ReadToEnd();
		};
	}

	private static string Problems( Action build ) =>
		Assert.Throws<InvalidOperationException>( build ).Message;

	[Fact]
	public void AManifestFromValidResourcesLoads()
	{
		SchemaManifest manifest = Build( Resources( "a/x", "a/y", "b/z" ), Array.Empty<SchemaRelease>(),
										new[] { Plan( "a", Array.Empty<string>(), "x", "y" ), Plan( "b", new[] { "a" }, "z" ) } );

		Assert.Equal( new[] { "a/x", "a/y", "b/z" }, manifest.Steps.Select( step => step.Identity ) );
		Assert.Equal( "-- Schema/plans/a/x.deploy.sql\n\n\n-- Schema/plans/a/x.verify.sql\n", manifest.Steps[ 0 ].Script );
		Assert.Equal( "-- Schema/plans/a/x.rollback.sql\n", manifest.Steps[ 0 ].Rollback );
	}

	[Fact]
	public void TheResourcesLineEndingsAreNormalized()
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources[ "Schema/plans/a/x.deploy.sql" ] = "create table t( c integer );\r\ncreate index ix on t( c );\r\n";

		SchemaManifest manifest = Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } );

		Assert.Equal( "create table t( c integer );\ncreate index ix on t( c );\n", manifest.Steps[ 0 ].Deploy );
	}

	[Fact]
	public void ADuplicateStepIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", Array.Empty<string>(), "x", "x" ) } ) );

		Assert.Contains( "Step 'a/x' appears more than once.", problems );
	}

	[Fact]
	public void ADuplicatePlanIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", Array.Empty<string>(), "x" ), Plan( "a", Array.Empty<string>(), "x" ) } ) );

		Assert.Contains( "Plan 'a' appears more than once.", problems );
	}

	[Fact]
	public void AMissingDependencyIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "nowhere" }, "x" ) } ) );

		Assert.Contains( "Plan 'a' requires 'nowhere', which is not in the manifest.", problems );
	}

	[Fact]
	public void ADependencyListedLaterIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "b" }, "x" ), Plan( "b", Array.Empty<string>(), "y" ) } ) );

		Assert.Contains( "Plan 'a' requires 'b', which comes after it", problems );
	}

	[Fact]
	public void ARequirementOnItselfIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "a" }, "x" ) } ) );

		Assert.Contains( "Plan 'a' requires itself.", problems );
	}

	[Theory]
	[InlineData( "deploy" )]
	[InlineData( "verify" )]
	[InlineData( "rollback" )]
	public void AMissingResourceIsRefused( string kind )
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources.Remove( $"Schema/plans/a/x.{kind}.sql" );

		string problems = Problems( () => Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) );

		Assert.Contains( $"Step 'a/x' has no embedded resource 'Schema/plans/a/x.{kind}.sql'.", problems );
	}

	[Fact]
	public void AnEmptyDeployIsRefused()
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources[ "Schema/plans/a/x.deploy.sql" ] = " \n";

		string problems = Problems( () => Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) );

		Assert.Contains( "Step 'a/x' has an empty deploy script.", problems );
	}

	[Fact]
	public void AReleasedPlanRequiringAnUnreleasedOneIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ),
												new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", new[] { "b" }, "x" ) } ) },
												new[] { Plan( "b", Array.Empty<string>(), "y" ) } ) );

		Assert.Contains( "Released plan 'a' requires the unreleased plan 'b'.", problems );
	}

	[Theory]
	[InlineData( "Plan" )]
	[InlineData( "plan_one" )]
	[InlineData( "-plan" )]
	[InlineData( "plan-" )]
	[InlineData( "1plan" )]
	public void ANameNotInKebabCaseIsRefused( string name )
	{
		string problems = Problems( () => Build( Resources( $"{name}/x", $"a/{name}" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( name, Array.Empty<string>(), "x" ), Plan( "a", Array.Empty<string>(), name ) } ) );

		Assert.Contains( $"Plan '{name}' is not named in kebab-case.", problems );
		Assert.Contains( $"Step 'a/{name}' is not named in kebab-case.", problems );
	}

	[Fact]
	public void ADuplicateReleaseIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ),
												new[]
												{
													new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
													new SchemaRelease( "0.1.0", new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
												},
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( "Release '0.1.0' appears more than once.", problems );
	}

	// A release named after an earlier version than the release before it is a mistyped name (issue #69).
	[Theory]
	[InlineData( "0.2.0", "0.1.5" )]
	[InlineData( "0.2.0", "0.2.0-beta.1" )]
	[InlineData( "0.10.0", "0.9.0" )]
	public void AReleaseNamedAfterAnEarlierVersionThanTheOneBeforeItIsRefused( string first, string second )
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ),
												new[]
												{
													new SchemaRelease( first, new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
													new SchemaRelease( second, new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
												},
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( $"Release '{second}' is not a later version than the release before it, '{first}'", problems );
	}

	// Release names in semantic versioning's precedence order (semver.org, item 11), each earlier than the
	// next: the list is compared pairwise, both ways.
	[Fact]
	public void ReleaseNamesCompareInSemanticVersioningPrecedence()
	{
		string[] ascending =
		{
			"0.9.0", "0.10.0", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2",
			"1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0", "2.0.0"
		};

		for( int earlier = 0; earlier < ascending.Length; earlier++ )
		{
			Assert.Equal( 0, SchemaManifest.ComparePrecedence( ascending[ earlier ], ascending[ earlier ] ) );

			for( int later = earlier + 1; later < ascending.Length; later++ )
			{
				Assert.True( SchemaManifest.ComparePrecedence( ascending[ earlier ], ascending[ later ] ) < 0,
							$"{ascending[ earlier ]} is not earlier than {ascending[ later ]}." );
				Assert.True( SchemaManifest.ComparePrecedence( ascending[ later ], ascending[ earlier ] ) > 0,
							$"{ascending[ later ]} is not later than {ascending[ earlier ]}." );
			}
		}
	}

	[Fact]
	public void AReleaseWithoutPlansIsRefused()
	{
		string problems = Problems( () => Build( Resources(), new[] { new SchemaRelease( "0.1.0", Array.Empty<SchemaPlan>() ) },
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( "Release '0.1.0' has no plan.", problems );
	}

	[Theory]
	[InlineData( "v1" )]
	[InlineData( "0.1" )]
	[InlineData( "01.0.0" )]
	[InlineData( "0.1.0+build" )]
	[InlineData( "0.1.0'" )]
	public void AReleaseNotNamedAfterAPackageVersionIsRefused( string release )
	{
		string problems = Problems( () => Build( Resources( "a/x" ),
												new[] { new SchemaRelease( release, new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( $"Release '{release}' is not named after a package version", problems );
	}

	[Fact]
	public void EveryProblemIsReportedAtOnce()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "nowhere" }, "x", "missing" ) } ) );

		Assert.Contains( "'nowhere', which is not in the manifest", problems );
		Assert.Contains( "Step 'a/missing' has no embedded resource", problems );
	}

	// Releases: each closes with its marker step, "<release>/schema-release", whose SQL is its marker
	// files, here written from the provider's template (the guarded statements below); the unreleased
	// plans come after every release.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void EachReleaseClosesWithItsMarkerStep( string provider )
	{
		SchemaManifest manifest = Build( Resources( "a/x", "b/y", "c/z" ),
										new[]
										{
											new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
											new SchemaRelease( "0.2.0-beta.1", new[] { Plan( "b", new[] { "a" }, "y" ) } )
										},
										new[] { Plan( "c", new[] { "b" }, "z" ) },
										ReleaseMarker( provider ) );

		Assert.Equal( new[] { "a/x", "0.1.0/schema-release", "b/y", "0.2.0-beta.1/schema-release", "c/z" },
					manifest.Steps.Select( step => step.Identity ) );
		Assert.Equal( "0.2.0-beta.1", manifest.CurrentRelease );

		SchemaStep first = manifest.Steps[ 1 ];
		SchemaStep second = manifest.Steps[ 3 ];

		Assert.Equal( "insert into schedulingSchema( identifier, release ) values ( 1, '0.1.0' );", first.Deploy );
		Assert.Equal( "delete from schedulingSchema where identifier = 1 and release = '0.1.0';", first.Rollback );
		Assert.Equal( "update schedulingSchema set release = '0.2.0-beta.1' where identifier = 1 and release = '0.1.0';", second.Deploy );
		Assert.Equal( "update schedulingSchema set release = '0.1.0' where identifier = 1 and release = '0.2.0-beta.1';", second.Rollback );

		Assert.Equal(
				provider == "Postgres"
					? "do $$ begin if ( select release from schedulingSchema ) is distinct from '0.1.0' then " +
					  "raise exception 'schedulingSchema.release is not 0.1.0'; end if; end $$;"
					: "select json( case when ( select release from schedulingSchema ) = '0.1.0' then '1' " +
					  "else 'schedulingSchema.release is not 0.1.0' end );",
				first.Verify );
		Assert.Equal( first.Deploy + "\n\n" + first.Verify, first.Script );
	}

	// Each release is a schema version numbered by its position, and the unreleased plans the next.
	[Fact]
	public void EachReleaseIsASchemaVersionAndTheUnreleasedPlansTheNext()
	{
		SchemaManifest manifest = Build( Resources( "a/x", "b/y", "c/z" ),
										new[]
										{
											new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
											new SchemaRelease( "0.2.0", new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
										},
										new[] { Plan( "c", Array.Empty<string>(), "z" ) } );

		SchemaVersion[] versions = manifest.ToSchemaVersions().ToArray();

		Assert.Equal( new[] { 1, 2, 3 }, versions.Select( version => version.Number ) );
		Assert.Equal( new[] { "a/x", "0.1.0/schema-release" }, versions[ 0 ].UpgradeScripts.Select( script => script.Name ) );
		Assert.Equal( new[] { "b/y", "0.2.0/schema-release" }, versions[ 1 ].UpgradeScripts.Select( script => script.Name ) );
		Assert.Equal( new[] { "c/z" }, versions[ 2 ].UpgradeScripts.Select( script => script.Name ) );
	}

	[Fact]
	public void WithoutUnreleasedPlansTheLastReleaseIsTheLastVersion()
	{
		SchemaManifest manifest = Build( Resources( "a/x" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
										Array.Empty<SchemaPlan>() );

		Assert.Equal( new[] { 1 }, manifest.ToSchemaVersions().Select( version => version.Number ) );
	}

	// --- The release marker files ---

	// A release lacking its marker files is refused, with the other problems, by a message naming the
	// release, the missing resources and the command that writes them. Before the first release, no
	// marker file is needed (AManifestFromValidResourcesLoads).
	[Fact]
	public void AReleaseLackingItsMarkerFilesIsRefusedNamingTheCommand()
	{
		string problems = Problems( () => BuildWithoutMarkerFiles(
										Resources( "a/x" ),
										new[] { new SchemaRelease( "0.2.0", new[] { Plan( "a", new[] { "nowhere" }, "x" ) } ) } ) );

		Assert.Contains( "Release '0.2.0' lacks its marker files: the provider embeds no resource " +
						"'Schema/releases/0.2.0/schema-release.deploy.sql', 'Schema/releases/0.2.0/schema-release.verify.sql', " +
						"'Schema/releases/0.2.0/schema-release.rollback.sql'.", problems );
		Assert.Contains( "dotnet run --project build/Pug.Schedula.SchemaFiles -- release-markers", problems );
		Assert.Contains( "'nowhere', which is not in the manifest", problems );
	}

	[Theory]
	[InlineData( "deploy" )]
	[InlineData( "verify" )]
	[InlineData( "rollback" )]
	public void AReleaseLackingOneMarkerFileIsRefused( string kind )
	{
		SchemaRelease[] releases = { new( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) };
		Dictionary<string, string> resources = Resources( "a/x" );

		foreach( ( string resource, string sql ) in SchemaReleaseMarkerFiles.Generate( releases, AnyMarker ) )
			resources[ resource ] = sql;

		resources.Remove( $"Schema/releases/0.1.0/schema-release.{kind}.sql" );

		string problems = Problems( () => BuildWithoutMarkerFiles( resources, releases ) );

		Assert.Contains( "Release '0.1.0' lacks its marker files: the provider embeds no resource " +
						$"'Schema/releases/0.1.0/schema-release.{kind}.sql'. Write them with", problems );
	}

	// The marker step's SQL is its files' text, line endings normalized, whatever the template would
	// write today: a released marker is frozen.
	[Fact]
	public void AReleasesMarkerStepIsItsFilesText()
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources[ "Schema/releases/0.1.0/schema-release.deploy.sql" ] = "-- frozen deploy\r\n";
		resources[ "Schema/releases/0.1.0/schema-release.verify.sql" ] = "-- frozen verify\n";
		resources[ "Schema/releases/0.1.0/schema-release.rollback.sql" ] = "-- frozen rollback\n";

		SchemaStep marker = BuildWithoutMarkerFiles( resources,
													new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) } )
							.Steps[ 1 ];

		Assert.Equal( "0.1.0/schema-release", marker.Identity );
		Assert.Equal( "-- frozen deploy\n", marker.Deploy );
		Assert.Equal( "-- frozen verify\n", marker.Verify );
		Assert.Equal( "-- frozen rollback\n", marker.Rollback );
	}

	// The release-markers command's writer: in a provider project's folder, the three files of every
	// release that lacks them, under the resource names the manifest reads, each holding the template's
	// text for that release and the one before it; a file that exists is never overwritten, whatever it
	// holds, and a second run writes nothing.
	[Fact]
	public void TheMarkerFilesAreWrittenForTheReleasesLackingThemAndNeverOverwritten()
	{
		string directory = Path.Combine( Path.GetTempPath(), $"schema-release-markers-{Guid.NewGuid():N}" );

		try
		{
			SchemaRelease[] releases =
			{
				new( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
				new( "0.2.0", new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
			};

			string kept = Path.Combine( directory, "Schema", "releases", "0.1.0", "schema-release.verify.sql" );
			Directory.CreateDirectory( Path.GetDirectoryName( kept )! );
			File.WriteAllText( kept, "-- frozen, not the template's\n" );

			IReadOnlyList<string> written = SchemaReleaseMarkerFiles.WriteMissing( directory, releases, AnyMarker );

			Assert.Equal(
					new[]
					{
						"Schema/releases/0.1.0/schema-release.deploy.sql", "Schema/releases/0.1.0/schema-release.rollback.sql",
						"Schema/releases/0.2.0/schema-release.deploy.sql", "Schema/releases/0.2.0/schema-release.verify.sql",
						"Schema/releases/0.2.0/schema-release.rollback.sql"
					},
					written.Select( path => Path.GetRelativePath( directory, path ).Replace( '\\', '/' ) ) );

			Assert.Equal( "-- frozen, not the template's\n", File.ReadAllText( kept ) );
			Assert.Equal( AnyMarker.Deploy( "0.1.0", null ), File.ReadAllText( written[ 0 ] ) );
			Assert.Equal( AnyMarker.Deploy( "0.2.0", "0.1.0" ), File.ReadAllText( written[ 2 ] ) );
			Assert.Equal( AnyMarker.Rollback( "0.2.0", "0.1.0" ), File.ReadAllText( written[ 4 ] ) );

			Assert.Empty( SchemaReleaseMarkerFiles.WriteMissing( directory, releases, AnyMarker ) );
			Assert.Equal( "-- frozen, not the template's\n", File.ReadAllText( kept ) );
		}
		finally
		{
			if( Directory.Exists( directory ) )
				Directory.Delete( directory, recursive: true );
		}
	}

	// A release not named after a package version could not be written into SQL as a literal: the
	// writer refuses it before writing any file.
	[Fact]
	public void TheMarkerFilesOfAReleaseWithAnInvalidNameAreRefused()
	{
		string directory = Path.Combine( Path.GetTempPath(), $"schema-release-markers-{Guid.NewGuid():N}" );

		try
		{
			SchemaRelease[] releases =
			{
				new( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
				new( "0.2.0'", new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
			};

			InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
					() => SchemaReleaseMarkerFiles.WriteMissing( directory, releases, AnyMarker ) );

			Assert.Contains( "'0.2.0''", exception.Message );
			Assert.False( Directory.Exists( directory ) );
		}
		finally
		{
			if( Directory.Exists( directory ) )
				Directory.Delete( directory, recursive: true );
		}
	}
}
