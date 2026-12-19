namespace Pug.Schedula.Services
{
	// The rule of the start-up check of time zone support (TimeZoneSupportCheckService, issue #73): whether
	// the lookup of one IANA time zone shows that this host can resolve IANA names, and if not, what the
	// failure says. A recurrence names its time zone in IANA form (RecurrenceCalculator.Validate, #47), and
	// the zone is looked up again at every completion, so a host that cannot resolve IANA names refuses every
	// registration and fails every completion. It is pure, over the lookup's result and the platform, so the
	// failure path is tested without a host that lacks the support.
	internal static class TimeZoneSupportRules
	{
		// The zone the check looks up: a long-standing IANA name that every time zone database has known for
		// decades. A recently added name (such as Europe/Kyiv, 2022) would also test how current the
		// database is, which is the host's concern rather than a requirement of this framework: an outdated
		// database still resolves the names it knows.
		public const string ProbeZone = "America/New_York";

		// zone: the name looked up. found: TimeZoneInfo.TryFindSystemTimeZoneById returned a zone.
		// hasIanaId: that zone's TimeZoneInfo.HasIanaId (ignored when not found). windows: the host runs on
		// Windows, where .NET translates IANA names to Windows time zones through ICU; on every other
		// platform .NET reads the zone files of the operating system's time zone database.
		// Returns null when the host resolved the zone as an IANA zone, otherwise the message of the failed
		// start: what the lookup found, why the host does not start, and the platform's remedy.
		public static string? Failure( string zone, bool found, bool hasIanaId, bool windows )
		{
			if( found && hasIanaId )
				return null;

			string finding = found
								? $"the time zone '{zone}' resolved, but not as an IANA zone (its HasIanaId is false)"
								: $"the time zone '{zone}' was not found";

			string remedy = windows
								? "On Windows, .NET translates IANA names to Windows time zones through ICU (International " +
								"Components for Unicode), so ICU must be enabled: the InvariantGlobalization, " +
								"System.Globalization.UseNls and System.TimeZoneInfo.Invariant settings must be off. For an " +
								"up-to-date list of zones (the operating system's own ICU, on Windows Server 2019 for example, " +
								"may not know recent names), use app-local ICU: reference the Microsoft.ICU.ICU4C.Runtime " +
								"package and set System.Globalization.AppLocalIcu to its version."
								: "On Linux, install the operating system's tzdata package, whose zone files .NET reads from " +
								"/usr/share/zoneinfo (or from the directory the TZDIR environment variable names), and keep the " +
								"System.TimeZoneInfo.Invariant setting (DOTNET_SYSTEM_TIMEZONE_INVARIANT) off.";

			return "This host cannot resolve IANA time zone names, so it does not start: " + finding + ". " +
					"Schedules name their time zones in IANA form, so such a host would refuse every registration and " +
					"fail every completion. " + remedy;
		}
	}
}
