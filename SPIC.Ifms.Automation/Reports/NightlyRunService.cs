using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using SPIC.Ifms.Automation.Alerts;
using SPIC.Core.Interfaces;
using SPIC.Ifms.Automation.Options;
using SPIC.Ifms.Automation.Portal;

namespace SPIC.Ifms.Automation.Reports
{
	public interface INightlyRunService
	{
		Task<RunSummary> RunAsync(
			DateTime reportDate,
			IfmsRunTrigger trigger,
			int attempt,
			IReadOnlyCollection<string>? onlyJobKeys,
			CancellationToken cancellationToken,
			int? existingRunId = null);
	}

	/// <summary>
	/// One end-to-end pass: wait for the portal, sign in, pull every enabled
	/// report, import each one, then tell somebody what happened.
	///
	/// The ordering rule that matters: one report failing never stops the rest.
	/// Six good reports and a clear note about the seventh beats an all-or-nothing
	/// abort that leaves the morning with nothing.
	/// </summary>
	public sealed class NightlyRunService : INightlyRunService
	{
		/// <summary>
		/// How many times one account may sign in again during a single run. Enough
		/// to survive a couple of expiries across a long night, few enough that a
		/// login which is genuinely broken stops rather than looping.
		/// </summary>
		private const int MaxReLoginsPerAccount = 3;

		/// <summary>Longest a single download attempt may run before it is written off.</summary>
		private static readonly TimeSpan MaxAttemptDuration = TimeSpan.FromMinutes(15);

		/// <summary>
		/// The relay app checks in every few minutes; silence longer than this
		/// means it is offline, and a login would only waste OTP SMS.
		/// </summary>
		private static readonly TimeSpan RelayOfflineAfter = TimeSpan.FromMinutes(15);

		private readonly IServiceScopeFactory _scopeFactory;
		private readonly ISiteProbe _siteProbe;
		private readonly IReportImporter _importer;
		private readonly IfmsImportGate _importGate;
		private readonly IAlertDispatcher _alerts;
		private readonly IfmsOptions _ifms;
		private readonly ScheduleOptions _schedule;
		private readonly ReportJobsOptions _jobs;
		private readonly ILogger<NightlyRunService> _logger;

		public NightlyRunService(
			IServiceScopeFactory scopeFactory,
			ISiteProbe siteProbe,
			IReportImporter importer,
			IAlertDispatcher alerts,
			IOptions<IfmsOptions> ifms,
			IOptions<ScheduleOptions> schedule,
			IOptions<ReportJobsOptions> jobs,
			IfmsImportGate importGate,
			ILogger<NightlyRunService> logger)
		{
			_scopeFactory = scopeFactory;
			_siteProbe = siteProbe;
			_importer = importer;
			_alerts = alerts;
			_ifms = ifms.Value;
			_schedule = schedule.Value;
			_jobs = jobs.Value;
			_importGate = importGate;
			_logger = logger;
		}

		public async Task<RunSummary> RunAsync(
			DateTime reportDate,
			IfmsRunTrigger trigger,
			int attempt,
			IReadOnlyCollection<string>? onlyJobKeys,
			CancellationToken cancellationToken,
			int? existingRunId = null)
		{
			// Only one import may run at a time. Without this, the scheduled trigger, the
			// manual trigger worker and an operator running a command by hand could all post
			// the same report date at once, and the report tables that append rather than
			// upsert would end up with duplicated rows.
			await using var lease = await _importGate
				.AcquireAsync($"run for {reportDate:dd-MMM-yyyy}", cancellationToken)
				.ConfigureAwait(false);

			return await RunLockedAsync(
				reportDate,
				trigger,
				attempt,
				onlyJobKeys,
				cancellationToken,
				existingRunId).ConfigureAwait(false);
		}

