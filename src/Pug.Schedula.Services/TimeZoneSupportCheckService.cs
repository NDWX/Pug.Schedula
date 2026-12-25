using Microsoft.Extensions.Hosting;

namespace Pug.Schedula.Services
{
	// The start-up check of time zone support (issue #73): it fails the host's start when the host cannot
	// resolve IANA time zone names (TimeZoneSupportRules), which every scheduler and coordinator host needs:
	// registration validates a recurrence's IANA time zone, and every completion looks it up again.
	// AddScheduling (in Pug.Schedula.DependencyInjection) registers it, for every host; a host that wires its
	// own hosted services may construct it itself. Worker hosts do not need it: they never look a zone up.
	//
	// The check runs in StartingAsync, not StartAsync: the host calls the StartingAsync of every
	// IHostedLifecycleService before the StartAsync of any hosted service, and abandons its start when one
	// throws. So no hosted service starts on a host that cannot use its schedules, not even one registered
	// before AddScheduling, and an ASP.NET Core host, whose server starts in a hosted service's StartAsync,
	// never serves a request.
	public sealed class TimeZoneSupportCheckService : IHostedLifecycleService
	{
		private readonly string _zone;

		public TimeZoneSupportCheckService() : this( TimeZoneSupportRules.ProbeZone )
		{
		}

		// For the tests only: a zone no host resolves makes the check fail inside a real host.
		internal TimeZoneSupportCheckService( string zone )
		{
			_zone = zone;
		}

		public Task StartingAsync( CancellationToken cancellationToken )
		{
			bool found = TimeZoneInfo.TryFindSystemTimeZoneById( _zone, out TimeZoneInfo? zone );

			string? failure = TimeZoneSupportRules.Failure( _zone, found, zone?.HasIanaId ?? false,
															OperatingSystem.IsWindows() );

			if( failure is not null )
				throw new InvalidOperationException( failure );

			return Task.CompletedTask;
		}

		public Task StartAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StartedAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StoppingAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StopAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StoppedAsync( CancellationToken cancellationToken ) => Task.CompletedTask;
	}
}
