using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.WebPush;
using SPIC.Notifications.Channels.Windows;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;
using SpicAPI.Notifications;

namespace SPIC.RegressionHarness;

/// <summary>
/// The outside notification door: API keys, the key authentication handler, send (limits, channel and targeting rules, forced
/// source module and client, rate limit) and status (own messages only). Controller and handler are built directly over an
/// InMemory <see cref="AppDbContext"/> with a fake <see cref="INotificationService"/>; nothing is sent and no database is touched.
/// </summary>
internal static class NotificationOutsideApiTests
{
	public static void Run()
	{
		Console.WriteLine("Notification outside API");

		Keys_GenerateAndHash_RoundTrip();
		Auth_NoHeader_NoResult();
		Auth_UnknownKey_Fails();
		Auth_RevokedKey_Fails();
		Auth_InactiveKey_Fails();
		Auth_ValidKey_SetsClientIdClaim();
		Auth_JwtOnly_NoResult();
		Auth_LastUsedAtUpdatedAtMostOncePerMinute();
		Send_ChannelNotAllowed_403();
		Send_UserIdsWithoutUserTargeting_403();
		Send_AudienceWithoutUserTargeting_403();
		Send_ToMyAudience_UsesClientFixedAudience();
		Send_ToMyAudienceWithoutFixedAudience_400();
		Send_ForcesSourceModuleAndClientId();
		OutsideApi_RouteReachesTheRequest();
		Send_RejectsOversizedAndUnknown();
		Send_WhatsAppWithoutTemplate_400();
		Send_RateLimited_429_AfterLimit();
		Send_ServiceArgumentException_Is400();
		Send_NeverSetsSensitiveOrFreeText();
		Send_AttachmentOverLimit_400();
		Send_SourceModule_IsDerivedFromClientId_NotName();
		Send_TwoClientsWithSameName_DoNotShareIdempotency();
		Send_ExpiresAt_WithOffset_IsStoredAsUtc();
		Send_ExpiresAt_InPast_Is400();
		Send_UndefinedPriority_Is400();
		Send_NotAuthenticatedAsClient_401();
		Status_OtherClientsMessage_404();
		Status_ReturnsStateOfOwnMessage();
		Status_RowOfDeletedSameNameClient_Is404();
		Status_NeverReturnsRawProviderText();
		Status_GenericMessage_PerStatus();
		Send_AttachmentsTimesRecipients_OverBound_Is400();
		Send_AttachmentsWithAudience_Is400();
		Door_OnlyAcceptsNotifyKeyScheme();
		FarmerFilter_LetsNotifyKeyPrincipalThrough();
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class FakeService : INotificationService
	{
		public readonly List<NotificationRequest> Requests = new();
		public Exception? Throw;
		public Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default)
		{
			Requests.Add(request);
			if (Throw != null) throw Throw;
			var id = Guid.NewGuid();
			return Task.FromResult(new NotificationReceipt(new[] { id }, 1, 0, 0));
		}
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("The outside API must never call SendNowAsync.");
	}

	private sealed class Fx : IDisposable
	{
		private readonly string _dbName = Guid.NewGuid().ToString();
		private readonly ServiceProvider _provider;
		public readonly FakeService Service = new();
		public readonly NotifyRateLimiter Limiter = new();
		public readonly NotificationOptions Options = new();

		public Fx()
		{
			var services = new ServiceCollection();
			services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
			_provider = services.BuildServiceProvider();
		}

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public IServiceProvider Services => _provider;

		/// <summary>Adds a client and returns it with its plain key.</summary>
		public (NotificationApiClient Client, string Key) AddClient(Action<NotificationApiClient>? tweak = null)
		{
			var (key, hash, prefix) = NotifyKeys.Generate();
			var c = new NotificationApiClient
			{
				Name = "ifms", KeyHash = hash, KeyPrefix = prefix, IsActive = true, CreatedAt = DateTime.UtcNow,
				AllowedChannels = NotificationChannelFlags.Email | NotificationChannelFlags.Sms | NotificationChannelFlags.WhatsApp,
				AllowUserTargeting = false, RateLimitPerMinute = 60,
			};
			tweak?.Invoke(c);
			using var db = NewDb();
			db.NotificationApiClients.Add(c);
			db.SaveChanges();
			return (c, key);
		}

		public NotificationsController Controller(NotificationApiClient? client, AppDbContext? db = null)
		{
			var http = new DefaultHttpContext();
			http.User = client == null ? new ClaimsPrincipal(new ClaimsIdentity()) : Principal(client.Id);
			return new NotificationsController(Service, db ?? NewDb(), Limiter, new Monitor<NotificationOptions>(Options), new Monitor<WebPushOptions>(new WebPushOptions()), new Monitor<WindowsPushOptions>(new WindowsPushOptions()))
			{
				ControllerContext = new ControllerContext { HttpContext = http },
			};
		}

		public void Dispose() => _provider.Dispose();
	}

