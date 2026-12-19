using System.Text;

namespace Pug.Schedula.Data.Schema
{
	// The files of each release's closing marker step, Schema/releases/<release>/schema-release.{deploy,
	// verify,rollback}.sql in a provider project. A released marker is frozen text, like a plan's step: the
	// manifest loads these files and the schema lock hashes them. They are written once, when a release
	// is assigned, from the provider's ISchemaReleaseMarker template (the release-markers command of
	// build/Pug.Schedula.SchemaFiles), and never written again, so a later change to the template only
	// shapes the markers of releases assigned after it.
	//
	// Internal: the tests and build/Pug.Schedula.SchemaFiles see it.
	internal static class SchemaReleaseMarkerFiles
	{
		// The marker files of every release whose name is a semantic version, in release order, each as its
		// resource name (its path in the provider project) and its SQL, exactly as the template writes it:
		// no line ending is added, since the lock hashes the text the manifest loads. A release's previous
		// release is the one listed before it, as the manifest runs them. A release with any other name is
		// left out: the manifest refuses it, and its name could not be written into SQL as a literal.
		public static IReadOnlyList<(string Resource, string Sql)> Generate( IReadOnlyList<SchemaRelease> releases,
																			ISchemaReleaseMarker marker )
		{
			List<(string Resource, string Sql)> files = new();
			string? previous = null;

			foreach( SchemaRelease release in releases )
			{
				if( SchemaManifest.SemanticVersion.IsMatch( release.Name ) )
				{
					files.Add( ( SchemaManifest.ReleaseMarkerResource( release.Name, "deploy" ), marker.Deploy( release.Name, previous ) ) );
					files.Add( ( SchemaManifest.ReleaseMarkerResource( release.Name, "verify" ), marker.Verify( release.Name ) ) );
					files.Add( ( SchemaManifest.ReleaseMarkerResource( release.Name, "rollback" ), marker.Rollback( release.Name, previous ) ) );
				}

				previous = release.Name;
			}

			return files;
		}

		// Writes, under providerDirectory (the provider project's folder, where a resource's logical name is
		// its path), every marker file of releases that does not exist yet, and returns the paths written.
		// An existing file is never overwritten, whatever it holds: a released marker is frozen. A release
		// whose name is not a semantic version throws an InvalidOperationException before any file is
		// written, rather than being left out silently.
		public static IReadOnlyList<string> WriteMissing( string providerDirectory, IReadOnlyList<SchemaRelease> releases,
														ISchemaReleaseMarker marker )
		{
			string[] invalid = releases.Select( release => release.Name )
										.Where( name => !SchemaManifest.SemanticVersion.IsMatch( name ) )
										.ToArray();

			if( invalid.Length > 0 )
				throw new InvalidOperationException(
						$"No marker file was written: the releases {string.Join( ", ", invalid.Select( name => $"'{name}'" ) )} " +
						"are not named after a package version (a semantic version such as 0.1.0)." );

			// No byte order mark, which the lock's hash would include on a reader that kept it.
			UTF8Encoding encoding = new( encoderShouldEmitUTF8Identifier: false );
			List<string> written = new();

			foreach( ( string resource, string sql ) in Generate( releases, marker ) )
			{
				string path = Path.Combine( providerDirectory, resource );

				// A release listed twice yields its files twice; the first write wins, as for any file
				// that exists.
				if( File.Exists( path ) )
					continue;

				Directory.CreateDirectory( Path.GetDirectoryName( path )! );

				// CreateNew: a file created meanwhile fails the write instead of being replaced.
				using( FileStream stream = new( path, FileMode.CreateNew, FileAccess.Write ) )
				using( StreamWriter writer = new( stream, encoding ) )
					writer.Write( sql );

				written.Add( path );
			}

			return written;
		}
	}
}
