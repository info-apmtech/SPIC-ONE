using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Dispatch;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>Shared push foundation: device checks, scrubbing, content fitting, token rules, RetryAfter. No network.</summary>
internal static class NotificationPushBaseTests
{
	private const string Token = "tok:SECRET_abc-123";

	public static void Run()
	{
		Console.WriteLine("Notification push base");

		Push_NotConfigured_ReturnsNotConfiguredWithoutLoadingDevice();
		Push_NoDeviceId_IsPermanent();
		Push_DeviceMissingOrInactive_IsPermanentNotInvalid();
		Push_DeviceMovedToAnotherUser_IsNotSent();
		Push_WrongPlatform_IsPermanent();
		Push_BadToken_IsInvalidRecipient();
		Push_PassesRealTokenToSubclass();
		Push_ScrubsTokenFromResult();
		Push_ThrowingSubclass_Propagates();
		PushContent_Fit_KeepsSurrogatePairsAndByteBudget();
		PushContent_Fit_LongTitleStaysInBudget();
		PushContent_TtlSeconds();
		PushContent_ParseRetryAfter();
		TokenRules_Android();
		TokenRules_Ios();
		TokenRules_WebPush();
		TokenRules_Windows();
		Processor_HonoursRetryAfter();
		Options_IsChannelEnabled();
		Transport_PutsContentHeadersOnContentAndMarksRequest();
		Transport_Http2IsExact();
		Transport_CapsResponseBodyAt64Kb();
		Transport_ContentHeaderWithoutBody_Throws();
	}

	private sealed class Store : IPushDeviceStore
	{
		public readonly Dictionary<int, PushDevice> Devices = new();
		public int Calls;
		public Task<PushDevice?> FindAsync(int deviceId, CancellationToken ct)
		{
			Calls++;
			return Task.FromResult(Devices.TryGetValue(deviceId, out var d) ? d : null);
		}
	}

