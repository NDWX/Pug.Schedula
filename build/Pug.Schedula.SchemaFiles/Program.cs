using System.Text;
using Pug.Schedula.Data.Schema;
using PostgresSchema = Pug.Schedula.Data.Postgres.ScheduleStoreSchema;
using SqliteSchema = Pug.Schedula.Data.SQLite.ScheduleStoreSchema;

namespace Pug.Schedula.SchemaFiles
{
	// Two commands. The first writes, for each schedule store provider, the SQL files for database
	// administrators that a release or a pre-release attaches to its GitHub release (docs/schema-steps.md,
	// "Applying the schema"):
	//
	//   pug-schedula-<provider>-<version>.sql              SchemaManifest.Render( null ): every schema
	//                                                        release, for a new database;
	//   pug-schedula-<provider>-<release>-to-<version>.sql SchemaManifest.Render( release ), for each
	//                                                        schema release before the manifest's newest:
	//                                                        a database at that release upgraded in one file.
	//
	// <version> is the package version being released, X.Y.Z or a pre-release's X.Y.Z-pre.<stamp>, so every
	// file name says which packages it serves, including a version that changed no schema and so has no
	// schema release of its own: its files then end at the newest earlier schema release, which is the one
	// its packages need. No upgrade file starts at the newest schema release, since it would hold no step.
	//
	//   Pug.Schedula.SchemaFiles <output directory> <package version>
	//
	// It fails when a provider's manifest has no schema release at all: such a file would hold no step.
	// build/build.ps1 -Stage schema-files runs it on the build the tests ran, for release builds only
	// (-SchemaRelease: every release and pre-release tag), whose tests have already refused unreleased plans.
	//
	// The second writes the marker files of every schema release that lacks them, in each provider's
	// source folder (src/Pug.Schedula.Data.<provider>/Schema/releases/<release>/schema-release.{deploy,
	// verify,rollback}.sql), from the provider's release marker template; it never overwrites a file. The
	// release commit runs it once after assigning a release in both ScheduleStoreSchema.cs files, since a
	// manifest refuses a release without its marker files (docs/schema-steps.md, "Releasing"):
	//
	//   Pug.Schedula.SchemaFiles release-markers [<repository root>]
	//
	// The repository root is the folder holding Pug.Schedula.slnx; without the argument, the current
	// folder or the nearest folder above it that holds that file. It reads the providers' release lists,
	// never their manifests, which would refuse the very releases it is to complete.
	internal static class Program
	{
		private const string RenderUsage = "Pug.Schedula.SchemaFiles <output directory> <package version>";
		private const string ReleaseMarkersUsage = "Pug.Schedula.SchemaFiles release-markers [<repository root>]";

		private static int Main( string[] arguments )
		{
			if( arguments.Length is 1 or 2 && arguments[ 0 ] == "release-markers" )
				return WriteReleaseMarkers( arguments.Length == 2 ? arguments[ 1 ] : null );

			if( arguments.Length != 2 )
			{
				Console.Error.WriteLine( $"Usage: {RenderUsage}{Environment.NewLine}       {ReleaseMarkersUsage}" );

				return 2;
			}

			string directory = Path.GetFullPath( arguments[ 0 ] );
			string version = arguments[ 1 ];

			// The provider's name in the file names, and its manifest.
			(string Provider, SchemaManifest Manifest)[] stores =
			{
				( "postgres", PostgresSchema.Manifest ),
				( "sqlite", SqliteSchema.Manifest )
			};

			string[] withoutRelease = stores.Where( store => store.Manifest.Releases.Count == 0 )
											.Select( store => $"the {store.Manifest.Store}" )
											.ToArray();

			if( withoutRelease.Length > 0 )
			{
				Console.Error.WriteLine( "No schema release to render: no SchemaRelease is listed yet in the manifest of " +
										$"{string.Join( " or in that of ", withoutRelease )} (docs/schema-steps.md, Releasing)." );

				return 1;
			}

			Directory.CreateDirectory( directory );

			// The steps' SQL is read with LF line endings, and Render writes LF, so the files are the same on
			// every operating system; no byte order mark, which psql would read as part of the first line.
			UTF8Encoding encoding = new( encoderShouldEmitUTF8Identifier: false );

			foreach( ( string provider, SchemaManifest manifest ) in stores )
			{
				Write( $"pug-schedula-{provider}-{version}.sql", manifest.Render( null ) );

				foreach( SchemaRelease earlier in manifest.Releases.Take( manifest.Releases.Count - 1 ) )
					Write( $"pug-schedula-{provider}-{earlier.Name}-to-{version}.sql", manifest.Render( earlier.Name ) );
			}

			return 0;

			void Write( string name, string content )
			{
				string path = Path.Combine( directory, name );

				File.WriteAllText( path, content, encoding );
				Console.WriteLine( $"wrote {path}" );
			}
		}

		// The release-markers command (see the header).
		private static int WriteReleaseMarkers( string? repositoryRoot )
		{
			string? root = repositoryRoot is not null ? Path.GetFullPath( repositoryRoot ) : FindRepositoryRoot();

			if( root is null || !File.Exists( Path.Combine( root, "Pug.Schedula.slnx" ) ) )
			{
				Console.Error.WriteLine( repositoryRoot is not null
					? $"{root} is not the repository root: it holds no Pug.Schedula.slnx."
					: "No Pug.Schedula.slnx in the current folder or above it: run the command inside the repository, " +
					  $"or name its root ({ReleaseMarkersUsage})." );

				return 1;
			}

			// Each provider's project folder, where a resource's logical name is its path, with its release
			// list and its template.
			(string Project, IReadOnlyList<SchemaRelease> Releases, ISchemaReleaseMarker Marker)[] providers =
			{
				( "src/Pug.Schedula.Data.Postgres", PostgresSchema.Releases, new PostgresSchema.ReleaseMarker() ),
				( "src/Pug.Schedula.Data.SQLite", SqliteSchema.Releases, new SqliteSchema.ReleaseMarker() )
			};

			foreach( ( string project, IReadOnlyList<SchemaRelease> releases, ISchemaReleaseMarker marker ) in providers )
			{
				string directory = Path.Combine( root, project );

				if( !File.Exists( Path.Combine( directory, Path.GetFileName( project ) + ".csproj" ) ) )
				{
					Console.Error.WriteLine( $"{directory} holds no {Path.GetFileName( project )}.csproj: the provider project moved." );

					return 1;
				}

				IReadOnlyList<string> written;

				try
				{
					written = SchemaReleaseMarkerFiles.WriteMissing( directory, releases, marker );
				}
				catch( Exception exception ) when( exception is InvalidOperationException or IOException )
				{
					Console.Error.WriteLine( $"{project}: {exception.Message}" );

					return 1;
				}

				foreach( string path in written )
					Console.WriteLine( $"wrote {path}" );

				if( written.Count == 0 )
					Console.WriteLine( $"{project}: every release already has its marker files." );
			}

			Console.WriteLine( "Run the tests next: SchemaLockTests prints the lines to append to each Schema/schema.lock " +
							   "for a release that is not in it yet." );

			return 0;
		}

		// The current folder, or the nearest folder above it, that holds Pug.Schedula.slnx; null when none
		// does.
		private static string? FindRepositoryRoot()
		{
			for( DirectoryInfo? directory = new( Directory.GetCurrentDirectory() ); directory is not null; directory = directory.Parent )
				if( File.Exists( Path.Combine( directory.FullName, "Pug.Schedula.slnx" ) ) )
					return directory.FullName;

			return null;
		}
	}
}
