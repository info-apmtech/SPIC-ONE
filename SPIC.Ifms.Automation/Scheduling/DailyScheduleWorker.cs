using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using SPIC.Ifms.Automation.Options;
using SPIC.Ifms.Automation.Reports;

namespace SPIC.Ifms.Automation.Scheduling
{
	/// <summary>
	/// Fires the nightly run at the configured local time and nowhere else.
	///
	/// Written against a real time zone rather than the machine's clock, because
	/// the portal opens at 04:00 India time whatever the server thinks the time
	/// is — a VPS defaulting to UTC would otherwise run five and a half hours out.
	/// </summary>
	public sealed class DailyScheduleWorker : BackgroundService
	{
		private readonly INightlyRunService _runner;
		private readonly IServiceScopeFactory _scopeFactory;
		private readonly ScheduleOptions _options;
		private readonly ILogger<DailyScheduleWorker> _logger;
		private readonly TimeZoneInfo _timeZone;
		private readonly TimeSpan _runAt;

		public DailyScheduleWorker(
			INightlyRunService runner,
			IServiceScopeFactory scopeFactory,
			IOptions<ScheduleOptions> options,
			ILogger<DailyScheduleWorker> logger)
		{
			_runner = runner;
			_scopeFactory = scopeFactory;
			_options = options.Value;
			_logger = logger;
			_timeZone = ResolveTimeZone(_options.TimeZone, logger);
			_runAt = ParseRunAt(_options.RunAt, logger);
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			if (!_options.Enabled)
			{
				_logger.LogWarning("The schedule is disabled; no automatic runs will happen.");
				return;
			}

			_logger.LogInformation(
				"IFMS automation is armed for {RunAt:hh\\:mm} {TimeZone} each day.",
				_runAt, _timeZone.Id);

			if (_options.RunOnStartup)
			{
				_logger.LogInformation("RunOnStartup is set; running once now.");
				await RunWithRetriesAsync(IfmsRunTrigger.Manual, stoppingToken);
			}
			else if (_options.CatchUpMissedRuns && await ShouldCatchUpAsync(stoppingToken))
			{
				_logger.LogWarning(
					"Today's scheduled run was missed and is still inside the {Hours}h catch-up window; running now.",
					_options.CatchUpWindowHours);

				await RunScheduledAsync(IfmsRunTrigger.Schedule, stoppingToken);
			}

			while (!stoppingToken.IsCancellationRequested)
			{
				var delay = TimeUntilNextRun();

				_logger.LogInformation(
					"Next IFMS run in {Hours}h {Minutes}m (at {At:dd-MMM HH:mm} {Zone}).",
					(int)delay.TotalHours, delay.Minutes,
					NowInZone().Add(delay), _timeZone.Id);

				try
				{
					await Task.Delay(delay, stoppingToken);
				}
				catch (OperationCanceledException)
				{
					return;
				}

				await RunScheduledAsync(IfmsRunTrigger.Schedule, stoppingToken);
			}
		}

		/// <summary>
		/// The scheduled run, plus the wait for the relay phone: when the run did not
		/// sign in because the phone was offline, watch for the phone and run again
		/// as soon as it checks in, until Schedule:RelayWaitUntil.
		/// </summary>
		private async Task RunScheduledAsync(IfmsRunTrigger trigger, CancellationToken stoppingToken)
		{
			var outcome = await RunWithRetriesAsync(trigger, stoppingToken);

			while (outcome == RunOutcome.RelayOffline && !stoppingToken.IsCancellationRequested)
			{
				if (!await WaitForRelayAsync(stoppingToken))
					return;

				outcome = await RunWithRetriesAsync(IfmsRunTrigger.Retry, stoppingToken);
			}
		}

		private enum RunOutcome
		{
			Finished,
			RelayOffline
		}

