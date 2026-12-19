namespace Pug.Schedula.Data.Schema
{
	// The SQL of a release's closing marker step, in the provider's dialect: it records the release's
	// name in the store's schedulingSchema table, so a host can compare the release its package needs
	// with the release the database holds, however the database was migrated. Each provider implements
	// this interface once. The names given are release names validated as semantic versions, so they can
	// be written into the SQL as literals.
	//
	// It has two uses. Deploy, Verify and Rollback are a template: SchemaReleaseMarkerFiles calls them
	// once per release, when the release is assigned, to write the release's marker files
	// (Schema/releases/<release>/schema-release.*.sql), and from then on those frozen files, not the
	// template, are the release's SQL; the manifest never calls them. Precondition is called at run time
	// by SchemaManifest.Render, before the steps of the file for database administrators; it is not a step
	// and is not locked, so it may change in any version. The four stay on one interface because they are
	// one provider's SQL over the same table, and a provider has no reason to implement one part without
	// the other.
	//
	// Each statement of the template is guarded by the release the database must hold before it: a later
	// release's deploy changes the row only while it names the previous release, so the verify after it
	// fails on a database at any other release, and the first release's deploy inserts the row, which
	// fails on the table's primary key when the database already records a release.
	public interface ISchemaReleaseMarker
	{
		// Records release as the database's release. previous is the release before it in the manifest,
		// or null for the first release (when the table holds no row yet).
		string Deploy( string release, string? previous );

		// Raises an error unless the database's recorded release is release.
		string Verify( string release );

		// Restores previous as the database's release, or removes the record when previous is null; it
		// changes the record only while it names release.
		string Rollback( string release, string? previous );

		// Raises an error unless the database holds release, or, when release is null, unless the
		// database records no release (it is new). Not part of the template: SchemaManifest.Render runs it
		// before the first step of the file for database administrators, so a file run on a database at
		// the wrong release stops before any step commits. One statement, like a verify on SQLite.
		string Precondition( string? release );
	}
}
