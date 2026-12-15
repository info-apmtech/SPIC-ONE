using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Ifms.Automation.Options;

namespace SPIC.Ifms.Automation.Alerts
{
	/// <summary>
	/// Talks to SpicAPI, which is the thing the Android app already trusts.
	/// Handles both the nightly summary and the urgent "a CAPTCHA is waiting"
	/// prompt that the operator fallback raises.
	/// </summary>
	public sealed class PushAlertSink : IAlertSink, IChallengeNotifier
	{
		public string Name => "Push";

		private readonly IHttpClientFactory _httpClientFactory;
		private readonly PushAlertOptions _options;
		private readonly ILogger<PushAlertSink> _logger;
		private readonly IConfiguration _configuration;
		private readonly TimeProvider _time;

		public PushAlertSink(
			IHttpClientFactory httpClientFactory,
			IOptions<AlertOptions> options,
			IConfiguration configuration,
			ILogger<PushAlertSink> logger,
			TimeProvider? timeProvider = null)
		{
			_configuration = configuration;
			_time = timeProvider ?? TimeProvider.System;
			_httpClientFactory = httpClientFactory;
			_options = options.Value.Push;
			_logger = logger;
		}

		public bool Enabled =>
			_options.Enabled && !string.IsNullOrWhiteSpace(_options.ApiBaseUrl);

		public Task SendRunSummaryAsync(RunSummary summary, CancellationToken cancellationToken)
		{
			// Title and body are built once and feed both requests, so the old endpoint
			// and the notification door can never say different things.
			var title = summary.Status == IfmsRunStatus.Succeeded
				? "IFMS import complete"
				: "IFMS import needs attention";
			var body = summary.Headline;

			return PostAsync(new
			{
				Kind = "RunSummary",
				summary.RunId,
				ReportDate = summary.ReportDate.ToString("yyyy-MM-dd"),
				Status = summary.Status.ToString(),
				Title = title,
				Body = body,
				Action = summary.ActionRequired,
				summary.ReportsSucceeded,
				ReportsTotal = summary.Reports.Count,
				summary.RowsInserted,
				summary.RowsUpdated,
				Failed = summary.Reports
					.Where(r => r.Status != IfmsRunStatus.Succeeded)
					.Select(r => new { r.JobKey, r.Title, r.ErrorMessage })
					.ToList()
			}, new DoorMessage(title, body, $"ifms:run:{summary.RunId}"), cancellationToken);
		}

		public Task SendNoticeAsync(
			string title,
			string body,
			bool urgent,
			CancellationToken cancellationToken) =>
			PostAsync(new
			{
				Kind = "Notice",
				Title = title,
				Body = body,
				Urgent = urgent
			}, new DoorMessage(title, body, NoticeSourceKey(title)), cancellationToken);

		public Task NotifyCaptchaWaitingAsync(
			int challengeRequestId,
			int round,
			DateTime expiresAtUtc,
			CancellationToken cancellationToken)
		{
			var title = "IFMS needs the CAPTCHA";
			var body = round <= 1
				? "The automation could not read today's CAPTCHA. Open the app and type it."
				: "That code arrived too late — here is a fresh CAPTCHA. Please type it now.";

			return PostAsync(new
			{
				Kind = "CaptchaWaiting",
				ChallengeRequestId = challengeRequestId,
				Round = round,
				ExpiresAtUtc = expiresAtUtc,
				Title = title,
				Body = body,
				Urgent = true
			}, new DoorMessage(title, body, $"ifms:captcha:{challengeRequestId}:{round}"), cancellationToken);
		}

		/// <summary>What the notification door needs that the old endpoint's payload does not carry.</summary>
		private sealed record DoorMessage(string Title, string Body, string SourceKey);

		/// <summary>The door refuses a source key over 200 characters.</summary>
		private const int MaxNoticeTitleInKey = 120;

