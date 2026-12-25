namespace Pug.Schedula.Data.Schema
{
	// Reads the X.Y.Z of a package version or of a schema release's name, for the checks that compare a
	// schema release with the package version being built: the lock test, which lets only the schema
	// release named after that X.Y.Z change (SchemaLock.Check), and the release build's version guard
	// (SchemaReleaseTests). Both ignore the pre-release label and the build metadata, so the package
	// versions 0.1.0-dev.<stamp>+<commit> and 0.1.0-pre.<stamp>, which a branch build and a pre-release tag
	// build, both stand for 0.1.0.
	internal static class PackageVersions
	{
		// X.Y.Z of a semantic version: the part before any '-' (pre-release label) or '+' (build metadata).
		// A version that is not of the form X.Y.Z, with an optional label and metadata, throws an
		// ArgumentException.
		public static Version Core( string version )
		{
			int end = version.IndexOfAny( new[] { '-', '+' } );
			string core = end < 0 ? version : version[ ..end ];

			// System.Version also accepts X.Y and W.X.Y.Z, which no package or release version takes.
			if( !Version.TryParse( core, out Version? parsed ) || parsed.Build < 0 || parsed.Revision >= 0 )
				throw new ArgumentException( $"'{version}' is not a version of the form X.Y.Z.", nameof( version ) );

			return parsed;
		}

		// The name of the schema release that a build of packageVersion is still preparing: its X.Y.Z, as
		// text ("0.1.0" for the package version 0.1.0-pre.202612190600). A schema release is named after
		// the package version that ships it, and a release branch builds that version until it is tagged.
		public static string ReleaseBeingPrepared( string packageVersion ) => Core( packageVersion ).ToString( 3 );
	}
}