	private static ClaimsPrincipal Principal(int clientId) =>
		new(new ClaimsIdentity(new[] { new Claim(NotifyKeys.ClientIdClaim, clientId.ToString()) }, NotifyKeys.Scheme));

	private static NotificationSendDto Dto(params string[] channels) => new()
	{
		Title = "Hello", Body = "Body", Channels = channels.ToList(), EmailAddresses = new() { "a@x.com" },
	};

	private static IActionResult Send(NotificationsController c, NotificationSendDto dto) => c.Send(dto, CancellationToken.None).GetAwaiter().GetResult();

	private static int? Code(IActionResult r) => (r as IStatusCodeActionResult)?.StatusCode;

	private static AuthenticateResult Authenticate(Fx fx, string? header, string? authorization = null)
	{
		using var scope = fx.Services.CreateScope();
		var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
		if (header != null) http.Request.Headers[NotifyKeys.Header] = header;
		if (authorization != null) http.Request.Headers.Authorization = authorization;
		var handler = new NotifyKeyAuthenticationHandler(new Monitor<AuthenticationSchemeOptions>(new AuthenticationSchemeOptions()), NullLoggerFactory.Instance, UrlEncoder.Default);
		handler.InitializeAsync(new AuthenticationScheme(NotifyKeys.Scheme, null, typeof(NotifyKeyAuthenticationHandler)), http).GetAwaiter().GetResult();
		return handler.AuthenticateAsync().GetAwaiter().GetResult();
	}

	// ---- keys and handler -------------------------------------------------------------------------

	private static void Keys_GenerateAndHash_RoundTrip()
	{
		var (key, hash, prefix) = NotifyKeys.Generate();
		Check.Equal("Hash(key) == the generated hash", hash, NotifyKeys.Hash(key));
		Check.That("key starts with ntf_", key.StartsWith("ntf_", StringComparison.Ordinal));
		Check.Equal("prefix is the first 8 characters", key[..8], prefix);
		Check.That("key never equals its hash", key != hash && !hash.Contains(key));
		Check.That("hash is 64 lower-case hex characters", hash.Length == 64 && hash.All(ch => Uri.IsHexDigit(ch) && !char.IsUpper(ch)));
		Check.That("key is url-safe (no + / =)", !key.Contains('+') && !key.Contains('/') && !key.Contains('='));
		Check.That("two keys differ", NotifyKeys.Generate().Key != key);
		Check.Equal("known hash vector", "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08", NotifyKeys.Hash("test"));
	}

	private static void Auth_NoHeader_NoResult()
	{
		using var fx = new Fx();
		fx.AddClient();
		var r = Authenticate(fx, null);
		Check.That("no header: no result (not a success, not a failure)", r.None && !r.Succeeded);
		Check.That("blank header: no result", Authenticate(fx, "  ").None);
	}

	private static void Auth_UnknownKey_Fails()
	{
		using var fx = new Fx();
		fx.AddClient();
		var r = Authenticate(fx, "ntf_not-a-real-key");
		Check.That("unknown key fails", !r.Succeeded && !r.None && r.Failure != null);
		Check.That("an over-long key fails", !Authenticate(fx, new string('a', 500)).Succeeded);
	}

	private static void Auth_RevokedKey_Fails()
	{
		using var fx = new Fx();
		var (_, key) = fx.AddClient(c => c.RevokedAt = DateTime.UtcNow.AddMinutes(-1));
		Check.That("revoked key fails", !Authenticate(fx, key).Succeeded);
	}

	private static void Auth_InactiveKey_Fails()
	{
		using var fx = new Fx();
		var (_, key) = fx.AddClient(c => c.IsActive = false);
		Check.That("inactive client fails", !Authenticate(fx, key).Succeeded);
	}

	private static void Auth_ValidKey_SetsClientIdClaim()
	{
		using var fx = new Fx();
		var (client, key) = fx.AddClient();
		var r = Authenticate(fx, key);
		Check.That("valid key succeeds", r.Succeeded);
		Check.Equal("client id claim", client.Id.ToString(), r.Principal?.FindFirst(NotifyKeys.ClientIdClaim)?.Value);
		Check.That("principal is authenticated under the NotifyKey scheme", r.Principal?.Identity?.IsAuthenticated == true && r.Principal.Identity.AuthenticationType == NotifyKeys.Scheme);
		Check.That("principal carries no role claim", r.Principal!.FindAll(ClaimTypes.Role).Count() == 0);
	}

	private static void Auth_JwtOnly_NoResult()
	{
		using var fx = new Fx();
		var (_, key) = fx.AddClient();
		// A bearer token (even one that holds a key) is never read by the notify handler.
		Check.That("Authorization: Bearer <anything> is not a notify key", Authenticate(fx, null, "Bearer " + key).None);
	}

