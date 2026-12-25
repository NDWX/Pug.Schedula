using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Pug.Application.Data;

namespace Pug.Schedula.Data.Schema
{
	// A store's schema: its released plans, release by release, then the plans no release has shipped
	// yet (allowed on a branch, refused by a release build). The manifest, not the resource names,
	// decides the order the steps run in and their names. It holds no SQL of its own: each step's SQL is
	// read eagerly, when the manifest is built, from the provider assembly's embedded resources
	// Schema/plans/<plan>/<step>.{deploy,verify,rollback}.sql, and each release's closing marker step from
	// Schema/releases/<release>/schema-release.{deploy,verify,rollback}.sql. The marker's files are frozen
	// text like a plan's step: SchemaReleaseMarkerFiles writes them once, from the provider's
	// ISchemaReleaseMarker, when the release is assigned, and the manifest never generates them, so a
	// later change to that template cannot change a released marker (or its locked hashes). Of the
	// ISchemaReleaseMarker, the manifest uses only the precondition, in Render, which is not a step.
	//
	// The manifest is validated as it is built, and every problem found is reported at once in one
	// InvalidOperationException. A provider keeps its manifest in a static, since ApplicationData calls
	// InitializeUpgradeScripts() from its constructor.
	public sealed class SchemaManifest
	{
		// The name of the marker step at the end of each release, whose identity is
		// "<release>/schema-release". A release name is a semantic version and never kebab-case, so that
		// identity cannot collide with a plan's step.
		public const string ReleaseMarkerStep = "schema-release";

		// The command that writes the marker files of every release lacking them, which the manifest's
		// problem for a release without its files names.
		internal const string ReleaseMarkersCommand = "dotnet run --project build/Pug.Schedula.SchemaFiles -- release-markers";