		private async Task<RunSummary> RunLockedAsync(
			DateTime reportDate,
			IfmsRunTrigger trigger,
			int attempt,
			IReadOnlyCollection<string>? onlyJobKeys,
			CancellationToken cancellationToken,
			int? existingRunId)
		{
			var startedAt = DateTime.Now;

			var jobs = _jobs.Jobs
				.Where(j => j.Enabled)
				.Where(j => onlyJobKeys is null || onlyJobKeys.Contains(j.Key, StringComparer.OrdinalIgnoreCase))
				.OrderBy(j => j.Order)
				.ToList();

			var run = await StartRunAsync(reportDate, trigger, attempt, jobs.Count, existingRunId, cancellationToken);

			_logger.LogInformation(
				"Run {RunId} started for report date {ReportDate:dd-MMM-yyyy} with {Count} report(s).",
				run.Id, reportDate, jobs.Count);

			var reports = new List<ReportSummary>();
			string? fatalError = null;
			var configurationProblem = false;
			var relayOfflineSkip = false;
			var reachable = false;
			var loggedIn = false;
			string? captchaMethod = null;
			var captchaAttempts = 0;
			string? otpMethod = null;

			var accountsSucceeded = 0;
			var accountsTotal = 0;

			try
			{
				reachable = await _siteProbe.WaitUntilUpAsync(cancellationToken);

				if (!reachable)
				{
					fatalError =
						$"The IFMS portal did not respond within {_schedule.SiteProbeMaxWaitMinutes} minutes " +
						$"of the scheduled start.";
				}
				else if (trigger != IfmsRunTrigger.Manual &&
						 await DescribeOfflineRelayAsync(cancellationToken) is { } relayOffline)
				{
					// Signing in now would only send OTP SMS that nobody can forward.
					// The retry run, or tomorrow's, tries again once the phone is back.
					fatalError = relayOffline;
					relayOfflineSkip = true;
				}
				else
				{
					var accounts = await WithAccountStoreAsync(
						store => store.GetActiveAsync(cancellationToken));
					accountsTotal = accounts.Count;

					if (accounts.Count == 0)
					{
						fatalError =
							"No IFMS portal logins are configured. Add them on the IFMS Logins page, " +
							"or with: dotnet run -- set-credentials <key> <username> <password>";

						configurationProblem = true;
					}

					// Each company is a separate login and a separate browser session,
					// signed in one after another. Sequential on purpose: two
					// simultaneous logins would race for the OTP arriving on the same
					// handset, and there would be no way to tell the codes apart.
					foreach (var account in accounts)
					{
						cancellationToken.ThrowIfCancellationRequested();

						var accountJobs = jobs
							.Where(j => string.IsNullOrWhiteSpace(j.AccountKey) ||
										string.Equals(j.AccountKey, account.AccountKey,
													  StringComparison.OrdinalIgnoreCase))
							.ToList();

						if (accountJobs.Count == 0)
						{
							_logger.LogInformation(
								"No enabled reports are assigned to {Company}; skipping that login.",
								account.CompanyName);

							accountsTotal--;
							continue;
						}

						WarnIfPasswordExpiring(account);

						var outcome = await RunAccountAsync(
							account, run.Id, accountJobs, reportDate, cancellationToken);

						reports.AddRange(outcome.Reports);

						if (outcome.LoggedIn)
						{
							loggedIn = true;
							accountsSucceeded++;
						}
						else
						{
							// Name the company. "Login failed" across two accounts is
							// not an actionable message.
							var note = $"{account.CompanyName}: {outcome.FailureReason}";
							fatalError = fatalError is null ? note : fatalError + " | " + note;
						}

						captchaMethod ??= outcome.CaptchaMethod;
						captchaAttempts += outcome.CaptchaAttempts;
						otpMethod ??= outcome.OtpMethod;
					}

					if (accountsTotal == 0)
					{
						// Every account was skipped for having no enabled reports.
						// That is configuration, not the portal; retrying in fifteen
						// minutes cannot change it.
						configurationProblem = true;
						fatalError ??= "No enabled reports are assigned to any account. Enable a job under Ifms:Reports.";
					}
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				fatalError = "The run was cancelled because the service is shutting down.";
				throw;
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "Run {RunId} failed outside of any single report.", run.Id);
				fatalError = ex.Message;
			}
			finally
			{
				PruneArchive();
			}

			var status = DetermineStatus(reports, fatalError, loggedIn);

			var summaryModel = new RunSummary
			{
				RunId = run.Id,
				ReportDate = reportDate,
				StartedAtLocal = startedAt,
				CompletedAtLocal = DateTime.Now,
				Status = status,
				Attempt = attempt,
				SitePortalReachable = reachable,
				LoginSucceeded = loggedIn,
				CaptchaMethod = captchaMethod,
				CaptchaAttempts = captchaAttempts,
				OtpMethod = otpMethod,
				AccountsTotal = accountsTotal,
				AccountsSucceeded = accountsSucceeded,
				ErrorMessage = fatalError,
				IsConfigurationProblem = configurationProblem,
				RelayOffline = relayOfflineSkip,
				Reports = reports
			};

			await CompleteRunAsync(run.Id, summaryModel, cancellationToken);
			await _alerts.DispatchAsync(summaryModel, cancellationToken);
			await MarkAlertSentAsync(run.Id, cancellationToken);

			if (status == IfmsRunStatus.Succeeded)
			{
				_logger.LogInformation(
					"Run {RunId} finished as {Status} in {Minutes:0.0} minutes.",
					run.Id, status, summaryModel.Duration.TotalMinutes);
			}
			else
			{
				// Log the reason here, not only in the alert. The first thing that
				// breaks is often the alert channel itself, and a run that says
				// "Failed" without saying why leaves nothing to act on.
				_logger.LogError(
					"Run {RunId} finished as {Status} in {Minutes:0.0} minutes. {Reason} {Action}",
					run.Id,
					status,
					summaryModel.Duration.TotalMinutes,
					fatalError ?? "No single cause; see the per-report errors above.",
					summaryModel.ActionRequired);
			}

			return summaryModel;
		}