	private sealed class TestChannel(IPushDeviceStore store) : PushChannelBase(store)
	{
		public bool Configured = true;
		public string? TokenError;
		public int SendCalls;
		public PushDevice? Seen;
		public string? SeenRecipient;
		public Func<PushDevice, ChannelSendResult> Script = _ => new ChannelSendResult(ChannelOutcome.Sent, "ok");
		public override NotificationChannelKind Kind => NotificationChannelKind.Fcm;
		public override bool IsConfigured => Configured;
		protected override IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; } = new[] { NotificationDevicePlatform.Android };
		protected override string? ValidateToken(PushDevice device) => TokenError;
		protected override Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct)
		{
			SendCalls++;
			Seen = device;
			SeenRecipient = delivery.Recipient;
			return Task.FromResult(Script(device));
		}
	}

	private static NotificationDelivery Delivery(int? deviceId, string? targetUser = "A")
	{
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Fcm, Recipient = deviceId == null ? "" : $"device:{deviceId}",
			DeviceId = deviceId, TargetUserId = targetUser, Title = "T", Body = "B", SourceModule = "Test",
		};
		return new NotificationDelivery(m, m.Recipient, new NotificationPayload(), new List<NotificationAttachment>(), null);
	}

	private static PushDevice Dev(int id = 7, string user = "A", NotificationDevicePlatform p = NotificationDevicePlatform.Android, bool active = true) =>
		new(id, user, p, Token, active);

	private static ChannelSendResult Send(TestChannel c, NotificationDelivery d) => c.SendAsync(d, CancellationToken.None).GetAwaiter().GetResult();

	private static void Push_NotConfigured_ReturnsNotConfiguredWithoutLoadingDevice()
	{
		var s = new Store(); s.Devices[7] = Dev();
		var c = new TestChannel(s) { Configured = false };
		var r = Send(c, Delivery(7));
		Check.Equal("NotConfigured", ChannelOutcome.NotConfigured, r.Outcome);
		Check.Equal("store never called", 0, s.Calls);
	}

	private static void Push_NoDeviceId_IsPermanent()
	{
		var c = new TestChannel(new Store());
		var r = Send(c, Delivery(null));
		Check.Equal("PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("code NoDevice", "NoDevice", r.ErrorCode);
	}

	private static void Push_DeviceMissingOrInactive_IsPermanentNotInvalid()
	{
		var s = new Store(); s.Devices[8] = Dev(8, active: false);
		var c = new TestChannel(s);
		var missing = Send(c, Delivery(99));
		var inactive = Send(c, Delivery(8));
		Check.Equal("missing: PermanentFailure", ChannelOutcome.PermanentFailure, missing.Outcome);
		Check.Equal("missing: code", "DeviceInactive", missing.ErrorCode);
		Check.Equal("inactive: PermanentFailure", ChannelOutcome.PermanentFailure, inactive.Outcome);
		Check.Equal("inactive: code", "DeviceInactive", inactive.ErrorCode);
		Check.Equal("subclass not called", 0, c.SendCalls);
	}

	private static void Push_DeviceMovedToAnotherUser_IsNotSent()
	{
		var s = new Store(); s.Devices[7] = Dev(user: "B");
		var c = new TestChannel(s);
		var r = Send(c, Delivery(7, targetUser: "A"));
		Check.Equal("PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("code DeviceMoved", "DeviceMoved", r.ErrorCode);
		Check.Equal("subclass not called", 0, c.SendCalls);
	}

	private static void Push_WrongPlatform_IsPermanent()
	{
		var s = new Store(); s.Devices[7] = Dev(p: NotificationDevicePlatform.iOS);
		var c = new TestChannel(s);
		var r = Send(c, Delivery(7));
		Check.Equal("PermanentFailure", ChannelOutcome.PermanentFailure, r.Outcome);
		Check.Equal("code WrongPlatform", "WrongPlatform", r.ErrorCode);
	}

	private static void Push_BadToken_IsInvalidRecipient()
	{
		var s = new Store(); s.Devices[7] = Dev();
		var c = new TestChannel(s) { TokenError = "no good" };
		var r = Send(c, Delivery(7));
		Check.Equal("InvalidRecipient", ChannelOutcome.InvalidRecipient, r.Outcome);
		Check.Equal("code BadToken", "BadToken", r.ErrorCode);
		Check.Equal("subclass not called", 0, c.SendCalls);
	}

	private static void Push_PassesRealTokenToSubclass()
	{
		var s = new Store(); s.Devices[7] = Dev();
		var c = new TestChannel(s);
		var r = Send(c, Delivery(7));
		Check.Equal("Sent", ChannelOutcome.Sent, r.Outcome);
		Check.Equal("subclass got the stored token", Token, c.Seen?.Token);
		Check.Equal("delivery.Recipient stays device:7", "device:7", c.SeenRecipient);
	}

	private static void Push_ScrubsTokenFromResult()
	{
		var s = new Store(); s.Devices[7] = Dev();
		var c = new TestChannel(s)
		{
			Script = d => new ChannelSendResult(ChannelOutcome.PermanentFailure, ProviderMessageId: "id-" + d.Token,
				ErrorCode: "c-" + d.Token.ToUpperInvariant(), ErrorMessage: $"bad token {d.Token} rejected"),
		};
		var r = Send(c, Delivery(7));
		Check.That("message has no token", r.ErrorMessage!.Contains("[token]") && !r.ErrorMessage.Contains(Token, StringComparison.OrdinalIgnoreCase));
		Check.That("provider id has no token", r.ProviderMessageId!.Contains("[token]") && !r.ProviderMessageId.Contains(Token, StringComparison.OrdinalIgnoreCase));
		Check.That("code has no token", r.ErrorCode!.Contains("[token]") && !r.ErrorCode.Contains(Token, StringComparison.OrdinalIgnoreCase));
	}

	private static void PushContent_Fit_KeepsSurrogatePairsAndByteBudget()
	{
		var sb = new StringBuilder();
		while (sb.Length < 5000) sb.Append("தமிழ் 😀 ");
		var body = sb.ToString(0, 5000);
		var (title, fitted) = PushContent.Fit("Title", body, 300);
		var bytes = Encoding.UTF8.GetByteCount(title) + Encoding.UTF8.GetByteCount(fitted);
		Check.That("bytes within budget", bytes <= 300, $"was {bytes}");
		Check.That("ends with ellipsis", fitted.EndsWith('…'));
		Check.That("no lone high surrogate before the ellipsis", fitted.Length >= 2 && !char.IsHighSurrogate(fitted[^2]));
		var clean = true;
		for (var i = 0; i < fitted.Length; i++)
		{
			if (char.IsHighSurrogate(fitted[i])) { if (i + 1 >= fitted.Length || !char.IsLowSurrogate(fitted[i + 1])) clean = false; i++; }
			else if (char.IsLowSurrogate(fitted[i])) clean = false;
		}
		Check.That("every surrogate is paired", clean);
		var (t2, b2) = PushContent.Fit(new string('x', 500), null, 4000);
		Check.Equal("title capped at 200 chars", 200, t2.Length);
		Check.Equal("null body becomes empty", "", b2);
		var (t3, b3) = PushContent.Fit("Hi", "short", 300);
		Check.That("short content untouched", t3 == "Hi" && b3 == "short");
	}

	private sealed class ThrowingChannel(IPushDeviceStore store) : PushChannelBase(store)
	{
		public override NotificationChannelKind Kind => NotificationChannelKind.Fcm;
		public override bool IsConfigured => true;
		protected override IReadOnlyCollection<NotificationDevicePlatform> Platforms { get; } = new[] { NotificationDevicePlatform.Android };
		protected override string? ValidateToken(PushDevice device) => null;
		protected override Task<ChannelSendResult> SendToDeviceAsync(NotificationDelivery delivery, PushDevice device, CancellationToken ct) =>
			throw new InvalidOperationException("provider exploded");
	}

	private static void Push_ThrowingSubclass_Propagates()
	{
		var s = new Store(); s.Devices[7] = Dev();
		var c = new ThrowingChannel(s);
		// The processor, not the base, turns a throw into a retry.
		Check.Throws<InvalidOperationException>("a throw from the subclass is not swallowed by the base", () => c.SendAsync(Delivery(7), CancellationToken.None).GetAwaiter().GetResult());
	}

	private static void PushContent_Fit_LongTitleStaysInBudget()
	{
		var (title, body) = PushContent.Fit(new string('த', 200), "some body text", 300);
		var bytes = Encoding.UTF8.GetByteCount(title) + Encoding.UTF8.GetByteCount(body);
		Check.That("long Tamil title: total bytes within 300", bytes <= 300, $"was {bytes}");
		Check.That("long Tamil title: title was cut and marked", title.EndsWith('…') && title.Length < 200);
		var clean = true;
		foreach (var t in new[] { title, body })
			for (var i = 0; i < t.Length; i++)
			{
				if (char.IsHighSurrogate(t[i])) { if (i + 1 >= t.Length || !char.IsLowSurrogate(t[i + 1])) clean = false; i++; }
				else if (char.IsLowSurrogate(t[i])) clean = false;
			}
		Check.That("long title: no lone surrogate", clean);
		var (emojiTitle, _) = PushContent.Fit(string.Concat(Enumerable.Repeat("😀", 100)), "b", 50);
		Check.That("emoji title cut on a whole emoji within 50 bytes", Encoding.UTF8.GetByteCount(emojiTitle) <= 50 && emojiTitle.EndsWith('…') && !char.IsHighSurrogate(emojiTitle[^2]));
		var (tiny, tinyBody) = PushContent.Fit("Title", "body", 0);
		Check.That("zero budget: nothing over budget", Encoding.UTF8.GetByteCount(tiny) + Encoding.UTF8.GetByteCount(tinyBody) <= 0);
	}

	private static void PushContent_TtlSeconds()
	{
		var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		Check.Equal("null expiry: default hours", 72 * 3600, PushContent.TtlSeconds(null, 72, now, 2_419_200));
		var ten = PushContent.TtlSeconds(now.AddMinutes(10), 72, now, 2_419_200);
		Check.That("10 minutes ahead is 600 (+-2)", Math.Abs(ten - 600) <= 2);
		Check.Equal("past: 0", 0, PushContent.TtlSeconds(now.AddMinutes(-5), 72, now, 2_419_200));
		Check.Equal("huge: clamped", 2_419_200, PushContent.TtlSeconds(now.AddDays(400), 72, now, 2_419_200));
		Check.Equal("default clamped too", 3600, PushContent.TtlSeconds(null, 72, now, 3600));
	}

	private static PushHttpResponse Resp(string? retryAfter)
	{
		var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (retryAfter != null) h["Retry-After"] = retryAfter;
		return new PushHttpResponse(429, h, "");
	}

	private static void PushContent_ParseRetryAfter()
	{
		var now = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
		Check.Equal("120 seconds", TimeSpan.FromSeconds(120), PushContent.ParseRetryAfter(Resp("120"), now));
		var date = now.AddMinutes(3).ToString("R");
		var parsed = PushContent.ParseRetryAfter(Resp(date), now);
		Check.That("HTTP date about 180 s", parsed is { } p && Math.Abs(p.TotalSeconds - 180) <= 1);
		Check.That("garbage is null", PushContent.ParseRetryAfter(Resp("abc"), now) == null);
		Check.That("absent is null", PushContent.ParseRetryAfter(Resp(null), now) == null);
	}

	/// <summary>A real P-256 public point (0x04 || X || Y).</summary>
	private static readonly byte[] ValidPoint = MakePoint();

	private static byte[] MakePoint()
	{
		using var ecdh = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
		var q = ecdh.ExportParameters(false).Q;
		return new byte[] { 0x04 }.Concat(q.X!).Concat(q.Y!).ToArray();
	}

	private static string SubWithKey(string endpoint, byte[] key) => JsonSerializer.Serialize(new
	{
		endpoint,
		keys = new { p256dh = PushContent.Base64Url(key), auth = PushContent.Base64Url(new byte[16]) },
	});

	private static string Sub(string endpoint, int p256 = 65, int auth = 16)
	{
		var key = new byte[p256];
		if (p256 > 0) { Array.Copy(ValidPoint, key, Math.Min(p256, ValidPoint.Length)); }
		return JsonSerializer.Serialize(new
		{
			endpoint,
			keys = new { p256dh = PushContent.Base64Url(key), auth = PushContent.Base64Url(new byte[auth]) },
		});
	}

	private static string? V(NotificationDevicePlatform p, string token) =>
		PushTokenRules.Validate(p, token, PushTokenRules.DefaultWebPushHosts, PushTokenRules.DefaultWnsHostSuffixes);

	private static void TokenRules_Android()
	{
		Check.That("android token valid", V(NotificationDevicePlatform.Android, "abc:DEF_123-x") == null);
		Check.That("android token with space invalid", V(NotificationDevicePlatform.Android, "bad token") != null);
		Check.That("android empty invalid", V(NotificationDevicePlatform.Android, "") != null);
		Check.That("android token with a trailing newline invalid", V(NotificationDevicePlatform.Android, "abc:DEF_123-x\n") != null);
	}

	private static void TokenRules_Ios()
	{
		Check.That("ios 64 hex valid", V(NotificationDevicePlatform.iOS, new string('a', 64)) == null);
		Check.That("ios 160 hex valid (Apple says the length may vary)", V(NotificationDevicePlatform.iOS, new string('a', 160)) == null);
		Check.That("ios 200 hex valid", V(NotificationDevicePlatform.iOS, new string('a', 200)) == null);
		Check.That("ios 63 hex invalid", V(NotificationDevicePlatform.iOS, new string('a', 63)) != null);
		Check.That("ios 65 hex invalid (odd length)", V(NotificationDevicePlatform.iOS, new string('a', 65)) != null);
		Check.That("ios 202 hex invalid (too long)", V(NotificationDevicePlatform.iOS, new string('a', 202)) != null);
		Check.That("maccatalyst 64 hex valid", V(NotificationDevicePlatform.MacCatalyst, new string('a', 64)) == null);
		Check.That("ios non-hex invalid", V(NotificationDevicePlatform.iOS, new string('z', 64)) != null);
	}

	private static void TokenRules_WebPush()
	{
		const string ok = "https://fcm.googleapis.com/fcm/send/x";
		Check.That("web push valid", V(NotificationDevicePlatform.Web, Sub(ok)) == null);
		Check.That("foreign host invalid", V(NotificationDevicePlatform.Web, Sub("https://evil.example/x")) != null);
		Check.That("http invalid", V(NotificationDevicePlatform.Web, Sub("http://fcm.googleapis.com/x")) != null);
		Check.That("user-info invalid", V(NotificationDevicePlatform.Web, Sub("https://user@fcm.googleapis.com/x")) != null);
		Check.That("non-default port invalid", V(NotificationDevicePlatform.Web, Sub("https://fcm.googleapis.com:8443/x")) != null);
		Check.That("15-byte auth invalid", V(NotificationDevicePlatform.Web, Sub(ok, auth: 15)) != null);
		Check.That("short key invalid", V(NotificationDevicePlatform.Web, Sub(ok, p256: 64)) != null);
		Check.That("not json invalid", V(NotificationDevicePlatform.Web, "nope") != null);
		var offCurve = new byte[65]; offCurve[0] = 0x04; Array.Fill(offCurve, (byte)0x01, 1, 64);
		Check.That("65 bytes starting 0x04 but off the P-256 curve is invalid", V(NotificationDevicePlatform.Web, SubWithKey(ok, offCurve)) != null);
		Check.That("off-curve point: ParseSubscription is null", PushTokenRules.ParseSubscription(SubWithKey(ok, offCurve)) == null);
		var wrongPrefix = (byte[])ValidPoint.Clone(); wrongPrefix[0] = 0x02;
		Check.That("wrong prefix byte is invalid", V(NotificationDevicePlatform.Web, SubWithKey(ok, wrongPrefix)) != null);
		var sub = PushTokenRules.ParseSubscription(Sub(ok));
		Check.That("ParseSubscription gives endpoint and sizes", sub != null && sub.Endpoint.Host == "fcm.googleapis.com" && sub.P256dh.Length == 65 && sub.Auth.Length == 16);
		Check.That("ParseSubscription null on junk", PushTokenRules.ParseSubscription("nope") == null);
		Check.That("suffix entry matches subdomain", V(NotificationDevicePlatform.Web, Sub("https://x.notify.windows.com/a")) == null);
	}

	private static void TokenRules_Windows()
	{
		Check.That("wns uri valid", V(NotificationDevicePlatform.Windows, "https://wns2-by3p.notify.windows.com/?token=AwY") == null);
		Check.That("lookalike suffix invalid", V(NotificationDevicePlatform.Windows, "https://notify.windows.com.evil.example/") != null);
		Check.That("no dot boundary invalid", V(NotificationDevicePlatform.Windows, "https://evilnotify.windows.com/") != null);
		Check.That("bare apex does not match suffix entry", !PushTokenRules.HostAllowed(new Uri("https://notify.windows.com/"), new[] { ".notify.windows.com" }));
		Check.That("exact entry matches", PushTokenRules.HostAllowed(new Uri("https://web.push.apple.com/x"), new[] { "web.push.apple.com" }));
	}

	// ---- processor ---------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class RetryChannel(TimeSpan retryAfter) : INotificationChannel
	{
		public NotificationChannelKind Kind => NotificationChannelKind.Fcm;
		public bool IsConfigured => true;
		public bool ResendAfterCrash => true;
		public Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct) =>
			Task.FromResult(new ChannelSendResult(ChannelOutcome.RetryableFailure, ErrorCode: "429", ErrorMessage: "slow down", RetryAfter: retryAfter));
	}

	/// <summary>The InMemory queue double: Record writes status and NextAttemptAt exactly as the SQL does.</summary>
	private sealed class Queue(AppDbContext db) : INotificationQueue
	{
		public Task<IReadOnlyList<NotificationClaim>> ClaimBatchAsync(int batchSize, int perChannelLimit, TimeSpan lockFor, CancellationToken ct) => throw new NotSupportedException();
		public Task<IReadOnlyList<NotificationChannelKind>> DueKindsAsync(CancellationToken ct) => throw new NotSupportedException();
		public Task<IReadOnlyList<NotificationClaim>> ClaimKindAsync(NotificationChannelKind kind, int limit, TimeSpan lockFor, CancellationToken ct) => throw new NotSupportedException();
		public Task<int> RecoverStaleAsync(IReadOnlySet<NotificationChannelKind> resendableKinds, CancellationToken ct) => throw new NotSupportedException();
		public async Task<bool> RecordAsync(NotificationClaim claim, ClaimOutcome outcome, CancellationToken ct)
		{
			var row = await db.NotificationMessages.SingleOrDefaultAsync(m => m.Id == claim.Id, ct);
			if (row == null) return false;
			row.Status = outcome.Status;
			if (outcome.RetryAfter is { } d) row.NextAttemptAt = DateTime.UtcNow + d;
			await db.SaveChangesAsync(ct);
			return true;
		}
		public Task<bool> ReleaseAsync(NotificationClaim claim, CancellationToken ct) => throw new NotSupportedException();
	}

	private static (NotificationStatus Status, TimeSpan Wait) RunRetry(TimeSpan retryAfter)
	{
		var dbName = Guid.NewGuid().ToString();
		var services = new ServiceCollection();
		services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
		services.AddScoped<INotificationQueue, Queue>();
		using var provider = services.BuildServiceProvider();
		var opts = new NotificationOptions();
		opts.ChannelEnabled["Fcm"] = true;
		var channel = new RetryChannel(retryAfter);
		var proc = new NotificationProcessor(provider.GetRequiredService<IServiceScopeFactory>(), new[] { channel }, new Monitor<NotificationOptions>(opts), NullLogger<NotificationProcessor>.Instance);
		var now = DateTime.UtcNow;
		var id = Guid.NewGuid();
		using (var scope = provider.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			db.NotificationMessages.Add(new NotificationMessage
			{
				Id = id, Channel = NotificationChannelKind.Fcm, Recipient = "device:7", DeviceId = 7, Title = "T", Body = "B", SourceModule = "Test",
				Status = NotificationStatus.Sending, AttemptCount = 1, NextAttemptAt = now, CreatedAt = now, LockedUntil = now.AddMinutes(2),
			});
			db.SaveChanges();
		}
		proc.ProcessAsync(new NotificationClaim(id, NotificationChannelKind.Fcm, 1), CancellationToken.None).GetAwaiter().GetResult();
		using var scope2 = provider.CreateScope();
		var row = scope2.ServiceProvider.GetRequiredService<AppDbContext>().NotificationMessages.AsNoTracking().Single(m => m.Id == id);
		return (row.Status, row.NextAttemptAt - DateTime.UtcNow);
	}

	private static void Processor_HonoursRetryAfter()
	{
		var two = RunRetry(TimeSpan.FromHours(2));
		Check.Equal("2 h: Queued", NotificationStatus.Queued, two.Status);
		Check.That("2 h: next attempt at least 119 minutes away", two.Wait >= TimeSpan.FromMinutes(119), $"was {two.Wait}");
		var thirty = RunRetry(TimeSpan.FromSeconds(30));
		Check.That("30 s: policy's 1 minute wins", thirty.Wait >= TimeSpan.FromSeconds(50) && thirty.Wait <= TimeSpan.FromMinutes(1.1), $"was {thirty.Wait}");
		var days = RunRetry(TimeSpan.FromDays(3));
		Check.That("3 days: capped at 24 h", days.Wait <= TimeSpan.FromHours(24.01) && days.Wait >= TimeSpan.FromHours(23.9), $"was {days.Wait}");
	}

	private static void Options_IsChannelEnabled()
	{
		var o = new NotificationOptions();
		Check.That("Email on by default", o.IsChannelEnabled(NotificationChannelKind.Email));
		Check.That("Sms on by default", o.IsChannelEnabled(NotificationChannelKind.Sms));
		Check.That("WhatsApp on by default", o.IsChannelEnabled(NotificationChannelKind.WhatsApp));
		Check.That("Fcm off by default", !o.IsChannelEnabled(NotificationChannelKind.Fcm));
		o.ChannelEnabled["fCm"] = true;
		Check.That("Fcm on when configured (any case)", o.IsChannelEnabled(NotificationChannelKind.Fcm));
		o.ChannelEnabled["EMAIL"] = false;
		Check.That("Email off when configured off", !o.IsChannelEnabled(NotificationChannelKind.Email));
	}

	// ---- HttpPushTransport over a stub primary handler (no network) ---------------------------------

	private sealed record SeenRequest(Version Version, HttpVersionPolicy Policy, bool Marked, string? ContentEncoding, string? ContentType,
		bool EncodingOnRequestHeaders, string? Ttl, string? Authorization, string ClientName);

	private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
	{
		public readonly List<SeenRequest> Seen = new();
		public string ClientName = "";
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
		{
			Seen.Add(new SeenRequest(request.Version, request.VersionPolicy, PushHttpClients.IsPushRequest(request),
				request.Content?.Headers.ContentEncoding.FirstOrDefault(), request.Content?.Headers.ContentType?.MediaType,
				request.Headers.NonValidated.Contains("Content-Encoding"),
				request.Headers.TryGetValues("TTL", out var ttl) ? ttl.First() : null,
				request.Headers.TryGetValues("Authorization", out var auth) ? string.Join(",", auth) : null, ClientName));
			return Task.FromResult(respond());
		}
	}

	private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
	{
		public HttpClient CreateClient(string name)
		{
			handler.ClientName = name;
			return new HttpClient(handler, disposeHandler: false);
		}
	}

	private static (IPushTransport Transport, StubHandler Handler) StubTransport(Func<HttpResponseMessage>? respond = null)
	{
		var handler = new StubHandler(respond ?? (() => new HttpResponseMessage(HttpStatusCode.Created)));
		return (new HttpPushTransport(new StubFactory(handler)), handler);
	}

	private static PushHttpResponse Exec(IPushTransport t, PushHttpRequest r) => t.SendAsync(r, CancellationToken.None).GetAwaiter().GetResult();

	private static void Transport_PutsContentHeadersOnContentAndMarksRequest()
	{
		var (transport, handler) = StubTransport(() =>
		{
			var resp = new HttpResponseMessage((HttpStatusCode)201) { Content = new StringContent("ok") };
			resp.Headers.Location = new Uri("https://push.example/status/1");
			resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
			return resp;
		});
		var r = Exec(transport, new PushHttpRequest(PushHttpClients.WebPush, HttpMethod.Post, new Uri("https://fcm.googleapis.com/fcm/send/x"),
			new Dictionary<string, string> { ["Content-Encoding"] = "aes128gcm", ["TTL"] = "60", ["Authorization"] = "vapid t=a, k=b" },
			new byte[] { 1, 2, 3 }, "application/octet-stream"));
		var seen = handler.Seen.Single();
		Check.Equal("transport: the named client is used", PushHttpClients.WebPush, seen.ClientName);
		Check.Equal("transport: Content-Encoding lands on the content", "aes128gcm", seen.ContentEncoding);
		Check.That("transport: Content-Encoding is not a request header", !seen.EncodingOnRequestHeaders);
		Check.Equal("transport: Content-Type lands on the content", "application/octet-stream", seen.ContentType);
		Check.Equal("transport: TTL is a request header", "60", seen.Ttl);
		Check.Equal("transport: Authorization is a request header", "vapid t=a, k=b", seen.Authorization);
		Check.That("transport: the request carries the push marker", seen.Marked);
		Check.Equal("transport: status", 201, r.Status);
		Check.Equal("transport: body", "ok", r.Body);
		Check.That("transport: response headers are readable case-insensitively", r.Headers.ContainsKey("retry-after") && r.Headers.ContainsKey("Location"));
		Check.Equal("transport: Retry-After parses", TimeSpan.FromSeconds(30), PushContent.ParseRetryAfter(r, DateTime.UtcNow));
		Check.That("an unmarked request is not a push request", !PushHttpClients.IsPushRequest(new HttpRequestMessage(HttpMethod.Get, "https://example.com/")));
		Check.That("null is not a push request", !PushHttpClients.IsPushRequest(null));
	}

	private static void Transport_Http2IsExact()
	{
		var (transport, handler) = StubTransport(() => new HttpResponseMessage(HttpStatusCode.OK));
		Exec(transport, new PushHttpRequest(PushHttpClients.Apns, HttpMethod.Post, new Uri("https://api.push.apple.com/3/device/ab"),
			new Dictionary<string, string>(), new byte[] { 1 }, "application/json", Http2: true));
		var h2 = handler.Seen.Single();
		Check.Equal("Http2: version 2.0", HttpVersion.Version20, h2.Version);
		Check.Equal("Http2: exact version policy", HttpVersionPolicy.RequestVersionExact, h2.Policy);

		var (plain, plainHandler) = StubTransport(() => new HttpResponseMessage(HttpStatusCode.OK));
		Exec(plain, new PushHttpRequest(PushHttpClients.Fcm, HttpMethod.Post, new Uri("https://fcm.googleapis.com/v1/x"),
			new Dictionary<string, string>(), new byte[] { 1 }, "application/json"));
		Check.That("not Http2: the default policy (may fall back)", plainHandler.Seen.Single().Policy != HttpVersionPolicy.RequestVersionExact);
	}

	private static void Transport_CapsResponseBodyAt64Kb()
	{
		var big = new string('a', 100 * 1024);
		var (transport, _) = StubTransport(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(big) });
		var r = Exec(transport, new PushHttpRequest(PushHttpClients.Fcm, HttpMethod.Post, new Uri("https://fcm.googleapis.com/v1/x"),
			new Dictionary<string, string>(), new byte[] { 1 }, "application/json"));
		Check.Equal("body capped at 64 KB", 64 * 1024, r.Body.Length);
		Check.Equal("status kept", 400, r.Status);

		var (empty, _) = StubTransport(() => new HttpResponseMessage(HttpStatusCode.OK));
		var e = Exec(empty, new PushHttpRequest(PushHttpClients.Fcm, HttpMethod.Post, new Uri("https://fcm.googleapis.com/v1/x"),
			new Dictionary<string, string>(), null, null));
		Check.Equal("no response content: empty body", "", e.Body);
	}

	private static void Transport_ContentHeaderWithoutBody_Throws()
	{
		var (transport, handler) = StubTransport();
		try
		{
			Exec(transport, new PushHttpRequest(PushHttpClients.WebPush, HttpMethod.Post, new Uri("https://fcm.googleapis.com/fcm/send/x"),
				new Dictionary<string, string> { ["Content-Encoding"] = "aes128gcm" }, null, null));
			Check.That("a Content-* header without a body throws", false);
		}
		catch (InvalidOperationException ex)
		{
			Check.That("the error names the header, not a value", ex.Message.Contains("Content-Encoding") && !ex.Message.Contains("aes128gcm"), ex.Message);
		}
		Check.Equal("nothing was sent", 0, handler.Seen.Count);
	}
}
