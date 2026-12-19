using Pug.Schedula.Data.Schema;
using static Pug.Schedula.Tests.SchemaManifestTests;

namespace Pug.Schedula.Tests;

// The freeze of the released schema steps (issue #66): each provider's Schema/schema.lock must list
// exactly the steps its manifest releases, unchanged and in order (SchemaLock.Check). The schema release
// named after the X.Y.Z of the package version being built is still being prepared on its release branch
// and may change: the check then prints its lines to replace in the lock (D36, amended for the 0.1.0
// release). The checks are proved on small manifests and lock texts built here, so no test edits the real
// locks.
public class SchemaLockTests
{
	// The locks are embedded in the test assembly (see the test project), under these names.
	private static string ReadLock( string provider )
	{
		using Stream stream = typeof( SchemaLockTests ).Assembly.GetManifestResourceStream( $"SchemaLocks/{provider}.schema.lock" )
							?? throw new InvalidOperationException( $"The test assembly embeds no lock for {provider}." );
		using StreamReader reader = new( stream );

		return reader.ReadToEnd();
	}

	// The real locks: every released step, from release 0.1.0, the first, on (before it they held only
	// their header). When a release is assigned in the manifest but not yet locked, the failure message
	// gives the lines to append; when the release named after the provider's package version changed, the
	// lines that replace its lines. The package version is the provider assembly's informational version,
	// as the release build's version guard reads it (SchemaReleaseTests).
	[Theory]
	[MemberData( nameof( Providers ), MemberType = typeof( SchemaManifestTests ) )]
	public void TheLockHoldsExactlyTheReleasedSteps( string provider )
	{
		IReadOnlyList<string> problems = SchemaLock.Check( Manifest( provider ), ReadLock( provider ),
															SchemaReleaseTests.PackageVersion( ProviderAssembly( provider ) ) );

		Assert.True( problems.Count == 0,
					$"src/Pug.Schedula.Data.{provider}/Schema/schema.lock disagrees with the manifest:\n- " +
					string.Join( "\n- ", problems ) );
	}

	// --- The lock's format and hash ---

	[Fact]
	public void TheHashIsLowerCaseSha256OfTheTextWithLfLineEndings()
	{
		Assert.Equal( "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", SchemaLock.Hash( string.Empty ) );
		Assert.Equal( "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", SchemaLock.Hash( "abc" ) );
		Assert.Equal( SchemaLock.Hash( "a\nb\n" ), SchemaLock.Hash( "a\r\nb\r\n" ) );
	}