		/// <summary>
		/// Runs a job once, or once per value when it loops.
		///
		/// The Retailer Stock Report is the reason this exists: its State filter is
		/// mandatory and takes one value, so a month of retail stock is not one
		/// download but one per state.
		/// </summary>
		private async Task<List<ReportSummary>> RunJobWithLoopAsync(
			IfmsPortalClient portal,
			int runId,
			IfmsAccountCredentials account,
			ReportJob job,
			DateTime reportDate,
			SessionBudget budget,
			CancellationToken cancellationToken)
		{
			if (job.ForEach.Count == 0)
			{
				return new List<ReportSummary>
				{
					await RunJobAsync(portal, runId, account, job, reportDate, null, cancellationToken)
				};
			}

			// Later dimensions depend on the earlier ones: the portal fills the
			// product list only after a plant is chosen, so products must be read
			// once per plant, with that plant already selected. A first dimension
			// with no values is a configuration failure; an inner one with none
			// is just a branch with nothing in it.
			List<List<(string Name, string Value)>> combinations;
			try
			{
				combinations = await ExpandAsync(
					portal, account, job, reportDate, 0, new List<(string Name, string Value)>(), cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// Reading a dropdown is portal work like any other step, and a
				// slow page here must cost this job alone, not the whole run.
				_logger.LogError(ex, "{Title}: could not read the loop values from the report page.", job.Title);

				return new List<ReportSummary>
				{
					new()
					{
						JobKey = job.Key,
						AccountKey = account.AccountKey,
						CompanyName = account.CompanyName,
						Title = job.Title,
						CategoryId = job.CategoryId,
						Status = IfmsRunStatus.Failed,
						ErrorMessage = $"Could not read the loop values from the report page: {ex.Message}"
					}
				};
			}

			if (combinations.Count == 0)
			{
				_logger.LogError(
					"{Title} loops over {Token} but no values were configured or discovered.",
					job.Title, job.ForEach[0].TokenName);

				return new List<ReportSummary> { NoValuesFailure(account, job, job.ForEach[0].TokenName) };
			}

			var dimensions = job.ForEach
				.Select((l, i) => (Name: l.TokenName, Values: combinations.Select(c => c[i].Value).Distinct().ToList()))
				.ToList();
			var continueOnFailure = job.ForEach.All(l => l.ContinueOnFailure);

			_logger.LogInformation(
				"{Title} for {Company}: {Count} combination(s) across {Dimensions}.",
				job.Title, account.CompanyName, combinations.Count,
				string.Join(" x ", dimensions.Select(d => $"{d.Values.Count} {d.Name}")));

			var summaries = new List<ReportSummary>(combinations.Count);

			foreach (var combination in combinations)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var summary = await RunJobAsync(
					portal, runId, account, job, reportDate, combination, cancellationToken);

				summaries.Add(summary);

				// One lapsed session used to fail every remaining state of a
				// 36-state loop before the between-jobs check noticed. Check here.
				// Only a portal-side failure puts the session in doubt. Probing after
				// an import rejection found the portal's "not authorised" page and
				// spent an OTP SMS on a re-login every time.
				if (summary.Status != IfmsRunStatus.Succeeded &&
					!summary.PortalServedFile &&
					!await RecoverSessionAsync(portal, account, runId, budget, cancellationToken))
				{
					_logger.LogWarning(
						"Stopping {Title}: the session is gone and could not be recovered.", job.Title);
					break;
				}

				if (summary.Status != IfmsRunStatus.Succeeded && !continueOnFailure)
				{
					_logger.LogWarning(
						"Stopping {Title} after a failure, because ContinueOnFailure is off.",
						job.Title);
					break;
				}
			}

			_logger.LogInformation(
				"{Title} for {Company}: {Ok} of {Total} combination(s) imported.",
				job.Title, account.CompanyName,
				summaries.Count(s => s.Status == IfmsRunStatus.Succeeded), summaries.Count);

			return summaries;
		}