		/// <summary>
		/// Waits until the relay phone checks in again. False when the day's run no
		/// longer needs doing (someone ran it by hand), the cut-off has passed, or the
		/// service is stopping.
		/// </summary>
		private async Task<bool> WaitForRelayAsync(CancellationToken stoppingToken)
		{
			var reportDate = NowInZone().Date.AddDays(_options.ReportDateOffsetDays).Date;
			var cutOff = NowInZone().Date.Add(ParseRunAt(_options.RelayWaitUntil, _logger, new TimeSpan(21, 0, 0)));
			var poll = TimeSpan.FromMinutes(Math.Max(1, _options.RelayWaitPollMinutes));

			_logger.LogWarning(
				"The relay phone is offline, so the run did not sign in. Waiting for the phone to check in " +
				"again; the run starts by itself as soon as it does (until {CutOff:HH:mm} {Zone}).",
				cutOff, _timeZone.Id);

			while (!stoppingToken.IsCancellationRequested)
			{
				try
				{
					await Task.Delay(poll, stoppingToken);
				}
				catch (OperationCanceledException)
				{
					return false;
				}

				if (NowInZone() >= cutOff)
				{
					_logger.LogError(
						"The relay phone did not check in before {CutOff:HH:mm}; no run today unless someone presses Run now.",
						cutOff);
					return false;
				}

				try
				{
					await using var scope = _scopeFactory.CreateAsyncScope();
					var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

					var runs = await db.IfmsAutomationRuns
						.AsNoTracking()
						.Where(r => r.ReportDate == reportDate)
						.Select(r => r.Status)
						.ToListAsync(stoppingToken);

					if (runs.Any(s => s is IfmsRunStatus.Succeeded or IfmsRunStatus.PartiallySucceeded))
					{
						_logger.LogInformation(
							"The run for {ReportDate:dd-MMM-yyyy} was done another way (Run now); no longer waiting for the phone.",
							reportDate);
						return false;
					}

					// A Run now in progress: let it finish, then look again.
					if (runs.Any(s => s is IfmsRunStatus.Pending or IfmsRunStatus.Running))
						continue;

					var devices = scope.ServiceProvider.GetRequiredService<IIfmsRelayDeviceStore>();
					var lastSeen = await devices.LastSeenAcrossActiveAsync(stoppingToken);

					if (lastSeen.HasValue && DateTime.UtcNow - lastSeen.Value < RelayFreshWithin)
					{
						_logger.LogInformation("The relay phone is checking in again; starting the run now.");
						return true;
					}
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					return false;
				}
				catch (Exception ex)
				{
					// A database blip is no reason to give up the day; look again next poll.
					_logger.LogWarning("Could not check the relay phone while waiting for it: {Message}", ex.Message);
				}
			}

			return false;
		}

		/// <summary>The phone polls every minute; a check-in this recent means it is back.</summary>
		private static readonly TimeSpan RelayFreshWithin = TimeSpan.FromMinutes(5);

		/// <summary>
		/// Retries the whole run — new browser, new login — when a night fails.
		/// Deliberately whole-run: nearly every transient failure at this hour is
		/// the portal being half-awake, and a fresh session is the cure.
		/// </summary>
		private async Task<RunOutcome> RunWithRetriesAsync(IfmsRunTrigger trigger, CancellationToken stoppingToken)
		{
			var reportDate = NowInZone().Date.AddDays(_options.ReportDateOffsetDays);
			var maxAttempts = Math.Max(1, _options.MaxAttempts);

			for (var attempt = 1; attempt <= maxAttempts; attempt++)
			{
				if (stoppingToken.IsCancellationRequested)
					return RunOutcome.Finished;

				try
				{
					var summary = await _runner.RunAsync(
						reportDate,
						attempt == 1 ? trigger : IfmsRunTrigger.Retry,
						attempt,
						onlyJobKeys: null,
						stoppingToken);

					if (summary.Status == IfmsRunStatus.Succeeded)
						return RunOutcome.Finished;

					// Retrying on the fifteen-minute clock only produces more skipped
					// runs; RunScheduledAsync waits for the phone instead.
					if (summary.RelayOffline)
						return RunOutcome.RelayOffline;

					// Nothing about a missing login gets better by waiting fifteen
					// minutes and trying again; it just produces three identical
					// alerts and delays the operator noticing the real message.
					if (summary.IsConfigurationProblem)
					{
						_logger.LogError(
							"Run {RunId} failed because the automation is not fully configured. " +
							"Not retrying — fix the configuration and use Run now, or wait for " +
							"tomorrow's schedule.",
							summary.RunId);
						return RunOutcome.Finished;
					}

					// A partial success has already imported what it could and has
					// already alerted. Retrying the whole thing would re-download
					// the reports that worked, so stop here and let the operator
					// pick up the named stragglers.
					if (summary.Status == IfmsRunStatus.PartiallySucceeded)
					{
						_logger.LogWarning(
							"Run {RunId} was partial; not retrying automatically so the successful " +
							"imports are not repeated.", summary.RunId);
						return RunOutcome.Finished;
					}
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					return RunOutcome.Finished;
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "Attempt {Attempt} of the nightly run threw.", attempt);
				}

				if (attempt < maxAttempts)
				{
					var wait = TimeSpan.FromMinutes(Math.Max(1, _options.RetryDelayMinutes));
					_logger.LogInformation("Retrying the whole run in {Minutes} minutes.", wait.TotalMinutes);

					try
					{
						await Task.Delay(wait, stoppingToken);
					}
					catch (OperationCanceledException)
					{
						return RunOutcome.Finished;
					}
				}
			}