	// Two releases: plan a (steps x, y) in 0.1.0, plan b (step z) in 0.2.0, each closed by its marker.
	private static SchemaManifest TwoReleases( Dictionary<string, string>? resources = null ) =>
		Build( resources ?? Resources( "a/x", "a/y", "b/z" ),
				new[]
				{
					new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ),
					new SchemaRelease( "0.2.0", new[] { Plan( "b", new[] { "a" }, "z" ) } )
				},
				Array.Empty<SchemaPlan>() );

	private const string Header = "# a lock's header\n# its second line\n";

	// A package version later than both releases of TwoReleases, so both are frozen: the checks below,
	// up to the release being prepared, prove the frozen releases' failures.
	private const string Later = "0.3.0";

	private static string LockOf( SchemaManifest manifest, params string[] releases ) =>
		Header + string.Concat( releases.SelectMany( release => SchemaLock.Lines( manifest, release ) )
										.Select( line => line + "\n" ) );

	[Fact]
	public void TheLinesOfAReleaseLockItsStepsAndItsMarkerInOrder()
	{
		SchemaManifest manifest = TwoReleases();
		SchemaStep x = manifest.Steps[ 0 ];

		IReadOnlyList<string> lines = SchemaLock.Lines( manifest, "0.1.0" );

		Assert.Equal( 3, lines.Count );
		Assert.Equal( $"0.1.0 a/x {SchemaLock.Hash( x.Deploy )} {SchemaLock.Hash( x.Verify )} {SchemaLock.Hash( x.Rollback )}", lines[ 0 ] );
		Assert.StartsWith( "0.1.0 a/y ", lines[ 1 ] );
		Assert.StartsWith( "0.1.0 0.1.0/schema-release ", lines[ 2 ] );
		Assert.Throws<ArgumentException>( () => SchemaLock.Lines( manifest, "0.3.0" ) );
	}

	[Fact]
	public void ParseReadsEachLineAndSkipsCommentsAndBlankLines()
	{
		SchemaManifest manifest = TwoReleases();
		string text = LockOf( manifest, "0.1.0" ).Replace( "\n", "\r\n" ) + "\r\n";

		IReadOnlyList<SchemaLockEntry> entries = SchemaLock.Parse( text );
		SchemaStep x = manifest.Steps[ 0 ];

		Assert.Equal( new[] { "a/x", "a/y", "0.1.0/schema-release" }, entries.Select( entry => entry.Identity ) );
		Assert.Equal( new SchemaLockEntry( "0.1.0", "a/x", SchemaLock.Hash( x.Deploy ), SchemaLock.Hash( x.Verify ),
											SchemaLock.Hash( x.Rollback ), 3 ),
					entries[ 0 ] );
	}

	[Theory]
	[InlineData( "0.1.0 a/x 00" )]
	[InlineData( "0.1.0 a/x e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" )]
	[InlineData( "0.1.0 x E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855 " +
				 "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 " +
				 "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" )]
	public void AMalformedLineIsRefusedByItsNumber( string line )
	{
		FormatException exception = Assert.Throws<FormatException>( () => SchemaLock.Parse( Header + line + "\n" ) );

		Assert.StartsWith( "Line 3 of the schema lock", exception.Message );
	}

	// --- The checks, one failure mode at a time ---

	[Fact]
	public void ALockOfEveryReleaseHasNoProblem()
	{
		SchemaManifest manifest = TwoReleases();

		Assert.Empty( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ), Later ) );
	}

	// Unreleased plans are never locked: a lock of every release passes while some plans are unreleased.
	[Fact]
	public void UnreleasedPlansNeedNoLine()
	{
		SchemaManifest manifest = Build( Resources( "a/x", "b/z" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
										new[] { Plan( "b", Array.Empty<string>(), "z" ) } );

		Assert.Empty( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0" ), Later ) );
	}

	// (a) A release assigned in the manifest but not yet locked: the message gives its lines to append.
	[Fact]
	public void AnUnlockedReleaseIsReportedWithTheLinesToAppend()
	{
		SchemaManifest manifest = TwoReleases();

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0" ), Later ) );

		Assert.Equal( "Release '0.2.0' is not in the lock yet. Append these lines to the lock:\n" +
					string.Join( "\n", SchemaLock.Lines( manifest, "0.2.0" ) ),
					problem );
	}

	// (a) One released step missing from a release that is otherwise locked.
	[Fact]
	public void AMissingReleasedStepIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string line = SchemaLock.Lines( manifest, "0.1.0" )[ 1 ];

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ).Replace( line + "\n", "" ), Later ) );

		Assert.Equal( $"The released step 'a/y' of release '0.1.0' is missing from the lock; its line is:\n{line}", problem );
	}

	// (b) A released step whose SQL changed after it was locked.
	[Theory]
	[InlineData( "deploy" )]
	[InlineData( "verify" )]
	[InlineData( "rollback" )]
	public void AChangedReleasedStepIsReported( string kind )
	{
		string locked = LockOf( TwoReleases(), "0.1.0", "0.2.0" );

		Dictionary<string, string> resources = Resources( "a/x", "a/y", "b/z" );
		resources[ $"Schema/plans/a/y.{kind}.sql" ] += "-- edited\n";

		string problem = Assert.Single( SchemaLock.Check( TwoReleases( resources ), locked, Later ) );

		Assert.StartsWith( $"The released step 'a/y' changed: its {kind} SQL no longer has the locked hash (line 4: 0.1.0 a/y).", problem );
	}

	// (c) A locked step the manifest no longer has.
	[Fact]
	public void ALockedStepMissingFromTheManifestIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string gone = SchemaLock.Lines( manifest, "0.1.0" )[ 0 ].Replace( " a/x ", " a/gone " );

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ) + gone + "\n", Later ) );

		Assert.Equal( "The locked step 'a/gone' of release '0.1.0' is missing from the manifest (line 8: 0.1.0 a/gone).", problem );
	}

	// (c) A locked step the manifest moved to another release. A move changes two releases, and at least
	// one of them is frozen, so it is refused even while the other is the release being prepared.
	[Theory]
	[InlineData( Later )]
	[InlineData( "0.2.0" )]
	public void ALockedStepUnderAnotherReleaseIsReported( string packageVersion )
	{
		SchemaManifest manifest = TwoReleases();
		string locked = LockOf( manifest, "0.1.0", "0.2.0" ).Replace( "0.2.0 b/z ", "0.1.0 b/z " );

		string problem = Assert.Single( SchemaLock.Check( manifest, locked, packageVersion ) );

		Assert.Equal( "The locked step 'b/z' is under release '0.1.0' in the lock but under release '0.2.0' in the manifest (line 6: 0.1.0 b/z).",
					problem );
	}

	// (c) A locked step the manifest moved back among the unreleased plans.
	[Fact]
	public void ALockedStepTheManifestNoLongerReleasesIsReported()
	{
		string locked = LockOf( TwoReleases(), "0.1.0" ) + SchemaLock.Lines( TwoReleases(), "0.2.0" )[ 0 ].Replace( "0.2.0 b/z ", "0.1.0 b/z " ) + "\n";

		SchemaManifest manifest = Build( Resources( "a/x", "a/y", "b/z" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ) },
										new[] { Plan( "b", new[] { "a" }, "z" ) } );

		string problem = Assert.Single( SchemaLock.Check( manifest, locked, Later ) );

		Assert.Equal( "The locked step 'b/z' of release '0.1.0' is unreleased in the manifest (line 6: 0.1.0 b/z).", problem );
	}

	// (d) The lock's lines out of the manifest's order.
	[Fact]
	public void ALockInAnotherOrderIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		IReadOnlyList<string> lines = SchemaLock.Lines( manifest, "0.1.0" );
		string swapped = Header + string.Join( "\n", lines[ 1 ], lines[ 0 ], lines[ 2 ] ) + "\n" +
						string.Join( "\n", SchemaLock.Lines( manifest, "0.2.0" ) ) + "\n";

		string problem = Assert.Single( SchemaLock.Check( manifest, swapped, Later ) );

		Assert.Equal( "The lock lists the released steps in another order than the manifest runs them, which is: " +
					"a/x, a/y, 0.1.0/schema-release, b/z, 0.2.0/schema-release.",
					problem );
	}

	// (e) A locked release the manifest does not list: reported once, however many lines it has.
	[Fact]
	public void ALockedReleaseMissingFromTheManifestIsReportedOnce()
	{
		SchemaManifest manifest = TwoReleases();
		string locked = LockOf( manifest, "0.1.0" ) +
						string.Concat( SchemaLock.Lines( manifest, "0.2.0" ).Select( line => line.Replace( "0.2.0 ", "0.9.0 " ) + "\n" ) );

		IReadOnlyList<string> problems = SchemaLock.Check( manifest, locked, Later );

		Assert.Equal( 2, problems.Count );
		Assert.Equal( "The lock holds release '0.9.0', which is not in the manifest (line 6: 0.9.0 b/z).", problems[ 0 ] );
		Assert.StartsWith( "Release '0.2.0' is not in the lock yet.", problems[ 1 ] );
	}

	[Fact]
	public void ADuplicateLineIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string line = SchemaLock.Lines( manifest, "0.2.0" )[ 0 ];

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ) + line + "\n", Later ) );

		Assert.Equal( "The lock lists step 'b/z' more than once (line 8: 0.2.0 b/z).", problem );
	}

	// --- The release being prepared: the one named after the package version's X.Y.Z ---

	// The two releases of TwoReleases, with the given steps in plan b of release 0.2.0.
	private static SchemaManifest WithSecondRelease( params string[] steps ) =>
		Build( Resources( "a/x", "a/y", "b/z", "b/w" ),
				new[]
				{
					new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ),
					new SchemaRelease( "0.2.0", new[] { Plan( "b", new[] { "a" }, steps ) } )
				},
				Array.Empty<SchemaPlan>() );

	// The message's opening and closing for the release 0.2.0 being prepared, around the list of changes.
	private static string PreparingOpening( string shownVersion ) =>
		$"Release '0.2.0' is still being prepared: it is named after the package version being built, {shownVersion}, so its " +
		"steps may change until that version is released. Its lines in the lock no longer match the manifest:\n- ";

	private static string PreparingClosing( SchemaManifest manifest ) =>
		"\nIf the change is intended, replace the lines of release '0.2.0' in the lock with these lines, in this order, after " +
		"the lines of the releases before it:\n" + string.Join( "\n", SchemaLock.Lines( manifest, "0.2.0" ) );

	// An edit of a step of the release being prepared still fails the check, so it is noticed, but the
	// message prints the release's complete lines; once they replace the release's lines, the check passes.
	// A package built at a pre-release or development version of 0.2.0 prepares the release 0.2.0 too.
	[Theory]
	[InlineData( "0.2.0", "0.2.0" )]
	[InlineData( "0.2.0-pre.1", "0.2.0-pre.1" )]
	[InlineData( "0.2.0-dev.202612190600+0123abc", "0.2.0-dev.202612190600" )]
	public void AnEditOfTheReleaseBeingPreparedPrintsItsReplacementLines( string packageVersion, string shownVersion )
	{
		string locked = LockOf( TwoReleases(), "0.1.0", "0.2.0" );

		Dictionary<string, string> resources = Resources( "a/x", "a/y", "b/z" );
		resources[ "Schema/plans/b/z.deploy.sql" ] += "-- edited\n";
		SchemaManifest edited = TwoReleases( resources );

		string problem = Assert.Single( SchemaLock.Check( edited, locked, packageVersion ) );

		Assert.Equal( PreparingOpening( shownVersion ) +
					"The step 'b/z' changed: its deploy SQL no longer has the locked hash (line 6: 0.2.0 b/z)." +
					PreparingClosing( edited ),
					problem );
		Assert.Empty( SchemaLock.Check( edited, LockOf( edited, "0.1.0", "0.2.0" ), packageVersion ) );
	}

	// An added, removed or reordered step of the release being prepared is reported in the same way.
	[Theory]
	[InlineData( new[] { "z" }, new[] { "z", "w" }, "The step 'b/w' is not in the lock." )]
	[InlineData( new[] { "z", "w" }, new[] { "z" }, "The locked step 'b/w' of release '0.2.0' is missing from the manifest (line 7: 0.2.0 b/w)." )]
	[InlineData( new[] { "z", "w" }, new[] { "w", "z" },
				"The lock lists its steps in another order than the manifest runs them, or not after the releases before it." )]
	public void AChangedStepListOfTheReleaseBeingPreparedPrintsItsReplacementLines( string[] lockedSteps, string[] steps, string change )
	{
		string locked = LockOf( WithSecondRelease( lockedSteps ), "0.1.0", "0.2.0" );
		SchemaManifest changed = WithSecondRelease( steps );

		string problem = Assert.Single( SchemaLock.Check( changed, locked, "0.2.0" ) );

		Assert.Equal( PreparingOpening( "0.2.0" ) + change + PreparingClosing( changed ), problem );
		Assert.Empty( SchemaLock.Check( changed, LockOf( changed, "0.1.0", "0.2.0" ), "0.2.0" ) );
	}

	// While the release 0.2.0 is being prepared, the release 0.1.0 before it is frozen.
	[Fact]
	public void AnEditOfAnEarlierReleaseIsRefusedWhileALaterOneIsPrepared()
	{
		string locked = LockOf( TwoReleases(), "0.1.0", "0.2.0" );

		Dictionary<string, string> resources = Resources( "a/x", "a/y", "b/z" );
		resources[ "Schema/plans/a/y.deploy.sql" ] += "-- edited\n";

		string problem = Assert.Single( SchemaLock.Check( TwoReleases( resources ), locked, "0.2.0-pre.1" ) );

		Assert.Equal( "The released step 'a/y' changed: its deploy SQL no longer has the locked hash (line 4: 0.1.0 a/y). " +
					"A released step must never change: write a new step in a new plan instead.",
					problem );
	}

	// A release whose name carries a pre-release label is never the release being prepared: only the
	// release named exactly after the package version's X.Y.Z is.
	[Fact]
	public void AReleaseWithAPreReleaseLabelIsFrozen()
	{
		SchemaManifest Labelled( Dictionary<string, string> resources ) =>
			Build( resources,
					new[]
					{
						new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ),
						new SchemaRelease( "0.2.0-beta.1", new[] { Plan( "b", new[] { "a" }, "z" ) } )
					},
					Array.Empty<SchemaPlan>() );

		string locked = LockOf( Labelled( Resources( "a/x", "a/y", "b/z" ) ), "0.1.0", "0.2.0-beta.1" );

		Dictionary<string, string> resources = Resources( "a/x", "a/y", "b/z" );
		resources[ "Schema/plans/b/z.deploy.sql" ] += "-- edited\n";

		string problem = Assert.Single( SchemaLock.Check( Labelled( resources ), locked, "0.2.0" ) );

		Assert.StartsWith( "The released step 'b/z' changed: its deploy SQL no longer has the locked hash", problem );
	}

	// The release being prepared, assigned but not locked yet, is appended like any other release.
	[Fact]
	public void TheReleaseBeingPreparedIsAppendedUntilItIsLocked()
	{
		SchemaManifest manifest = TwoReleases();

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0" ), "0.2.0" ) );

		Assert.StartsWith( "Release '0.2.0' is not in the lock yet. Append these lines to the lock:\n", problem );
	}

	// The release being prepared, locked but dropped from the manifest: still a failure, which advises
	// removing its lines from the lock.
	[Fact]
	public void TheReleaseBeingPreparedDroppedFromTheManifestIsReportedWithAdvice()
	{
		string locked = LockOf( TwoReleases(), "0.1.0", "0.2.0" );
		SchemaManifest manifest = Build( Resources( "a/x", "a/y" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ) },
										Array.Empty<SchemaPlan>() );

		string problem = Assert.Single( SchemaLock.Check( manifest, locked, "0.2.0-pre.1" ) );

		Assert.Equal( "The lock holds release '0.2.0', which is not in the manifest (line 6: 0.2.0 b/z). Release '0.2.0' is still " +
					"being prepared (it is named after the package version being built, 0.2.0-pre.1): if the manifest dropped it on " +
					"purpose, remove its lines from the lock.",
					problem );
	}
}