		private static readonly Regex KebabCase = new( "^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant );

		// A semantic version without build metadata (NuGet ignores it): the package version a release is
		// named after. It holds no quote, so the release marker can write it into its SQL as a literal.
		internal static readonly Regex SemanticVersion = new(
				@"^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
				RegexOptions.CultureInvariant );

		private readonly IReadOnlyList<IReadOnlyList<SchemaStep>> _releaseSteps;
		private readonly IReadOnlyList<SchemaStep> _unreleasedSteps;
		private readonly ISchemaReleaseMarker _releaseMarker;

		public SchemaManifest( Assembly assembly, string store, IReadOnlyList<SchemaRelease> releases,
								IReadOnlyList<SchemaPlan> unreleased, ISchemaReleaseMarker releaseMarker )
			: this( resource => ReadResource( assembly, resource ), store, releases, unreleased, releaseMarker )
		{
		}

		// The seam the tests use: readResource returns a resource's text, or null when there is none.
		internal SchemaManifest( Func<string, string?> readResource, string store, IReadOnlyList<SchemaRelease> releases,
								IReadOnlyList<SchemaPlan> unreleased, ISchemaReleaseMarker releaseMarker )
		{
			Store = store;
			Releases = releases;
			Unreleased = unreleased;
			_releaseMarker = releaseMarker;

			List<string> problems = new();

			// Every plan in the manifest, to tell a requirement on a later plan from one on a plan that does
			// not exist, and the unreleased ones, to name the most likely mistake in the message.
			HashSet<string> allPlans = new( releases.SelectMany( release => release.Plans ).Concat( unreleased )
														.Select( plan => plan.Name ), StringComparer.Ordinal );
			HashSet<string> unreleasedPlans = new( unreleased.Select( plan => plan.Name ), StringComparer.Ordinal );

			// The plans already listed, in manifest order: a plan may require only these.
			HashSet<string> earlierPlans = new( StringComparer.Ordinal );
			HashSet<string> releaseNames = new( StringComparer.Ordinal );

			List<IReadOnlyList<SchemaStep>> releaseSteps = new();
			string? previousRelease = null;

			foreach( SchemaRelease release in releases )
			{
				// Releases are listed in the order they shipped, and each is named after the package version
				// that shipped it, so each name is a later version than the one before: a name out of order
				// (0.1.5 after 0.2.0) is a mistyped one. Only a valid name that is not a repeat is compared,
				// with the release before it when that one's name is valid too.
				if( !SemanticVersion.IsMatch( release.Name ) )
					problems.Add( $"Release '{release.Name}' is not named after a package version (a semantic version such as 0.1.0)." );
				else if( !releaseNames.Add( release.Name ) )
					problems.Add( $"Release '{release.Name}' appears more than once." );
				else if( previousRelease is not null && SemanticVersion.IsMatch( previousRelease ) &&
						ComparePrecedence( release.Name, previousRelease ) <= 0 )
					problems.Add( $"Release '{release.Name}' is not a later version than the release before it, '{previousRelease}': " +
								"releases are listed in the order they shipped, each named after a later package version." );

				if( release.Plans.Count == 0 )
					problems.Add( $"Release '{release.Name}' has no plan." );

				List<SchemaStep> steps = new();

				foreach( SchemaPlan plan in release.Plans )
					steps.AddRange( LoadPlan( plan, readResource, earlierPlans, allPlans, unreleasedPlans, true, problems ) );

				// The release's closing marker, after its plans: it records the release in the database. Its
				// files are looked for only under a valid name, which is also the folder they are in.
				if( SemanticVersion.IsMatch( release.Name ) )
				{
					SchemaStep? marker = LoadReleaseMarker( release.Name, readResource, problems );

					if( marker is not null )
						steps.Add( marker );
				}

				releaseSteps.Add( steps );
				previousRelease = release.Name;
			}

			List<SchemaStep> unreleasedSteps = new();

			foreach( SchemaPlan plan in unreleased )
				unreleasedSteps.AddRange( LoadPlan( plan, readResource, earlierPlans, allPlans, unreleasedPlans, false, problems ) );

			if( problems.Count > 0 )
				throw new InvalidOperationException(
						$"The schema manifest of the {store} is invalid:{Environment.NewLine}- " +
						string.Join( Environment.NewLine + "- ", problems ) );

			_releaseSteps = releaseSteps;
			_unreleasedSteps = unreleasedSteps;
			Steps = releaseSteps.SelectMany( steps => steps ).Concat( unreleasedSteps ).ToArray();
			ReleasedSteps = releases.Zip( releaseSteps, ( release, steps ) => steps.Select( step => ( release.Name, step ) ) )
									.SelectMany( steps => steps )
									.ToArray();
		}

		// The store the manifest describes, as the manifest's error messages name it.
		public string Store { get; }

		public IReadOnlyList<SchemaRelease> Releases { get; }

		public IReadOnlyList<SchemaPlan> Unreleased { get; }

		// Every step in the order it runs: each release's plans and its closing marker, release by
		// release, then the unreleased plans.
		public IReadOnlyList<SchemaStep> Steps { get; }

		// The release the package needs the database to hold: the last one, or null before the first.
		public string? CurrentRelease => Releases.Count == 0 ? null : Releases[ Releases.Count - 1 ].Name;

		// Every released step with the name of its release, in the order they run: what the schema lock
		// (SchemaLock) freezes.
		internal IReadOnlyList<(string Release, SchemaStep Step)> ReleasedSteps { get; }

		// The steps as Pug.Application.Data schema versions: each release is a version numbered by its
		// position (1 for the first), and the unreleased plans, when there are any, are the version after
		// the last release. Each step is one upgrade script named by its identity, whose script is the
		// step's Script (deploy, then verify) and whose rollback is the step's rollback.
		public IEnumerable<SchemaVersion> ToSchemaVersions()
		{
			List<SchemaVersion> versions = new();

			foreach( IReadOnlyList<SchemaStep> steps in _releaseSteps )
				versions.Add( new SchemaVersion( versions.Count + 1, steps.Select( ToUpgradeScript ).ToArray() ) );

			if( _unreleasedSteps.Count > 0 )
				versions.Add( new SchemaVersion( versions.Count + 1, _unreleasedSteps.Select( ToUpgradeScript ).ToArray() ) );

			return versions;
		}

		// The schema as one SQL file for a database administrator to run by hand (the DBA file): the steps
		// of the releases after afterRelease, or of every release when afterRelease is null (a new
		// database), each in a transaction of its own. Before the first step, the release marker's
		// precondition raises an error unless the database holds afterRelease (or, when it is null, records
		// no release), so a file run on a database at another release stops before any step commits. It
		// holds released steps only: a database that ran a plan no release has shipped could not be
		// migrated by any later release's file, since the plan may still change or move before it is
		// released. An afterRelease the manifest does not list is refused with an ArgumentException.
		public string Render( string? afterRelease ) => Render( afterRelease, false );

		// Render, with the unreleased plans appended after the releases when includeUnreleased is set: the
		// tests apply manifests holding unreleased plans this way. The header then says the file is for
		// testing only.
		internal string Render( string? afterRelease, bool includeUnreleased )
		{
			int first = 0;

			if( afterRelease is not null )
			{
				int index = Releases.Select( release => release.Name ).ToList().IndexOf( afterRelease );

				if( index < 0 )
					throw new ArgumentException( $"Release '{afterRelease}' is not in the manifest of the {Store}.", nameof( afterRelease ) );

				first = index + 1;
			}

			string[] covered = Releases.Skip( first ).Select( release => release.Name ).ToArray();
			bool unreleased = includeUnreleased && Unreleased.Count > 0;

			// The file's line endings are LF whatever the operating system, like the steps' SQL.
			StringBuilder file = new();

			void Line( string text ) => file.Append( text ).Append( '\n' );

			Line( $"-- Pug.Schedula: the schema upgrade of the {Store}, to run by hand." );
			Line( $"-- Releases applied: {( covered.Length == 0 ? "none" : string.Join( ", ", covered ) )}." );

			if( unreleased )
				Line( $"-- FOR TESTING ONLY: it also applies the unreleased plans {string.Join( ", ", Unreleased.Select( plan => plan.Name ) )}; " +
					  "never run it on a database that is kept." );

			Line( afterRelease is null
				? "-- The database must be new: it must hold no release and none of the store's tables."
				: $"-- The database must already hold release {afterRelease} (the release column of its schedulingSchema table)." );
			Line( "-- A database migrated with such a file is migrated by hand, with the file of each later release, for its" );
			Line( "-- whole life: no migration tool's journal (DbUp's or Sqetch's) records the steps, so a tool would run them again." );
			Line( "-- Each step runs in a transaction of its own and ends with its verify, which raises an error when the step" );
			Line( "-- did not take effect. Run the file with a client that stops at the first error, so the failed step rolls" );
			Line( "-- back and nothing after it runs: psql -v ON_ERROR_STOP=1 -f <file> on PostgreSQL, the sqlite3 shell with" );
			Line( "-- -bail (or .bail on) on SQLite. Never run it through Microsoft.Data.Sqlite's ExecuteNonQuery, which discards" );
			Line( "-- the errors of the statements after the first one that returns rows." );

			// The precondition, outside any step's transaction: it only reads, and its error stops the file
			// before the first step.
			Line( string.Empty );
			Line( afterRelease is null
				? "-- precondition: the database records no schema release (it is new); this statement raises an error otherwise."
				: $"-- precondition: the database is at schema release {afterRelease}; this statement raises an error otherwise." );
			Line( _releaseMarker.Precondition( afterRelease ) );

			// The covered releases' steps, then the unreleased ones when asked for, whose release is null.
			IEnumerable<(string? Release, SchemaStep Step)> steps =
				ReleasedSteps.Where( step => covered.Contains( step.Release ) )
							.Select( step => ( (string?)step.Release, step.Step ) );

			if( unreleased )
				steps = steps.Concat( _unreleasedSteps.Select( step => ( (string?)null, step ) ) );

			foreach( ( string? release, SchemaStep step ) in steps )
			{
				Line( string.Empty );
				Line( release is null
					? $"-- step {step.Identity} (unreleased)"
					: $"-- step {step.Identity} (release {release})" );
				Line( "begin;" );
				Line( step.Script.TrimEnd( '\n' ) );
				Line( "commit;" );
			}

			return file.ToString();
		}

		// The precedence of two release names that the SemanticVersion pattern matched (semantic versioning
		// 2.0, item 11): negative when left is the earlier version. X.Y.Z compare numerically; a version with
		// a pre-release label comes before the same X.Y.Z without one; two labels compare identifier by
		// identifier, numeric identifiers numerically and before alphanumeric ones, alphanumeric ones in
		// ASCII order, and a label that is a prefix of the other comes first. 0.2.0-beta.2 is therefore
		// earlier than 0.2.0-beta.11, which is earlier than 0.2.0. The names hold no build metadata.
		internal static int ComparePrecedence( string left, string right )
		{
			// Numbers compared as text, so that no size overflows: without leading zeros, the longer is the
			// larger, and equal lengths compare in ordinal order.
			static int CompareNumbers( string a, string b )
			{
				a = a.TrimStart( '0' );
				b = b.TrimStart( '0' );

				return a.Length != b.Length ? a.Length.CompareTo( b.Length ) : Math.Sign( string.CompareOrdinal( a, b ) );
			}

			// The first '-' ends X.Y.Z, which holds none; the label after it may hold more.
			string[] leftParts = left.Split( '-', 2 );
			string[] rightParts = right.Split( '-', 2 );
			string[] leftCore = leftParts[ 0 ].Split( '.' );
			string[] rightCore = rightParts[ 0 ].Split( '.' );

			for( int index = 0; index < 3; index++ )
			{
				int core = CompareNumbers( leftCore[ index ], rightCore[ index ] );

				if( core != 0 )
					return core;
			}

			bool leftLabelled = leftParts.Length == 2;
			bool rightLabelled = rightParts.Length == 2;

			if( !leftLabelled || !rightLabelled )
				return leftLabelled == rightLabelled ? 0 : leftLabelled ? -1 : 1;

			string[] leftLabel = leftParts[ 1 ].Split( '.' );
			string[] rightLabel = rightParts[ 1 ].Split( '.' );

			for( int index = 0; index < Math.Min( leftLabel.Length, rightLabel.Length ); index++ )
			{
				bool leftNumeric = leftLabel[ index ].All( char.IsAsciiDigit );
				bool rightNumeric = rightLabel[ index ].All( char.IsAsciiDigit );

				int identifier = leftNumeric && rightNumeric ? CompareNumbers( leftLabel[ index ], rightLabel[ index ] )
					: leftNumeric ? -1
					: rightNumeric ? 1
					: Math.Sign( string.CompareOrdinal( leftLabel[ index ], rightLabel[ index ] ) );

				if( identifier != 0 )
					return identifier;
			}

			return leftLabel.Length.CompareTo( rightLabel.Length );
		}

		private static UpgradeScript ToUpgradeScript( SchemaStep step ) =>
			new( step.Identity, string.Empty, step.Script, step.Rollback );

		// Validates one plan where it stands in the manifest and loads its steps' SQL, adding what is
		// wrong to problems. The plan joins earlierPlans afterwards, so the plans after it may require it.
		private static IEnumerable<SchemaStep> LoadPlan( SchemaPlan plan, Func<string, string?> readResource,
														HashSet<string> earlierPlans, HashSet<string> allPlans,
														HashSet<string> unreleasedPlans, bool released, List<string> problems )
		{
			if( !KebabCase.IsMatch( plan.Name ) )
				problems.Add( $"Plan '{plan.Name}' is not named in kebab-case." );

			foreach( string required in plan.Requires )
			{
				if( required == plan.Name )
					problems.Add( $"Plan '{plan.Name}' requires itself." );
				else if( earlierPlans.Contains( required ) )
					continue;
				else if( released && unreleasedPlans.Contains( required ) )
					problems.Add( $"Released plan '{plan.Name}' requires the unreleased plan '{required}'." );
				else if( allPlans.Contains( required ) )
					problems.Add( $"Plan '{plan.Name}' requires '{required}', which comes after it: a plan must come after the plans it requires." );
				else
					problems.Add( $"Plan '{plan.Name}' requires '{required}', which is not in the manifest." );
			}

			// A plan listed again is reported here, and its steps are still checked.
			if( !earlierPlans.Add( plan.Name ) )
				problems.Add( $"Plan '{plan.Name}' appears more than once." );

			if( plan.Steps.Count == 0 )
				problems.Add( $"Plan '{plan.Name}' has no step." );

			HashSet<string> stepNames = new( StringComparer.Ordinal );
			List<SchemaStep> steps = new();

			foreach( string step in plan.Steps )
			{
				if( !KebabCase.IsMatch( step ) )
					problems.Add( $"Step '{plan.Name}/{step}' is not named in kebab-case." );

				if( !stepNames.Add( step ) )
					problems.Add( $"Step '{plan.Name}/{step}' appears more than once." );

				string? deploy = ReadStepResource( plan.Name, step, "deploy", readResource, problems );
				string? verify = ReadStepResource( plan.Name, step, "verify", readResource, problems );
				string? rollback = ReadStepResource( plan.Name, step, "rollback", readResource, problems );

				// Only the deploy must hold SQL: a verify can be empty where no cheap check exists, and the
				// rollback's correctness is the step's author's to review.
				if( deploy is not null && string.IsNullOrWhiteSpace( deploy ) )
					problems.Add( $"Step '{plan.Name}/{step}' has an empty deploy script." );

				if( deploy is not null && verify is not null && rollback is not null )
					steps.Add( new SchemaStep( plan.Name, step, deploy, verify, rollback ) );
			}

			return steps;
		}

		// Loads a release's marker step from its three resources, adding what is wrong to problems. A
		// release lacking any of them is one problem, naming the missing resources and the command that
		// writes them; null then, as when the deploy is empty.
		private static SchemaStep? LoadReleaseMarker( string release, Func<string, string?> readResource, List<string> problems )
		{
			string identity = $"{release}/{ReleaseMarkerStep}";
			string?[] texts = StepKinds.Select( kind => ReadResourceText( ReleaseMarkerResource( release, kind ), readResource ) ).ToArray();
			string[] missing = StepKinds.Where( ( _, index ) => texts[ index ] is null )
										.Select( kind => $"'{ReleaseMarkerResource( release, kind )}'" )
										.ToArray();

			if( missing.Length > 0 )
			{
				problems.Add( $"Release '{release}' lacks its marker files: the provider embeds no resource {string.Join( ", ", missing )}. " +
							  $"Write them with '{ReleaseMarkersCommand}', which writes the marker files of every release " +
							  "lacking them from the provider's release marker template and never overwrites a file, then build again." );

				return null;
			}

			if( string.IsNullOrWhiteSpace( texts[ 0 ] ) )
			{
				problems.Add( $"Step '{identity}' has an empty deploy script." );

				return null;
			}

			return new SchemaStep( release, ReleaseMarkerStep, texts[ 0 ]!, texts[ 1 ]!, texts[ 2 ]! );
		}

		// A step's three resources, in the order a step holds them.
		internal static readonly string[] StepKinds = { "deploy", "verify", "rollback" };

		// The logical name of one of a plan's step's resources: its path in the provider project too.
		internal static string PlanStepResource( string plan, string step, string kind ) =>
			$"Schema/plans/{plan}/{step}.{kind}.sql";

		// The logical name of one of a release's marker resources: its path in the provider project too,
		// where SchemaReleaseMarkerFiles writes it.
		internal static string ReleaseMarkerResource( string release, string kind ) =>
			$"Schema/releases/{release}/{ReleaseMarkerStep}.{kind}.sql";

		// Reads one of a plan's step's three resources, adding a problem when there is none.
		private static string? ReadStepResource( string plan, string step, string kind,
												Func<string, string?> readResource, List<string> problems )
		{
			string resource = PlanStepResource( plan, step, kind );
			string? text = ReadResourceText( resource, readResource );

			if( text is null )
				problems.Add( $"Step '{plan}/{step}' has no embedded resource '{resource}'." );

			return text;
		}

		// A resource's text with its line endings normalized to LF, so the SQL a step holds is the same on
		// every operating system, whatever the checkout did to the file; null when there is none.
		private static string? ReadResourceText( string resource, Func<string, string?> readResource ) =>
			readResource( resource )?.Replace( "\r\n", "\n" );

		private static string? ReadResource( Assembly assembly, string resource )
		{
			using Stream? stream = assembly.GetManifestResourceStream( resource );

			if( stream is null )
				return null;

			// StreamReader drops a byte order mark, so it never reaches the SQL.
			using StreamReader reader = new( stream );

			return reader.ReadToEnd();
		}
	}
}