		/// <summary>
		/// Every combination of the loop dimensions, discovering each inner
		/// dimension with the outer values already selected on the page.
		/// </summary>
		private async Task<List<List<(string Name, string Value)>>> ExpandAsync(
			IfmsPortalClient portal,
			IfmsAccountCredentials account,
			ReportJob job,
			DateTime reportDate,
			int index,
			List<(string Name, string Value)> prefix,
			CancellationToken cancellationToken)
		{
			if (index >= job.ForEach.Count)
				return new List<List<(string Name, string Value)>> { prefix };

			var loop = job.ForEach[index];

			var tokens = new RunTokens(reportDate, DateTime.Now, account.UserName)
				.WithLiteral("company", account.CompanyName)
				.WithLiteral("accountKey", account.AccountKey);
			foreach (var (name, value) in prefix)
				tokens.WithLiteral(name, value);

			var values = loop.Values.Count > 0
				? loop.Values.ToList()
				: (await portal.DiscoverLoopValuesAsync(job, loop, tokens, cancellationToken)).ToList();

			if (values.Count == 0 && index > 0)
			{
				_logger.LogWarning(
					"{Title}: no {Token} values for {Prefix}; skipping that branch.",
					job.Title, loop.TokenName, string.Join(" / ", prefix.Select(p => p.Value)));
			}

			var result = new List<List<(string Name, string Value)>>();
			foreach (var value in values)
			{
				var next = new List<(string Name, string Value)>(prefix) { (loop.TokenName, value) };
				result.AddRange(await ExpandAsync(portal, account, job, reportDate, index + 1, next, cancellationToken));
			}

			return result;
		}

		private static ReportSummary NoValuesFailure(
			IfmsAccountCredentials account,
			ReportJob job,
			string tokenName) =>
			new()
			{
				JobKey = job.Key,
				AccountKey = account.AccountKey,
				CompanyName = account.CompanyName,
				Title = job.Title,
				CategoryId = job.CategoryId,
				Status = IfmsRunStatus.Failed,
				ErrorMessage =
					$"Nothing to loop over for '{tokenName}'. Set ForEach.Values, or a " +
					$"DiscoverFromSelector matching a dropdown on the report page."
			};