	private static void Auth_LastUsedAtUpdatedAtMostOncePerMinute()
	{
		using var fx = new Fx();
		var (client, key) = fx.AddClient();
		Authenticate(fx, key);
		DateTime? first;
		using (var db = fx.NewDb()) first = db.NotificationApiClients.Single(c => c.Id == client.Id).LastUsedAt;
		Check.That("first use sets LastUsedAt", first != null);
		Authenticate(fx, key);
		DateTime? second;
		using (var db = fx.NewDb()) second = db.NotificationApiClients.Single(c => c.Id == client.Id).LastUsedAt;
		Check.Equal("a second use within the minute leaves it alone", first, second);
		using (var db = fx.NewDb()) { var c = db.NotificationApiClients.Single(x => x.Id == client.Id); c.LastUsedAt = DateTime.UtcNow.AddMinutes(-5); db.SaveChanges(); }
		Authenticate(fx, key);
		using (var db = fx.NewDb()) Check.That("an old LastUsedAt is refreshed", db.NotificationApiClients.Single(x => x.Id == client.Id).LastUsedAt > DateTime.UtcNow.AddMinutes(-1));
	}

	// ---- send -------------------------------------------------------------------------------------

	private static void Send_ChannelNotAllowed_403()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => c.AllowedChannels = NotificationChannelFlags.Email);
		var r = Send(fx.Controller(client), Dto("Email", "Sms"));
		Check.Equal("403", 403, Code(r));
		Check.That("the body names the channel", ((ObjectResult)r).Value!.ToString()!.Contains("Sms"));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		var push = Dto(); push.AllPushChannels = true;
		Check.Equal("AllPushChannels needs the push channels too", 403, Code(Send(fx.Controller(client), push)));
		Check.Equal("an allowed channel passes", 200, Code(Send(fx.Controller(client), Dto("Email"))));
	}

	private static void Send_UserIdsWithoutUserTargeting_403()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.UserIds = new() { "u1" };
		Check.Equal("403", 403, Code(Send(fx.Controller(client), dto)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		var (targeting, _) = fx.AddClient(c => { c.Name = "hr"; c.AllowUserTargeting = true; });
		Check.Equal("allowed with AllowUserTargeting", 200, Code(Send(fx.Controller(targeting), dto)));
		Check.That("user ids reach the service", fx.Service.Requests.Single().UserIds.SequenceEqual(new[] { "u1" }));
	}

	private static void Send_AudienceWithoutUserTargeting_403()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.Audience = new NotificationAudienceDto { Role = "Admin" };
		Check.Equal("403", 403, Code(Send(fx.Controller(client), dto)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
	}

	private static void Send_ToMyAudience_UsesClientFixedAudience()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => { c.FixedAudienceRole = "Admin"; c.FixedAudiencePermission = "Ifms.View"; });
		var dto = Dto("Email");
		dto.ToMyAudience = true;
		dto.UserIds = new() { "someone-else" }; dto.PhoneNumbers = new() { "9876543210" };
		dto.Audience = new NotificationAudienceDto { Role = "SMD" };
		Check.Equal("200 without AllowUserTargeting", 200, Code(Send(fx.Controller(client), dto)));
		var req = fx.Service.Requests.Single();
		Check.Equal("audience role is the client's", "Admin", req.Audience?.Role);
		Check.Equal("audience permission is the client's", "Ifms.View", req.Audience?.Permission);
		Check.That("body recipients are replaced", req.UserIds.Count == 0 && req.EmailAddresses.Count == 0 && req.PhoneNumbers.Count == 0 && req.Cc.Count == 0);
	}

	private static void Send_ToMyAudienceWithoutFixedAudience_400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.ToMyAudience = true;
		Check.Equal("400", 400, Code(Send(fx.Controller(client), dto)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
	}

	private static void Send_ForcesSourceModuleAndClientId()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.SourceModule = "GuestHouse"; dto.SourceKey = " K1 ";
		var r = Send(fx.Controller(client), dto);
		Check.Equal("200", 200, Code(r));
		var req = fx.Service.Requests.Single();
		Check.Equal("SourceModule forced, from the client id", "ext:id:" + client.Id, req.SourceModule);
		Check.Equal("ClientId from the claim", client.Id, req.ClientId);
		Check.Equal("SourceKey trimmed and kept", "K1", req.SourceKey);
		var body = (NotificationSendResponseDto)((OkObjectResult)r).Value!;
		Check.That("response carries the receipt", body.Created == 1 && body.MessageIds.Count == 1);
	}

	/// <summary>The IFMS push hook sends the app route it wants opened; the door must hand it on to the service (which stores it in the row's payload).</summary>
	private static void OutsideApi_RouteReachesTheRequest()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.Route = "/IfmsAutoImport";
		Check.Equal("200", 200, Code(Send(fx.Controller(client), dto)));
		Check.Equal("route is passed to the request", "/IfmsAutoImport", fx.Service.Requests.Single().Route);
		Check.That("a request without a route has none", Code(Send(fx.Controller(client), Dto("Email"))) == 200 && fx.Service.Requests.Last().Route == null);
	}

	private static void Send_RejectsOversizedAndUnknown()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => c.RateLimitPerMinute = 1000);

		var many = Dto("Email"); many.EmailAddresses = Enumerable.Range(0, 101).Select(i => $"u{i}@x.com").ToList();
		Check.Equal("101 recipients", 400, Code(Send(fx.Controller(client), many)));
		var split = Dto("Email"); split.EmailAddresses = Enumerable.Range(0, 60).Select(i => $"u{i}@x.com").ToList(); split.PhoneNumbers = Enumerable.Range(0, 41).Select(i => $"98765{i:00000}").ToList();
		Check.Equal("101 recipients across kinds", 400, Code(Send(fx.Controller(client), split)));
		var okMax = Dto("Email"); okMax.EmailAddresses = Enumerable.Range(0, 100).Select(i => $"u{i}@x.com").ToList();
		Check.Equal("exactly 100 recipients is fine", 200, Code(Send(fx.Controller(client), okMax)));
		var servicedBefore = fx.Service.Requests.Count;

		var title = Dto("Email"); title.Title = new string('t', 201);
		Check.Equal("Title 201", 400, Code(Send(fx.Controller(client), title)));
		var body = Dto("Email"); body.Body = new string('b', 4001);
		Check.Equal("Body 4001", 400, Code(Send(fx.Controller(client), body)));
		var html = Dto("Email"); html.HtmlBody = new string('h', 200_001);
		Check.Equal("HtmlBody 200001", 400, Code(Send(fx.Controller(client), html)));
		Check.Equal("channel Pigeon", 400, Code(Send(fx.Controller(client), Dto("Pigeon"))));
		Check.Equal("a numeric channel", 400, Code(Send(fx.Controller(client), Dto("1"))));
		Check.Equal("no channel", 400, Code(Send(fx.Controller(client), Dto())));
		Check.Equal("no title", 400, Code(Send(fx.Controller(client), new NotificationSendDto { Channels = new() { "Email" }, EmailAddresses = new() { "a@x.com" } })));
		Check.Equal("no body at all", 400, Code(fx.Controller(client).Send(null, CancellationToken.None).GetAwaiter().GetResult()));
		var longKey = Dto("Email"); longKey.SourceKey = new string('k', 201);
		Check.Equal("SourceKey 201", 400, Code(Send(fx.Controller(client), longKey)));
		Check.Equal("none of the refused requests reached the service", servicedBefore, fx.Service.Requests.Count);
		var lengths = Dto("Email"); lengths.Title = new string('t', 200); lengths.Body = new string('b', 4000);
		Check.Equal("limits are inclusive", 200, Code(Send(fx.Controller(client), lengths)));
	}

	private static void Send_WhatsAppWithoutTemplate_400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("WhatsApp"); dto.EmailAddresses = new(); dto.PhoneNumbers = new() { "9876543210" };
		Check.Equal("400 without a template", 400, Code(Send(fx.Controller(client), dto)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		dto.WhatsAppTemplate = new NotificationWhatsAppTemplateDto { TemplateName = "t", LanguageCode = "en", BodyParameters = new() { "1" } };
		Check.Equal("200 with a template", 200, Code(Send(fx.Controller(client), dto)));
		var tpl = fx.Service.Requests.Single().WhatsAppTemplate;
		Check.That("template reaches the service", tpl is { TemplateName: "t", LanguageCode: "en" } && tpl.BodyParameters.SequenceEqual(new[] { "1" }));
	}

	private static void Send_RateLimited_429_AfterLimit()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => c.RateLimitPerMinute = 3);
		var (other, _) = fx.AddClient(c => { c.Name = "other"; c.RateLimitPerMinute = 3; });
		for (var i = 1; i <= 3; i++) Check.Equal($"call {i} ok", 200, Code(Send(fx.Controller(client), Dto("Email"))));
		var fourth = fx.Controller(client);
		Check.Equal("4th call is 429", 429, Code(Send(fourth, Dto("Email"))));
		Check.Equal("only three reached the service", 3, fx.Service.Requests.Count);
		Check.That("429 carries Retry-After", fourth.Response.Headers.ContainsKey("Retry-After"));
		Check.Equal("another client is not affected", 200, Code(Send(fx.Controller(other), Dto("Email"))));

		var limiter = new NotifyRateLimiter(new FixedClock());
		Check.That("limiter: first two pass, third refused", limiter.TryAcquire(1, 2) && limiter.TryAcquire(1, 2) && !limiter.TryAcquire(1, 2));
		Check.That("limiter: a limit of 0 refuses everything", !limiter.TryAcquire(9, 0));
		var clock = new FixedClock(); var l2 = new NotifyRateLimiter(clock);
		l2.TryAcquire(1, 1);
		Check.That("limiter: refused inside the window", !l2.TryAcquire(1, 1));
		clock.Advance(TimeSpan.FromSeconds(61));
		Check.That("limiter: a new minute starts a new window", l2.TryAcquire(1, 1));
	}

	private sealed class FixedClock : TimeProvider
	{
		private DateTimeOffset _now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
		public override DateTimeOffset GetUtcNow() => _now;
		public void Advance(TimeSpan by) => _now += by;
	}

	private static void Send_ServiceArgumentException_Is400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		fx.Service.Throw = new ArgumentException("At least one recipient or an audience is required.");
		var dto = Dto("Email"); dto.EmailAddresses = new();
		var r = Send(fx.Controller(client), dto);
		Check.Equal("ArgumentException becomes 400", 400, Code(r));
		Check.That("the message is returned", ((ObjectResult)r).Value!.ToString()!.Contains("recipient"));
		fx.Service.Throw = new InvalidOperationException("storage down");
		Check.Throws<InvalidOperationException>("other exceptions propagate (500)", () => Send(fx.Controller(client), Dto("Email")));
	}

	private static void Send_NeverSetsSensitiveOrFreeText()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email", "WhatsApp"); dto.WhatsAppTemplate = new NotificationWhatsAppTemplateDto { TemplateName = "t", LanguageCode = "en" };
		Send(fx.Controller(client), dto);
		var req = fx.Service.Requests.Single();
		Check.That("Sensitive is false and free text is off", !req.Sensitive && !req.AllowWhatsAppFreeText);
		var props = typeof(NotificationSendDto).GetProperties().Select(p => p.Name).ToList();
		Check.That("the DTO has no Sensitive, ClientId or AllowWhatsAppFreeText", !props.Contains("Sensitive") && !props.Contains("ClientId") && !props.Contains("AllowWhatsAppFreeText"));
	}

	private static void Send_AttachmentOverLimit_400()
	{
		using var fx = new Fx();
		fx.Options.MaxAttachmentBytes = 1000;
		var (client, _) = fx.AddClient();
		var big = Dto("Email"); big.Attachments = new() { new() { FileName = "a.bin", ContentType = "application/octet-stream", ContentBase64 = Convert.ToBase64String(new byte[5000]) } };
		Check.Equal("attachment over the limit", 400, Code(Send(fx.Controller(client), big)));
		var bad = Dto("Email"); bad.Attachments = new() { new() { FileName = "a.bin", ContentType = "x/y", ContentBase64 = "!!not base64!!" } };
		Check.Equal("invalid base64", 400, Code(Send(fx.Controller(client), bad)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		var ok = Dto("Email"); ok.Attachments = new() { new() { FileName = "a.txt", ContentType = "text/plain", ContentBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }) } };
		Check.Equal("a small attachment passes", 200, Code(Send(fx.Controller(client), ok)));
		Check.That("the bytes are decoded", fx.Service.Requests.Single().Attachments.Single().Content.SequenceEqual(new byte[] { 1, 2, 3 }));
	}

	private static void Send_NotAuthenticatedAsClient_401()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		Check.Equal("no client claim", 401, Code(Send(fx.Controller(null), Dto("Email"))));
		var (revoked, _) = fx.AddClient(c => { c.Name = "gone"; c.RevokedAt = DateTime.UtcNow; });
		Check.Equal("a client revoked after authentication", 401, Code(Send(fx.Controller(revoked), Dto("Email"))));
		Check.Equal("status without a client claim", 401, Code(fx.Controller(null).Status(Guid.NewGuid(), CancellationToken.None).GetAwaiter().GetResult()));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		_ = client;
	}

	// ---- status -----------------------------------------------------------------------------------

	private static Guid SeedMessage(Fx fx, string module, int? clientId = null)
	{
		using var db = fx.NewDb();
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Sms, Recipient = "919876543210", Title = "t", SourceModule = module, ClientId = clientId,
			Status = NotificationStatus.Sent, AttemptCount = 2, CreatedAt = DateTime.UtcNow.AddMinutes(-3), SentAt = DateTime.UtcNow.AddMinutes(-2),
			ErrorCode = "e1", ErrorMessage = "earlier trouble",
		};
		db.NotificationMessages.Add(m);
		db.SaveChanges();
		return m.Id;
	}

	private static void Status_OtherClientsMessage_404()
	{
		using var fx = new Fx();
		var (ifms, _) = fx.AddClient();
		var (other, _) = fx.AddClient(c => c.Name = "other");
		var theirs = SeedMessage(fx, NotificationsController.SourceModuleFor(other), other.Id);
		var internalRow = SeedMessage(fx, "GuestHouse");
		Check.Equal("another client's message is 404, not 403", 404, Code(fx.Controller(ifms).Status(theirs, CancellationToken.None).GetAwaiter().GetResult()));
		Check.Equal("an internal module's message is 404", 404, Code(fx.Controller(ifms).Status(internalRow, CancellationToken.None).GetAwaiter().GetResult()));
		Check.Equal("an unknown id is 404", 404, Code(fx.Controller(ifms).Status(Guid.NewGuid(), CancellationToken.None).GetAwaiter().GetResult()));
		var sameModuleOtherClient = SeedMessage(fx, NotificationsController.SourceModuleFor(ifms), other.Id);
		Check.Equal("a row stamped with another client id is 404 even under the same module name", 404, Code(fx.Controller(ifms).Status(sameModuleOtherClient, CancellationToken.None).GetAwaiter().GetResult()));
	}

	private static void Status_ReturnsStateOfOwnMessage()
	{
		using var fx = new Fx();
		var (ifms, _) = fx.AddClient();
		var id = SeedMessage(fx, NotificationsController.SourceModuleFor(ifms), ifms.Id);
		var r = fx.Controller(ifms).Status(id, CancellationToken.None).GetAwaiter().GetResult();
		Check.Equal("200", 200, Code(r));
		var dto = (NotificationStatusDto)((OkObjectResult)r).Value!;
		Check.That("state is returned as stored (error code as stored, no raw error text)", dto.Id == id && dto.Channel == "Sms" && dto.Status == "Sent" && dto.AttemptCount == 2
			&& dto.SentAt != null && dto.DeliveredAt == null && dto.ErrorCode == "e1" && dto.ErrorMessage == null);
		var orphan = SeedMessage(fx, NotificationsController.SourceModuleFor(ifms));
		Check.Equal("a row with no client id is never readable through this door", 404, Code(fx.Controller(ifms).Status(orphan, CancellationToken.None).GetAwaiter().GetResult()));
		var props = typeof(NotificationStatusDto).GetProperties().Select(p => p.Name).ToList();
		Check.That("the status exposes no recipient or body", !props.Contains("Recipient") && !props.Contains("Body"));
	}

	private static void Send_SourceModule_IsDerivedFromClientId_NotName()
	{
		using var fx = new Fx();
		var (a, _) = fx.AddClient(c => c.Name = "ifms");
		var (b, _) = fx.AddClient(c => c.Name = new string('n', 100));
		Send(fx.Controller(a), Dto("Email"));
		Send(fx.Controller(b), Dto("Email"));
		var modules = fx.Service.Requests.Select(r => r.SourceModule).ToList();
		Check.Equal("module is ext:id: + the client id", "ext:id:" + a.Id, modules[0]);
		Check.That("the name appears nowhere in it", !modules[0].Contains("ifms") && !modules[1].Contains("nnnn"));
		Check.That("it fits the 50-character column even for a 100-character name", modules.All(m => m.Length <= 50));
		Check.That("two clients get two modules", modules[0] != modules[1]);
	}

	private static void Send_TwoClientsWithSameName_DoNotShareIdempotency()
	{
		using var fx = new Fx();
		var (a, _) = fx.AddClient(c => c.Name = "ifms");
		var (b, _) = fx.AddClient(c => c.Name = "ifms");
		var dto = Dto("Email"); dto.SourceKey = "SAME-KEY";
		Send(fx.Controller(a), dto);
		Send(fx.Controller(b), dto);
		var req = fx.Service.Requests;
		Check.Equal("both requests reached the service", 2, req.Count);
		Check.That("same name and same SourceKey, different SourceModule", req[0].SourceKey == req[1].SourceKey && req[0].SourceModule != req[1].SourceModule);
	}

	private static void Send_ExpiresAt_WithOffset_IsStoredAsUtc()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var utc = DateTime.UtcNow.AddHours(2);
		var local = DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Local);
		var dto = Dto("Email"); dto.ExpiresAt = local;
		Check.Equal("200 for a local-kind future time", 200, Code(Send(fx.Controller(client), dto)));
		var got = fx.Service.Requests.Single().ExpiresAt!.Value;
		Check.Equal("kind is Utc", DateTimeKind.Utc, got.Kind);
		Check.That("same instant", Math.Abs((got - utc).TotalSeconds) < 1);
		var unspecified = Dto("Email"); unspecified.ExpiresAt = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);
		Send(fx.Controller(client), unspecified);
		var got2 = fx.Service.Requests.Last().ExpiresAt!.Value;
		Check.That("an unspecified time is taken as UTC", got2.Kind == DateTimeKind.Utc && Math.Abs((got2 - utc).TotalSeconds) < 1);
		var none = Dto("Email");
		Send(fx.Controller(client), none);
		Check.That("no expiry stays null", fx.Service.Requests.Last().ExpiresAt == null);
	}

	private static void Send_ExpiresAt_InPast_Is400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
		var r = Send(fx.Controller(client), dto);
		Check.Equal("400", 400, Code(r));
		Check.That("the message says why", ((ObjectResult)r).Value!.ToString()!.Contains("expiresAt must be in the future."));
		var local = Dto("Email"); local.ExpiresAt = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(-3).ToLocalTime(), DateTimeKind.Local);
		Check.Equal("a past local-kind time is 400 too", 400, Code(Send(fx.Controller(client), local)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
	}

	private static void Send_UndefinedPriority_Is400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var dto = Dto("Email"); dto.Priority = (NotificationPriority)7;
		Check.Equal("an undefined priority is 400", 400, Code(Send(fx.Controller(client), dto)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		var high = Dto("Email"); high.Priority = NotificationPriority.High;
		Check.Equal("a defined priority passes", 200, Code(Send(fx.Controller(client), high)));
	}

	private static void Status_RowOfDeletedSameNameClient_Is404()
	{
		using var fx = new Fx();
		var (old, _) = fx.AddClient(c => c.Name = "ifms");
		var oldModule = NotificationsController.SourceModuleFor(old);
		var id = SeedMessage(fx, oldModule, old.Id);
		// The client is deleted: the foreign key sets ClientId to null on its rows (SetNull); the module string stays.
		using (var db = fx.NewDb())
		{
			db.NotificationMessages.Single(m => m.Id == id).ClientId = null;
			db.NotificationApiClients.Remove(db.NotificationApiClients.Single(c => c.Id == old.Id));
			db.SaveChanges();
		}
		var (later, _) = fx.AddClient(c => c.Name = "ifms");
		Check.Equal("a later client with the same name cannot read the old client's row", 404, Code(fx.Controller(later).Status(id, CancellationToken.None).GetAwaiter().GetResult()));
		var legacy = SeedMessage(fx, "ext:ifms");
		Check.Equal("a row stamped with the old name-based module is 404 too", 404, Code(fx.Controller(later).Status(legacy, CancellationToken.None).GetAwaiter().GetResult()));
	}

	private static Guid SeedWithError(Fx fx, NotificationApiClient client, NotificationStatus status, string? code, string? message)
	{
		using var db = fx.NewDb();
		var m = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Email, Recipient = "user@example.com", Title = "t",
			SourceModule = NotificationsController.SourceModuleFor(client), ClientId = client.Id, Status = status, AttemptCount = 1,
			CreatedAt = DateTime.UtcNow, ErrorCode = code, ErrorMessage = message,
		};
		db.NotificationMessages.Add(m);
		db.SaveChanges();
		return m.Id;
	}

	private static NotificationStatusDto StatusOf(Fx fx, NotificationApiClient client, Guid id) =>
		(NotificationStatusDto)((OkObjectResult)fx.Controller(client).Status(id, CancellationToken.None).GetAwaiter().GetResult()).Value!;

	private static void Status_NeverReturnsRawProviderText()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient();
		var raw = "550 5.1.1 <user@example.com>: Recipient address rejected by mx1.mail.example.net (Postfix SMTP banner); Notifications:ChannelEnabled";
		var id = SeedWithError(fx, client, NotificationStatus.Failed, "550", raw);
		var dto = StatusOf(fx, client, id);
		var json = System.Text.Json.JsonSerializer.Serialize(dto);
		Check.Equal("status: the error code is returned as stored", "550", dto.ErrorCode);
		Check.Equal("status: a generic message replaces the stored text", "The message could not be delivered.", dto.ErrorMessage);
		Check.That("status: no email address in the response", !json.Contains("user@example.com"), json);
		Check.That("status: no host name in the response", !json.Contains("mx1.mail.example.net"), json);
		Check.That("status: no provider text or config key in the response", !json.Contains("Postfix") && !json.Contains("rejected") && !json.Contains("ChannelEnabled"), json);
		using var db = fx.NewDb();
		Check.Equal("status: the raw text stays in the database", raw, db.NotificationMessages.Single(m => m.Id == id).ErrorMessage);
	}

	private static void Status_GenericMessage_PerStatus()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => c.RateLimitPerMinute = 1000);
		var expected = new Dictionary<NotificationStatus, string?>
		{
			[NotificationStatus.Failed] = "The message could not be delivered.",
			[NotificationStatus.NotSent] = "The message was not sent after all retries.",
			[NotificationStatus.Skipped] = "The channel is not available.",
			[NotificationStatus.Expired] = "The message expired before it could be sent.",
			[NotificationStatus.Unknown] = "Delivery could not be confirmed. Do not resend automatically.",
			[NotificationStatus.Queued] = null,
			[NotificationStatus.Sending] = null,
			[NotificationStatus.Sent] = null,
			[NotificationStatus.Delivered] = null,
			[NotificationStatus.Read] = null,
		};
		foreach (var (status, message) in expected)
		{
			var id = SeedWithError(fx, client, status, "code-" + status, "raw provider text for " + status);
			var dto = StatusOf(fx, client, id);
			Check.That($"status {status}: message is {(message == null ? "null" : $"'{message}'")}, code as stored",
				dto.ErrorMessage == message && dto.ErrorCode == "code-" + status, $"message <{dto.ErrorMessage}>, code <{dto.ErrorCode}>");
		}
	}

	// ---- attachments at the door ------------------------------------------------------------------

	private static NotificationAttachmentDto Attachment(int bytes) =>
		new() { FileName = "a.bin", ContentType = "application/octet-stream", ContentBase64 = Convert.ToBase64String(new byte[bytes]) };

	private static void Send_AttachmentsTimesRecipients_OverBound_Is400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => c.RateLimitPerMinute = 1000);
		const int nineMb = 9 * 1024 * 1024;
		var over = Dto("Email"); over.EmailAddresses = Enumerable.Range(0, 6).Select(i => $"u{i}@x.com").ToList(); over.Attachments = new() { Attachment(nineMb) };
		var r = Send(fx.Controller(client), over);
		Check.Equal("6 recipients x 9 MB (54 MB) is 400", 400, Code(r));
		Check.That("the message says why", ((ObjectResult)r).Value!.ToString()!.Contains("Attachments can be sent to a small number of listed addresses only."));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		var under = Dto("Email"); under.EmailAddresses = Enumerable.Range(0, 5).Select(i => $"u{i}@x.com").ToList(); under.Attachments = new() { Attachment(nineMb) };
		Check.Equal("5 recipients x 9 MB (45 MB) passes", 200, Code(Send(fx.Controller(client), under)));
		var many = Dto("Email"); many.EmailAddresses = Enumerable.Range(0, 100).Select(i => $"u{i}@x.com").ToList(); many.Attachments = new() { Attachment(1000) };
		Check.Equal("100 recipients x a small attachment passes", 200, Code(Send(fx.Controller(client), many)));
	}

	private static void Send_AttachmentsWithAudience_Is400()
	{
		using var fx = new Fx();
		var (client, _) = fx.AddClient(c => { c.AllowUserTargeting = true; c.FixedAudienceRole = "Admin"; c.RateLimitPerMinute = 1000; });
		var audience = Dto("Email"); audience.Audience = new NotificationAudienceDto { Role = "SMD" }; audience.Attachments = new() { Attachment(10) };
		var r = Send(fx.Controller(client), audience);
		Check.Equal("attachments with an audience: 400", 400, Code(r));
		Check.That("the message says why", ((ObjectResult)r).Value!.ToString()!.Contains("Attachments can be sent to a small number of listed addresses only."));
		var users = Dto("Email"); users.UserIds = new() { "u1" }; users.Attachments = new() { Attachment(10) };
		Check.Equal("attachments with user ids: 400", 400, Code(Send(fx.Controller(client), users)));
		var mine = Dto("Email"); mine.ToMyAudience = true; mine.Attachments = new() { Attachment(10) };
		Check.Equal("attachments to the client's fixed audience: 400", 400, Code(Send(fx.Controller(client), mine)));
		Check.Equal("service not called", 0, fx.Service.Requests.Count);
		var noAttachment = Dto("Email"); noAttachment.Audience = new NotificationAudienceDto { Role = "SMD" };
		Check.Equal("an audience without attachments still passes", 200, Code(Send(fx.Controller(client), noAttachment)));
	}

	// ---- coexistence with JWT and the global farmer filter ----------------------------------------

	private static void Door_OnlyAcceptsNotifyKeyScheme()
	{
		foreach (var name in new[] { nameof(NotificationsController.Send), nameof(NotificationsController.Status) })
		{
			var m = typeof(NotificationsController).GetMethod(name)!;
			var auth = m.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().ToList();
			Check.That($"{name}: [Authorize] names only the NotifyKey scheme", auth.Count == 1 && auth[0].AuthenticationSchemes == NotifyKeys.Scheme);
			Check.That($"{name}: not anonymous", !m.GetCustomAttributes(typeof(AllowAnonymousAttribute), true).Any());
		}
		var limit = typeof(NotificationsController).GetMethod(nameof(NotificationsController.Send))!.GetCustomAttributes(typeof(RequestSizeLimitAttribute), true).Cast<RequestSizeLimitAttribute>().SingleOrDefault();
		var bytes = limit == null ? 0L : (long)(typeof(RequestSizeLimitAttribute).GetField("_bytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(limit) ?? 0L);
		Check.Equal("the send action caps the request body at 16 MB", 16L * 1024 * 1024, bytes);
		var maxEncoded = (long)Math.Ceiling(new NotificationOptions().MaxAttachmentBytes / 3.0) * 4;
		Check.That("the documented attachment maximum, base64-encoded, fits the request limit with room for the rest", maxEncoded + 1024 * 1024 < bytes, $"{maxEncoded} of {bytes}");
		Check.That("the controller itself is not [Authorize]d with the default (JWT) scheme", !typeof(NotificationsController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Any());
	}

	private static void FarmerFilter_LetsNotifyKeyPrincipalThrough()
	{
		var filter = new FarmerDenyByDefaultFilter(NullLogger<FarmerDenyByDefaultFilter>.Instance);
		var http = new DefaultHttpContext { User = Principal(7) };
		var ctx = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());
		filter.OnAuthorization(ctx);
		Check.That("a NotifyKey principal passes the farmer deny-by-default filter", ctx.Result == null);

		var farmer = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, nameof(AppRole.Farmer)) }, "Bearer")) };
		var fctx = new AuthorizationFilterContext(new ActionContext(farmer, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());
		filter.OnAuthorization(fctx);
		Check.That("a farmer JWT is still refused on the notification endpoints (no [FarmerAccess])", fctx.Result != null);
	}
}