			_logger.LogError("The nightly run failed all {Attempts} attempts.", maxAttempts);
			return RunOutcome.Finished;
		}

		/// <summary>
		/// True when today's slot has passed, we are still within the catch-up
		/// window, and no successful run exists for today's report date.
		/// </summary>
		private async Task<bool> ShouldCatchUpAsync(CancellationToken cancellationToken)
		{
			var now = NowInZone();
			var slot = now.Date.Add(_runAt);

			if (now < slot)
				return false;

			if (now - slot > TimeSpan.FromHours(Math.Max(1, _options.CatchUpWindowHours)))
				return false;

			var reportDate = now.Date.AddDays(_options.ReportDateOffsetDays);

			await using var scope = _scopeFactory.CreateAsyncScope();
			var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

			var alreadyDone = await db.IfmsAutomationRuns
				.AnyAsync(
					r => r.ReportDate == reportDate.Date &&
						 (r.Status == IfmsRunStatus.Succeeded || r.Status == IfmsRunStatus.PartiallySucceeded),
					cancellationToken);

			return !alreadyDone;
		}

		private TimeSpan TimeUntilNextRun()
		{
			var now = NowInZone();
			var next = now.Date.Add(_runAt);

			if (next <= now)
				next = next.AddDays(1);

			var delay = next - now;

			// Never return zero or negative: a mis-set clock would spin the loop.
			return delay < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delay;
		}

		private DateTime NowInZone() =>
			TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone);

		/// <summary>
		/// Accepts either the Windows id or the IANA id, so one appsettings.json
		/// works on a Windows desktop and a Linux VPS without editing.
		/// </summary>
		private static TimeZoneInfo ResolveTimeZone(string id, ILogger logger)
		{
			var candidates = new[]
			{
				id,
				id == "Asia/Kolkata" ? "India Standard Time" : "Asia/Kolkata"
			};

			foreach (var candidate in candidates.Distinct())
			{
				try
				{
					return TimeZoneInfo.FindSystemTimeZoneById(candidate);
				}
				catch (TimeZoneNotFoundException)
				{
					// Try the next spelling.
				}
				catch (InvalidTimeZoneException)
				{
					// Try the next spelling.
				}
			}

			logger.LogError(
				"Time zone '{Id}' was not found on this machine; falling back to the local zone. " +
				"On Linux install tzdata, on Windows use 'India Standard Time'.", id);

			return TimeZoneInfo.Local;
		}

		private static TimeSpan ParseRunAt(string value, ILogger logger) =>
			ParseRunAt(value, logger, new TimeSpan(4, 5, 0));

		private static TimeSpan ParseRunAt(string value, ILogger logger, TimeSpan fallback)
		{
			if (TimeSpan.TryParseExact(value, "hh\\:mm", CultureInfo.InvariantCulture, out var parsed))
				return parsed;

			if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out parsed))
				return parsed;

			logger.LogError("Schedule time '{Value}' is not a HH:mm time; defaulting to {Fallback:hh\\:mm}.", value, fallback);
			return fallback;
		}
	}
}