		private async Task<ReportSummary> RunJobAsync(
			IfmsPortalClient portal,
			int runId,
			IfmsAccountCredentials account,
			ReportJob job,
			DateTime runReportDate,
			List<(string Name, string Value)>? loopValues,
			CancellationToken cancellationToken)
		{
			var reportDate = job.ReportDateOffsetDays.HasValue
				? DateTime.Today.AddDays(job.ReportDateOffsetDays.Value)
				: runReportDate;

			var suffix = loopValues is null || loopValues.Count == 0
				? null
				: string.Join(" / ", loopValues.Select(v => v.Value));

			var label = suffix is null ? job.Title : $"{job.Title} — {suffix}";

			var record = await CreateReportRecordAsync(
				runId, account, job, reportDate, suffix, cancellationToken);

			var maxAttempts = Math.Max(1, job.MaxAttempts);
			Exception? lastError = null;
			var portalServedFile = false;

			for (var attempt = 1; attempt <= maxAttempts; attempt++)
			{
				cancellationToken.ThrowIfCancellationRequested();

				try
				{
					_logger.LogInformation(
						"Fetching {Label} for {Company} (attempt {Attempt}/{Max}).",
						label, account.CompanyName, attempt, maxAttempts);

					var tokens = new RunTokens(reportDate, DateTime.Now, account.UserName)
						.WithLiteral("company", account.CompanyName)
						.WithLiteral("accountKey", account.AccountKey);

					if (loopValues is not null)
					{
						foreach (var (name, value) in loopValues)
							tokens.WithLiteral(name, value);
					}
					var folder = ArchiveFolder(reportDate);

					// No single attempt may eat the night. The portal can leave a
					// page half-loaded for an hour; after this long the attempt is
					// written off and the next one, or the next report, gets a go.
					using var attemptLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
					attemptLimit.CancelAfter(MaxAttemptDuration);

					DownloadedReport download;
					try
					{
						download = await portal.DownloadReportAsync(job, tokens, folder, attemptLimit.Token);
					}
					catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
					{
						throw new TimeoutException(
							$"The attempt took longer than {MaxAttemptDuration.TotalMinutes:0} minutes and was abandoned.");
					}

					var needsDate = RequiresReportDate(job.CategoryId);

					// "No Record Found" on the portal: nothing to upload, and not a failure
					// when the job or loop allows an empty combination.
					var import = download.IsEmpty
						? new SPIC.Core.DTOs.ExcelBulkUploadResult { Success = true, TotalRows = 0 }
						: await _importer.ImportAsync(
							job,
							download,
							needsDate ? reportDate : null,
							cancellationToken);

					if (!import.Success)
						throw new ImportRejectedException(import.Message);

					// A combination with no rows is normal — a plant that does not
					// make a given product, a state a company does not trade in.
					var allowEmpty = job.AllowEmpty ||
						(loopValues is not null && job.ForEach.Any(l => l.AllowEmptyPerValue));

					if (import.TotalRows == 0 && !allowEmpty)
					{
						throw new InvalidOperationException(
							"The report downloaded but contained no data rows. If this report is " +
							"legitimately empty some days, set AllowEmpty on the job.");
					}

					var summary = new ReportSummary
					{
						JobKey = job.Key,
						AccountKey = account.AccountKey,
						CompanyName = account.CompanyName,
						Title = label,
						CategoryId = job.CategoryId,
						Status = IfmsRunStatus.Succeeded,
						FileName = download.FileName,
						ArchivedFilePath = download.FilePath,
						DownloadedBytes = download.Bytes,
						TotalRows = import.TotalRows,
						RowsInserted = import.RowsInserted,
						RowsUpdated = import.RowsUpdated,
						RowsSkipped = import.RowsSkipped,
						Warnings = import.Warnings
					};

					await CompleteReportRecordAsync(record.Id, summary, attempt, cancellationToken);
					return summary;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (ImportRejectedException ex)
				{
					// The portal served the file and SpicAPI turned its contents down
					// (a dealer conflict, a missing master). Downloading it again gets
					// the same file and the same answer, and the portal session is
					// not in doubt, so neither a retry nor a re-login can help.
					lastError = ex;
					portalServedFile = true;
					_logger.LogWarning(
						"SpicAPI rejected {Label}; not retrying, as the same file would be rejected again. {Message}",
						label, ex.Message);
					break;
				}
				catch (Exception ex)
				{
					lastError = ex;
					_logger.LogWarning(
						ex, "Attempt {Attempt} at {Label} failed.", attempt, label);

					if (attempt < maxAttempts)
						await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
				}
			}

			var failed = new ReportSummary
			{
				JobKey = job.Key,
				AccountKey = account.AccountKey,
				CompanyName = account.CompanyName,
				Title = label,
				CategoryId = job.CategoryId,
				Status = IfmsRunStatus.Failed,
				ErrorMessage = lastError?.Message ?? "Unknown failure.",
				PortalServedFile = portalServedFile
			};

			await CompleteReportRecordAsync(record.Id, failed, maxAttempts, cancellationToken);
			return failed;
		}

		private static IfmsRunStatus DetermineStatus(
			List<ReportSummary> reports,
			string? fatalError,
			bool loggedIn)
		{
			if (!loggedIn || (fatalError is not null && reports.Count == 0))
				return IfmsRunStatus.Failed;

			var succeeded = reports.Count(r => r.Status == IfmsRunStatus.Succeeded);

			if (succeeded == reports.Count && fatalError is null)
				return IfmsRunStatus.Succeeded;

			return succeeded == 0 ? IfmsRunStatus.Failed : IfmsRunStatus.PartiallySucceeded;
		}

		/// <summary>
		/// Signs in as one company and pulls its reports, in its own browser and its
		/// own session, closed before the next company starts.
		/// </summary>
		private async Task<AccountOutcome> RunAccountAsync(
			IfmsAccountCredentials account,
			int runId,
			List<ReportJob> jobs,
			DateTime reportDate,
			CancellationToken cancellationToken)
		{
			var reports = new List<ReportSummary>();
			var budget = new SessionBudget();

			await using var scope = _scopeFactory.CreateAsyncScope();
			await using var portal = scope.ServiceProvider.GetRequiredService<IfmsPortalClient>();

			var login = await portal.LoginAsync(account, runId, cancellationToken);

			var reason = login.Success ? null : login.FailureReason ?? "Login failed.";

			// The stored expiry is only an estimate (save date + 80 days); the portal
			// decides. So the real login result stays first and the expiry is a note
			// after it: SPIC passed its estimate on 7 Dec while the portal still took
			// the password, and leading with "expired" hid that its OTP never came.
			// The note still matters: before this, an expiry was only ever written to
			// the journal, never to the run, the alert or the IFMS Logins page.
			if (!login.Success && account.PasswordExpired)
			{
				reason =
					$"{reason} Note: the stored password passed its expected expiry on " +
					$"{account.PasswordExpiresAt:dd MMM yyyy}; if the portal asks for a new " +
					"password, change it there and save it on the IFMS Logins page.";
			}

			await WithAccountStoreAsync(async store =>
			{
				await store.RecordLoginAsync(
					account.AccountId, login.Success, reason, cancellationToken);

				return true;
			});

			if (!login.Success)
			{
				return new AccountOutcome(
					false, reason, reports,
					login.CaptchaMethod, login.CaptchaAttempts, login.OtpMethod);
			}

			foreach (var job in jobs)
			{
				cancellationToken.ThrowIfCancellationRequested();

				var summaries = await RunJobWithLoopAsync(
					portal, runId, account, job, reportDate, budget, cancellationToken);

				reports.AddRange(summaries);

				// A failed job is the moment to check the session is still alive;
				// the check is one page load and costs nothing when it passes.
				if (summaries.Any(r => r.Status != IfmsRunStatus.Succeeded && !r.PortalServedFile) &&
					!await RecoverSessionAsync(portal, account, runId, budget, cancellationToken))
				{
					break;
				}
			}

			return new AccountOutcome(
				true, null, reports,
				login.CaptchaMethod, login.CaptchaAttempts, login.OtpMethod);
		}

		/// <summary>
		/// Null when the relay phone has spoken to the server lately; otherwise why
		/// the run should not sign in. Every login sends an OTP SMS, and with the
		/// phone offline (13 Dec: Wi-Fi down 01:42-07:26) the scheduled run and its
		/// two retries sent about thirty codes that could never be forwarded.
		/// </summary>
		private async Task<string?> DescribeOfflineRelayAsync(CancellationToken cancellationToken)
		{
			if (!string.Equals(_ifms.Otp.Strategy, "SmsRelay", StringComparison.OrdinalIgnoreCase))
				return null;

			try
			{
				await using var scope = _scopeFactory.CreateAsyncScope();
				var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

				var lastSeen = await db.IfmsRelayDevices
					.AsNoTracking()
					.Where(d => d.IsActive && d.RevokedAt == null)
					.MaxAsync(d => d.LastSeenAt, cancellationToken);

				if (lastSeen is null)
					return null;

				var age = DateTime.UtcNow - lastSeen.Value;
				if (age <= RelayOfflineAfter)
					return null;

				_logger.LogWarning(
					"The relay phone last spoke to the server {Minutes:N0} minutes ago; not signing in, " +
					"so no OTP SMS is sent that it cannot forward.", age.TotalMinutes);

				return $"Not signed in: the OTP relay phone has been offline for {age.TotalMinutes:N0} minutes " +
					   $"(last seen {lastSeen.Value.AddHours(5.5):dd MMM HH:mm} IST), so no OTP was requested. " +
					   "Check the phone's internet and the relay app, then press Run now.";
			}
			catch (Exception ex)
			{
				// Not knowing is no reason to skip the night's download.
				_logger.LogDebug("Could not read the relay phone's last-seen time: {Message}", ex.Message);
				return null;
			}
		}

		/// <summary>Re-logins are precious: each one costs a CAPTCHA and an OTP.</summary>
		private sealed class SessionBudget
		{
			public int ReLogins;
		}

		/// <summary>
		/// True when the portal session is alive, or was brought back with a fresh
		/// login. False means stop this account: the session lapsed and the
		/// re-login budget is spent, or the fresh login itself failed.
		/// </summary>
		private async Task<bool> RecoverSessionAsync(
			IfmsPortalClient portal,
			IfmsAccountCredentials account,
			int runId,
			SessionBudget budget,
			CancellationToken cancellationToken)
		{
			if (await portal.ProbeSessionAsync(cancellationToken))
				return true;

			if (budget.ReLogins >= MaxReLoginsPerAccount)
			{
				_logger.LogError(
					"The {Company} session has lapsed again and this run's {Max} re-logins are used up; " +
					"abandoning its remaining reports.",
					account.CompanyName, MaxReLoginsPerAccount);
				return false;
			}

			budget.ReLogins++;

			_logger.LogWarning(
				"The {Company} session has lapsed part-way through the run; signing in again " +
				"(attempt {Attempt} of {Max}).",
				account.CompanyName, budget.ReLogins, MaxReLoginsPerAccount);

			var again = await portal.LoginAsync(account, runId, cancellationToken);

			if (!again.Success)
			{
				_logger.LogError(
					"Could not sign back in as {Company}; abandoning its remaining reports. {Reason}",
					account.CompanyName, again.FailureReason);
				return false;
			}

			_logger.LogInformation("Signed back in as {Company}; carrying on.", account.CompanyName);
			return true;
		}

		/// <summary>
		/// The account store is scoped because it holds a DbContext, while this
		/// service is a singleton driving a long-running job. Every use gets its
		/// own scope rather than capturing one for the life of the run.
		/// </summary>
		private async Task<T> WithAccountStoreAsync<T>(Func<IIfmsAccountStore, Task<T>> work)
		{
			await using var scope = _scopeFactory.CreateAsyncScope();
			var store = scope.ServiceProvider.GetRequiredService<IIfmsAccountStore>();

			return await work(store);
		}

		private sealed record AccountOutcome(
			bool LoggedIn,
			string? FailureReason,
			List<ReportSummary> Reports,
			string? CaptchaMethod,
			int CaptchaAttempts,
			string? OtpMethod);

		/// <summary>
		/// The portal expires passwords every 80 days. Nobody should discover that
		/// from a failed 4am run, so warn while there is still time to act.
		/// </summary>
		private void WarnIfPasswordExpiring(IfmsAccountCredentials account)
		{
			if (account.PasswordExpired)
			{
				_logger.LogError(
					"The portal password for {Company} expired on {Date:dd MMM yyyy}. " +
					"Change it on the portal, then update it on the IFMS Logins page.",
					account.CompanyName, account.PasswordExpiresAt);
			}
			else if (account.DaysUntilPasswordExpires <= 10)
			{
				_logger.LogWarning(
					"The portal password for {Company} expires in {Days} days ({Date:dd MMM yyyy}).",
					account.CompanyName, account.DaysUntilPasswordExpires, account.PasswordExpiresAt);
			}
		}

		/// <summary>Matches ExcelBulkUploadController.RequiresReportDate.</summary>
		internal static bool RequiresReportDate(string categoryId) =>
			categoryId is "One" or "Three" or "Six" or "Seven";

		private string ArchiveFolder(DateTime reportDate)
		{
			var root = _ifms.DownloadRoot;
			if (!Path.IsPathRooted(root))
				root = Path.Combine(AppContext.BaseDirectory, root);

			var folder = Path.Combine(root, reportDate.ToString("yyyy-MM-dd"));
			Directory.CreateDirectory(folder);
			return folder;
		}

		/// <summary>
		/// Keeps the archive from growing without bound. The originals are worth
		/// holding for a while: when a number looks wrong months later, the file
		/// the portal actually served settles the argument.
		/// </summary>
		private void PruneArchive()
		{
			if (_ifms.ArchiveRetentionDays <= 0)
				return;

			try
			{
				var root = _ifms.DownloadRoot;
				if (!Path.IsPathRooted(root))
					root = Path.Combine(AppContext.BaseDirectory, root);

				if (!Directory.Exists(root))
					return;

				var cutoff = DateTime.Today.AddDays(-_ifms.ArchiveRetentionDays);

				foreach (var folder in Directory.GetDirectories(root))
				{
					var name = Path.GetFileName(folder);
					if (DateTime.TryParse(name, out var folderDate) && folderDate < cutoff)
						Directory.Delete(folder, recursive: true);
				}
			}
			catch (Exception ex)
			{
				_logger.LogDebug("Archive pruning skipped: {Message}", ex.Message);
			}
		}

		// ------------------------------------------------------------ persistence

		/// <summary>
		/// Claims the row for this run. A manual trigger from the dashboard has
		/// already queued one as Pending, so we adopt it rather than creating a
		/// second row that would leave the queued one hanging.
		/// </summary>
		private async Task<IfmsAutomationRun> StartRunAsync(
			DateTime reportDate,
			IfmsRunTrigger trigger,
			int attempt,
			int reportCount,
			int? existingRunId,
			CancellationToken cancellationToken)
		{
			await using var scope = _scopeFactory.CreateAsyncScope();
			var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

			if (existingRunId is int id)
			{
				var queued = await db.IfmsAutomationRuns
					.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

				if (queued is not null)
				{
					queued.Status = IfmsRunStatus.Running;
					queued.StartedAt = DateTime.UtcNow;
					queued.Attempt = attempt;
					queued.ReportsTotal = reportCount;
					queued.UpdatedAt = DateTime.UtcNow;

					await db.SaveChangesAsync(cancellationToken);
					return queued;
				}
			}

			var run = new IfmsAutomationRun
			{
				ReportDate = reportDate.Date,
				StartedAt = DateTime.UtcNow,
				Status = IfmsRunStatus.Running,
				Trigger = trigger,
				Attempt = attempt,
				ReportsTotal = reportCount,
				CreatedAt = DateTime.UtcNow,
				UpdatedAt = DateTime.UtcNow
			};

			db.IfmsAutomationRuns.Add(run);
			await db.SaveChangesAsync(cancellationToken);
			return run;
		}

		private async Task<IfmsAutomationReportRun> CreateReportRecordAsync(
			int runId,
			IfmsAccountCredentials account,
			ReportJob job,
			DateTime reportDate,
			string? loopValue,
			CancellationToken cancellationToken)
		{
			await using var scope = _scopeFactory.CreateAsyncScope();
			var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

			var record = new IfmsAutomationReportRun
			{
				RunId = runId,
				JobKey = job.Key,
				AccountKey = account.AccountKey,
				CategoryId = job.CategoryId,
				ReportTitle = loopValue is null
					? account.CompanyName + " - " + job.Title
					: account.CompanyName + " - " + job.Title + " - " + loopValue,
				ReportDate = reportDate.Date,
				Status = IfmsRunStatus.Running,
				StartedAt = DateTime.UtcNow,
				CreatedAt = DateTime.UtcNow,
				UpdatedAt = DateTime.UtcNow,
				AppliedFilters = SerialiseFilters(job)
			};

			db.IfmsAutomationReportRuns.Add(record);
			await db.SaveChangesAsync(cancellationToken);
			return record;
		}

		private static string? SerialiseFilters(ReportJob job)
		{
			var filters = job.Steps
				.Where(s => s.Action is "fill" or "select" or "selectText")
				.Where(s => !string.IsNullOrWhiteSpace(s.Value))
				.ToDictionary(
					s => s.Description ?? s.Selector ?? s.Action,
					s => s.Value!,
					StringComparer.OrdinalIgnoreCase);

			return filters.Count == 0 ? null : JsonSerializer.Serialize(filters);
		}

		private async Task CompleteReportRecordAsync(
			int recordId,
			ReportSummary summary,
			int attempt,
			CancellationToken cancellationToken)
		{
			await using var scope = _scopeFactory.CreateAsyncScope();
			var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

			var record = await db.IfmsAutomationReportRuns
				.FirstOrDefaultAsync(r => r.Id == recordId, cancellationToken);

			if (record is null)
				return;

			record.Status = summary.Status;
			record.Attempt = attempt;
			record.CompletedAt = DateTime.UtcNow;
			record.DownloadedFileName = summary.FileName;
			record.ArchivedFilePath = summary.ArchivedFilePath;
			record.DownloadedBytes = summary.DownloadedBytes;
			record.TotalRows = summary.TotalRows;
			record.RowsInserted = summary.RowsInserted;
			record.RowsUpdated = summary.RowsUpdated;
			record.RowsSkipped = summary.RowsSkipped;
			record.Warnings = summary.Warnings.Count == 0
				? null
				: string.Join(Environment.NewLine, summary.Warnings);
			record.ErrorMessage = Truncate(summary.ErrorMessage, 4000);
			record.UpdatedAt = DateTime.UtcNow;

			await db.SaveChangesAsync(cancellationToken);
		}

		private async Task CompleteRunAsync(
			int runId,
			RunSummary summary,
			CancellationToken cancellationToken)
		{
			await using var scope = _scopeFactory.CreateAsyncScope();
			var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

			var run = await db.IfmsAutomationRuns
				.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);

			if (run is null)
				return;

			run.Status = summary.Status;
			run.CompletedAt = DateTime.UtcNow;
			run.SitePortalReachable = summary.SitePortalReachable;
			run.LoginSucceeded = summary.LoginSucceeded;
			run.CaptchaMethod = summary.CaptchaMethod;
			run.CaptchaAttempts = summary.CaptchaAttempts;
			run.OtpMethod = summary.OtpMethod;
			run.AccountsTotal = summary.AccountsTotal;
			run.AccountsSucceeded = summary.AccountsSucceeded;
			run.ReportsTotal = summary.Reports.Count;
			run.ReportsSucceeded = summary.ReportsSucceeded;
			run.ReportsFailed = summary.ReportsFailed;
			run.RowsInserted = summary.RowsInserted;
			run.RowsUpdated = summary.RowsUpdated;
			run.RowsSkipped = summary.RowsSkipped;
			run.ErrorMessage = Truncate(summary.ErrorMessage, 4000);
			run.UpdatedAt = DateTime.UtcNow;

			await db.SaveChangesAsync(cancellationToken);
		}

		private async Task MarkAlertSentAsync(int runId, CancellationToken cancellationToken)
		{
			await using var scope = _scopeFactory.CreateAsyncScope();
			var db = scope.ServiceProvider.GetRequiredService<IfmsDbContext>();

			var run = await db.IfmsAutomationRuns
				.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);

			if (run is null)
				return;

			run.AlertSent = true;
			await db.SaveChangesAsync(cancellationToken);
		}

		private static string? Truncate(string? value, int max) =>
			value is null || value.Length <= max ? value : value[..max];
	}

	/// <summary>SpicAPI received the downloaded file and refused its contents.</summary>
	internal sealed class ImportRejectedException : InvalidOperationException
	{
		public ImportRejectedException(string? message)
			: base(string.IsNullOrWhiteSpace(message) ? "SpicAPI rejected the file." : message)
		{
		}
	}
}