		/// <summary>A notice has no id of its own: the same title inside one UTC minute is the same event.</summary>
		private string NoticeSourceKey(string title)
		{
			var t = (title ?? string.Empty).Trim();
			if (t.Length > MaxNoticeTitleInKey)
				t = t[..MaxNoticeTitleInKey];
			return $"ifms:notice:{t}:{_time.GetUtcNow():yyyyMMddHHmm}";
		}

		/// <summary>Read on every send, so a configuration change takes effect without rebuilding the sink.</summary>
		private bool UseNotificationDoor =>
			string.Equals(_configuration["Notifications:Modules:Ifms"], "true", StringComparison.OrdinalIgnoreCase);

		private async Task PostAsync(object payload, DoorMessage door, CancellationToken cancellationToken)
		{
			if (!Enabled)
				return;

			if (UseNotificationDoor)
			{
				await PostToDoorAsync(door, cancellationToken);
				return;
			}

			try
			{
				var client = _httpClientFactory.CreateClient("spic-api");
				client.BaseAddress = new Uri(_options.ApiBaseUrl.TrimEnd('/') + "/");

				if (!string.IsNullOrWhiteSpace(_options.ApiKey))
					client.DefaultRequestHeaders.Add("X-Automation-Key", _options.ApiKey);

				var path = _options.NotifyPath.TrimStart('/');
				using var response = await client.PostAsJsonAsync(path, payload, cancellationToken);

				if (!response.IsSuccessStatusCode)
				{
					_logger.LogWarning(
						"Push notification rejected by the API with {Status}.",
						(int)response.StatusCode);
				}
			}
			catch (Exception ex)
			{
				// Never let a notification failure take down a run that otherwise
				// worked. The app also polls, so a missed push is recoverable.
				_logger.LogError(ex, "Could not push the notification to SpicAPI.");
			}
		}

		/// <summary>
		/// Notifications:Modules:Ifms is on: one post to the notification service's outside
		/// door, to the audience fixed on this API client, on the four push channels. Nothing
		/// here logs the key, and a failure is caught exactly as on the old path.
		/// </summary>
		private async Task PostToDoorAsync(DoorMessage door, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(_options.NotificationKey))
			{
				_logger.LogWarning(
					"Notifications:Modules:Ifms is on but Alerts:Push:NotificationKey is empty; the push was not sent.");
				return;
			}

			try
			{
				var client = _httpClientFactory.CreateClient("spic-api");
				var url = new Uri(_options.ApiBaseUrl.TrimEnd('/') + "/" + DoorPath);

				using var request = new HttpRequestMessage(HttpMethod.Post, url)
				{
					Content = JsonContent.Create(new
					{
						toMyAudience = true,
						channels = new[] { "Fcm", "Apns", "WebPush", "Windows" },
						title = door.Title,
						body = door.Body,
						route = IfmsPageRoute,
						sourceKey = door.SourceKey
					})
				};
				request.Headers.Add("X-Notify-Key", _options.NotificationKey.Trim());

				using var response = await client.SendAsync(request, cancellationToken);

				if (!response.IsSuccessStatusCode)
				{
					_logger.LogWarning(
						"Push notification rejected by the notification service with {Status}.",
						(int)response.StatusCode);
				}
			}
			catch (Exception ex)
			{
				// The exception text is not logged: it could echo a request detail. Type only.
				_logger.LogError(
					"Could not push the notification to the notification service ({ExceptionType}).",
					ex.GetType().Name);
			}
		}

		private const string DoorPath = "api/notifications/send";

		/// <summary>The page the app's menu opens for IFMS Auto Import.</summary>
		private const string IfmsPageRoute = "/IfmsAutoImport";
	}

	/// <summary>Used when push is switched off, so the solver needs no null checks.</summary>
	public sealed class NullChallengeNotifier : IChallengeNotifier
	{
		public Task NotifyCaptchaWaitingAsync(
			int challengeRequestId,
			int round,
			DateTime expiresAtUtc,
			CancellationToken cancellationToken) => Task.CompletedTask;
	}
}
