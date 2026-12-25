using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pug.Application.Data;
using Pug.Schedula.Data.Abstractions;
using Pug.Schedula.DependencyInjection;
using Pug.Schedula.Services;
using Pug.Schedula.Tests.Infrastructure;
using DapperData = Pug.Schedula.Data.SQLite.DapperData;

namespace Pug.Schedula.Tests;

// The start-up check of time zone support (issue #73): its rule, TimeZoneSupportRules.Failure, over every
// result of the lookup and both platforms' remedies, and the check in a real host, where it runs before any
// hosted service starts. A host that lacks the support is not needed: the rule is pure, and the host's
// failing start looks up a zone that no host resolves.
public class TimeZoneSupportTests
{
	private const string Zone = TimeZoneSupportRules.ProbeZone;

	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void AZoneResolvedAsAnIanaZoneIsNoFailure( bool windows ) =>
		Assert.Null( TimeZoneSupportRules.Failure( Zone, found: true, hasIanaId: true, windows ) );

	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void AZoneNotFoundFailsTheStartNamingTheZone( bool windows )
	{
		string? failure = TimeZoneSupportRules.Failure( Zone, found: false, hasIanaId: false, windows );

		Assert.NotNull( failure );
		Assert.StartsWith( "This host cannot resolve IANA time zone names, so it does not start: the time zone " +
							$"'{Zone}' was not found. ", failure );
	}

	// A lookup that answers no zone also answers no HasIanaId: the flag is ignored.
	[Fact]
	public void AZoneNotFoundFailsWhateverTheIanaFlagSays() =>
		Assert.NotNull( TimeZoneSupportRules.Failure( Zone, found: false, hasIanaId: true, windows: false ) );

	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void AZoneFoundButNotAsAnIanaZoneFailsTheStart( bool windows )
	{
		string? failure = TimeZoneSupportRules.Failure( Zone, found: true, hasIanaId: false, windows );

		Assert.NotNull( failure );
		Assert.StartsWith( "This host cannot resolve IANA time zone names, so it does not start: the time zone " +
							$"'{Zone}' resolved, but not as an IANA zone (its HasIanaId is false). ", failure );
	}

	[Fact]
	public void TheLinuxRemedyIsTheTzdataPackage()
	{
		string failure = TimeZoneSupportRules.Failure( Zone, found: false, hasIanaId: false, windows: false )!;

		Assert.EndsWith( "On Linux, install the operating system's tzdata package, whose zone files .NET reads from " +
						"/usr/share/zoneinfo (or from the directory the TZDIR environment variable names), and keep the " +
						"System.TimeZoneInfo.Invariant setting (DOTNET_SYSTEM_TIMEZONE_INVARIANT) off.", failure );
		Assert.DoesNotContain( "ICU", failure );
	}

	[Fact]
	public void TheWindowsRemedyIsIcuAndAppLocalIcuForARecentZoneList()
	{
		string failure = TimeZoneSupportRules.Failure( Zone, found: false, hasIanaId: false, windows: true )!;

		Assert.Contains( "On Windows, .NET translates IANA names to Windows time zones through ICU", failure );
		Assert.Contains( "the InvariantGlobalization, System.Globalization.UseNls and System.TimeZoneInfo.Invariant " +
						"settings must be off", failure );
		Assert.EndsWith( "use app-local ICU: reference the Microsoft.ICU.ICU4C.Runtime package and set " +
						"System.Globalization.AppLocalIcu to its version.", failure );
		Assert.DoesNotContain( "tzdata", failure );
	}

	// A hosted service that records whether the host started it.
	private sealed class StartRecorder : IHostedService
	{
		public bool Started { get; private set; }

		public Task StartAsync( CancellationToken cancellationToken )
		{
			Started = true;

			return Task.CompletedTask;
		}

		public Task StopAsync( CancellationToken cancellationToken ) => Task.CompletedTask;
	}

	// A scheduler host as a host builds one, with another hosted service (earlier) registered before
	// AddScheduling, as a host may register its worker groups or retention first. The store is never
	// opened: nothing in the host reads it while it starts and stops.
	private static IHost SchedulerHost( StartRecorder earlier, Action<IServiceCollection>? configure = null ) =>
		new HostBuilder()
			.ConfigureServices( services =>
			{
				services.AddSingleton<IHostedService>( earlier );
				services.AddSingleton<IApplicationData<IDataSession>>(
						new DapperData( "Data Source=:memory:", SqliteFactory.Instance ) );
				services.AddSingleton( SecurityManagerFactory.CreateAlwaysAuthorized() );
				services.AddScheduling( new SequentialIdGenerator( "schedule" ) );
				configure?.Invoke( services );
			} )
			.Build();

	// This test host resolves IANA names (the rule's own tests cover the hosts that do not), so the check
	// passes and every hosted service starts.
	[Fact]
	public async Task AHostThatResolvesIanaNamesStarts()
	{
		StartRecorder earlier = new();

		using IHost host = SchedulerHost( earlier );

		await host.StartAsync();
		await host.StopAsync();

		Assert.True( earlier.Started );
	}

	// The check, made to fail by a zone no host resolves (the internal constructor), fails the start in
	// StartingAsync: the hosted service registered before it never starts, and the start's exception is the
	// rule's message. The check AddScheduling registers passes on this host, so only this one fails.
	[Fact]
	public async Task AFailingCheckStopsTheStartBeforeAnyHostedServiceStarts()
	{
		const string unknownZone = "Pug/No_Such_Zone";
		StartRecorder earlier = new();

		using IHost host = SchedulerHost(
				earlier,
				services => services.AddSingleton<IHostedService>( new TimeZoneSupportCheckService( unknownZone ) ) );

		InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>( () => host.StartAsync() );

		Assert.Equal( TimeZoneSupportRules.Failure( unknownZone, found: false, hasIanaId: false, OperatingSystem.IsWindows() ),
					exception.Message );
		Assert.False( earlier.Started );
	}
}
