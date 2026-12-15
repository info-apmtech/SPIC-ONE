using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Channels.WebPush;
using SPIC.Notifications.Channels.Windows;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;
using SpicAPI.Notifications;

namespace SPIC.RegressionHarness;

/// <summary>
/// Device registration (where the apps register and remove push tokens): own devices only, the user id always from the token,
/// one token never active for two users, the token never returned. The controller is built directly over an InMemory
/// <see cref="AppDbContext"/>; no database is touched.
/// </summary>
internal static class NotificationDeviceTests
{
	public static void Run()
	{
		Console.WriteLine("Notification device registration");

		Device_Register_New_Creates();
		Device_Register_SameTokenSameUser_UpdatesLastSeen_OneRow();
		Device_Register_SameTokenOtherUser_MovesDevice();
		Device_Register_ReactivatesDeactivated();
		Device_Register_BadPlatformOrEmptyOrHugeToken_400();
		Device_Register_NoSignedInUser_401();
		Device_List_OnlyOwnActive_AndNoTokenInDto();
		Device_Delete_OtherUsers_404();
		Device_Delete_Own_Deactivates();
		Device_Actions_AreFarmerAccessAndAuthorized();
		Register_RejectsForeignWebPushEndpoint();
		Register_RejectsMalformedTokensPerPlatform();
		Register_HonoursConfiguredHosts();
		PublicKey_404_WhenOffOrUnconfigured();
		PublicKey_ReturnsKey_WhenEnabledAndConfigured();
		PublicKey_IsAnonymousAndDoesNotCollideWithStatusRoute();
		RegisterDevice_EleventhDevice_DeactivatesOldest();
		RegisterDevice_ExistingToken_DoesNotTriggerCap();
	}

	/// <summary>Registers <paramref name="count"/> tokens for <paramref name="user"/>, then spreads their LastSeenAt (token 0 oldest).</summary>
	private static void RegisterMany(Fx fx, string user, int count, string prefix = "tok")
	{
		for (var i = 0; i < count; i++) Register(fx.As(user), Reg($"{prefix}-{i}"));
		using var db = fx.NewDb();
		foreach (var d in db.NotificationDevices.Where(d => d.UserId == user).ToList())
			d.LastSeenAt = DateTime.UtcNow.AddDays(-30 + TokenIndex(d.TokenHash, prefix, count));
		db.SaveChanges();
	}

	private static int TokenIndex(string hash, string prefix, int count) =>
		Enumerable.Range(0, count).First(i => Sha256Hex($"{prefix}-{i}") == hash);

	private static void RegisterDevice_EleventhDevice_DeactivatesOldest()
	{
		Check.Equal("device cap is 10 active devices per user", 10, NotificationsController.MaxActiveDevicesPerUser);
		var fx = new Fx();
		RegisterMany(fx, "u1", 10);
		Register(fx.As("u2"), Reg("other-user"));
		using (var db = fx.NewDb())
		{
			// The oldest by LastSeenAt is token 3, not the first registered (and not the lowest id).
			var t3 = db.NotificationDevices.Single(d => d.TokenHash == Sha256Hex("tok-3"));
			t3.LastSeenAt = DateTime.UtcNow.AddDays(-90);
			db.SaveChanges();
		}
		var r = Register(fx.As("u1"), Reg("tok-new"));
		Check.Equal("11th device: 200", 200, Code(r));
		using var check = fx.NewDb();
		var mine = check.NotificationDevices.Where(d => d.UserId == "u1").ToList();
		Check.Equal("11th device: 11 rows kept", 11, mine.Count);
		Check.Equal("11th device: still 10 active", 10, mine.Count(d => d.IsActive));
		var oldest = mine.Single(d => d.TokenHash == Sha256Hex("tok-3"));
		Check.That("11th device: the oldest by LastSeenAt is deactivated with reason 'limit'",
			!oldest.IsActive && oldest.DeactivatedReason == "limit" && oldest.DeactivatedAt > DateTime.UtcNow.AddMinutes(-1));
		Check.That("11th device: the new device is active", mine.Single(d => d.TokenHash == Sha256Hex("tok-new")).IsActive);
		Check.That("11th device: every other device is still active", mine.Where(d => d.TokenHash != Sha256Hex("tok-3")).All(d => d.IsActive));
		Check.That("11th device: another user's device is untouched", check.NotificationDevices.Single(d => d.UserId == "u2").IsActive);
	}

	private static void RegisterDevice_ExistingToken_DoesNotTriggerCap()
	{
		var fx = new Fx();
		RegisterMany(fx, "u1", 10);
		Check.Equal("existing token: 200", 200, Code(Register(fx.As("u1"), Reg("tok-5"))));
		using (var db = fx.NewDb())
		{
			Check.That("existing token: all 10 still active, nothing deactivated",
				db.NotificationDevices.Count(d => d.UserId == "u1" && d.IsActive) == 10 && db.NotificationDevices.All(d => d.DeactivatedReason == null));
			var t0 = db.NotificationDevices.Single(d => d.TokenHash == Sha256Hex("tok-0"));
			t0.IsActive = false; t0.DeactivatedAt = DateTime.UtcNow; t0.DeactivatedReason = "user";
			db.SaveChanges();
		}
		// Reactivating a known token is a re-registration too: it never deactivates another device.
		Register(fx.As("u1"), Reg("tok-0"));
		using (var db = fx.NewDb())
			Check.That("reactivated existing token: no other device deactivated", db.NotificationDevices.Count(d => d.UserId == "u1" && d.IsActive) == 10
				&& db.NotificationDevices.Count(d => d.DeactivatedReason == "limit") == 0);
	}

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class NoService : INotificationService
	{
		public Task<NotificationReceipt> EnqueueAsync(NotificationRequest request, AppDbContext? db = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("Device endpoints never enqueue.");
		public Task<NotificationSendResult> SendNowAsync(NotificationRequest request, string? secretText = null, CancellationToken ct = default) =>
			throw new InvalidOperationException("Device endpoints never send.");
	}

	private sealed class Fx
	{
		private readonly string _dbName = Guid.NewGuid().ToString();

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public NotificationOptions Notify { get; } = new();
		public WebPushOptions WebPush { get; } = new();
		public WindowsPushOptions Windows { get; } = new();

		public NotificationsController As(string? userId)
		{
			var http = new DefaultHttpContext();
			http.User = userId == null
				? new ClaimsPrincipal(new ClaimsIdentity())
				: new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }, "Test"));
			return new NotificationsController(new NoService(), NewDb(), new NotifyRateLimiter(), new Monitor<NotificationOptions>(Notify),
				new Monitor<WebPushOptions>(WebPush), new Monitor<WindowsPushOptions>(Windows))
			{
				ControllerContext = new ControllerContext { HttpContext = http },
			};
		}
	}

	private static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

	private static int? Code(IActionResult r) => (r as IStatusCodeActionResult)?.StatusCode;

	private static RegisterDeviceDto Reg(string token, string platform = "Android", string? version = "1.0", string? name = "Pixel") =>
		new() { Platform = platform, Token = token, AppVersion = version, DeviceName = name };

	private static IActionResult Register(NotificationsController c, RegisterDeviceDto? dto) => c.RegisterDevice(dto, CancellationToken.None).GetAwaiter().GetResult();
	private static IActionResult List(NotificationsController c) => c.ListDevices(CancellationToken.None).GetAwaiter().GetResult();
	private static IActionResult Delete(NotificationsController c, int id) => c.DeleteDevice(id, CancellationToken.None).GetAwaiter().GetResult();

	private static void Device_Register_New_Creates()
	{
		var fx = new Fx();
		var r = Register(fx.As("u1"), Reg("tok-1", "Android", "2.3", "Pixel 8"));
		var dto = (r as OkObjectResult)?.Value as DeviceDto;
		Check.That("register: 200 with a DeviceDto", Code(r) == 200 && dto != null);
		using var db = fx.NewDb();
		var row = db.NotificationDevices.Single();
		Check.Equal("register: owner is the token's user", "u1", row.UserId);
		Check.Equal("register: platform parsed", NotificationDevicePlatform.Android, row.Platform);
		Check.Equal("register: token hash is SHA-256 hex", Sha256Hex("tok-1"), row.TokenHash);
		Check.Equal("register: app version", "2.3", row.AppVersion);
		Check.Equal("register: device name", "Pixel 8", row.DeviceName);
		Check.That("register: active, created and last seen set (UTC)", row.IsActive && row.CreatedAt > DateTime.UtcNow.AddMinutes(-1) && row.LastSeenAt > DateTime.UtcNow.AddMinutes(-1));
		Check.Equal("register: dto id is the row id", row.Id, dto!.Id);
		Check.Equal("register: dto platform name", "Android", dto.Platform);
	}

	private static void Device_Register_SameTokenSameUser_UpdatesLastSeen_OneRow()
	{
		var fx = new Fx();
		Register(fx.As("u1"), Reg("tok-1", "Android", "1.0", "Old"));
		using (var db = fx.NewDb())
		{
			var row = db.NotificationDevices.Single();
			row.LastSeenAt = DateTime.UtcNow.AddDays(-5);
			db.SaveChanges();
		}
		Register(fx.As("u1"), Reg("tok-1", "Android", "1.1", "New"));
		using var check = fx.NewDb();
		var rows = check.NotificationDevices.ToList();
		Check.Equal("same user, same token: one row", 1, rows.Count);
		Check.That("same user, same token: last seen refreshed", rows[0].LastSeenAt > DateTime.UtcNow.AddMinutes(-1));
		Check.Equal("same user, same token: app version updated", "1.1", rows[0].AppVersion);
		Check.Equal("same user, same token: name updated", "New", rows[0].DeviceName);
	}

	private static void Device_Register_SameTokenOtherUser_MovesDevice()
	{
		var fx = new Fx();
		Register(fx.As("u1"), Reg("tok-1"));
		Register(fx.As("u2"), Reg("tok-1"));
		using var db = fx.NewDb();
		var rows = db.NotificationDevices.ToList();
		Check.Equal("token moved: still one row", 1, rows.Count);
		Check.Equal("token moved: now owned by the new user", "u2", rows[0].UserId);
		Check.That("token moved: active for exactly one user", rows.Count(d => d.IsActive) == 1);
		Check.Equal("token moved: old user lists nothing", 0, Listed(fx, "u1").Count);
		Check.Equal("token moved: new user lists it", 1, Listed(fx, "u2").Count);
	}

	private static List<DeviceDto> Listed(Fx fx, string user) =>
		((List<DeviceDto>)((OkObjectResult)List(fx.As(user))).Value!);

	private static void Device_Register_ReactivatesDeactivated()
	{
		var fx = new Fx();
		Register(fx.As("u1"), Reg("tok-1"));
		int id;
		using (var db = fx.NewDb())
		{
			var row = db.NotificationDevices.Single();
			id = row.Id;
			row.IsActive = false; row.DeactivatedAt = DateTime.UtcNow; row.DeactivatedReason = "provider rejected";
			db.SaveChanges();
		}
		Register(fx.As("u1"), Reg("tok-1"));
		using var check = fx.NewDb();
		var back = check.NotificationDevices.Single();
		Check.Equal("reactivated: same row", id, back.Id);
		Check.That("reactivated: active again, deactivation fields cleared", back.IsActive && back.DeactivatedAt == null && back.DeactivatedReason == null);
	}

	private static void Device_Register_BadPlatformOrEmptyOrHugeToken_400()
	{
		var fx = new Fx();
		var c = fx.As("u1");
		Check.Equal("unknown platform: 400", 400, Code(Register(c, Reg("t", "Symbian"))));
		Check.Equal("numeric platform: 400", 400, Code(Register(c, Reg("t", "99"))));
		Check.Equal("empty platform: 400", 400, Code(Register(c, Reg("t", ""))));
		Check.Equal("empty token: 400", 400, Code(Register(c, Reg(""))));
		Check.Equal("blank token: 400", 400, Code(Register(c, Reg("   "))));
		Check.Equal("null body: 400", 400, Code(Register(c, null)));
		Check.Equal("8193-character token: 400", 400, Code(Register(c, Reg(new string('a', 8193)))));
		Check.Equal("4097-character Android token: 400 (not a valid FCM token)", 400, Code(Register(c, Reg(new string('a', 4097)))));
		Check.Equal("4096-character Android token: accepted", 200, Code(Register(c, Reg(new string('b', 4096)))));
		Check.Equal("over-long app version: 400", 400, Code(Register(c, Reg("t2", "Android", new string('v', 51)))));
		Check.Equal("over-long device name: 400", 400, Code(Register(c, Reg("t3", "Android", "1", new string('n', 201)))));
		using var db = fx.NewDb();
		Check.Equal("rejected requests stored nothing (only the valid 4096 one)", 1, db.NotificationDevices.Count());
	}

	private static void Device_Register_NoSignedInUser_401()
	{
		var fx = new Fx();
		Check.Equal("register without a user id: 401", 401, Code(Register(fx.As(null), Reg("t"))));
		Check.Equal("list without a user id: 401", 401, Code(List(fx.As(null))));
		Check.Equal("delete without a user id: 401", 401, Code(Delete(fx.As(null), 1)));
		using var db = fx.NewDb();
		Check.Equal("nothing stored", 0, db.NotificationDevices.Count());
	}

	private static void Device_List_OnlyOwnActive_AndNoTokenInDto()
	{
		var fx = new Fx();
		Register(fx.As("u1"), Reg("a", "Android"));
		Register(fx.As("u1"), Reg(IosToken, "iOS"));
		Register(fx.As("u1"), Reg(WebToken, "Web"));
		Register(fx.As("u2"), Reg(WindowsToken, "Windows"));
		using (var db = fx.NewDb())
		{
			var c = db.NotificationDevices.Single(d => d.TokenHash == Sha256Hex(WebToken));
			c.IsActive = false;
			db.SaveChanges();
		}
		var list = Listed(fx, "u1");
		Check.Equal("list: own active devices only", 2, list.Count);
		Check.That("list: platforms are the caller's", list.Select(d => d.Platform).OrderBy(x => x).SequenceEqual(new[] { "Android", "iOS" }));
		var props = typeof(DeviceDto).GetProperties().Select(p => p.Name).ToList();
		Check.That("DeviceDto has no Token / TokenHash property", !props.Any(n => n.Contains("Token", StringComparison.OrdinalIgnoreCase)));
		Check.That("DeviceDto is exactly Id, Platform, DeviceName, LastSeenAt", props.OrderBy(x => x).SequenceEqual(new[] { "DeviceName", "Id", "LastSeenAt", "Platform" }));
		var json = System.Text.Json.JsonSerializer.Serialize(list);
		Check.That("list json carries no token text", !json.Contains("\"a\"") && !json.Contains(Sha256Hex("a")));
	}

	private static readonly string IosToken = new string('a', 32) + new string('b', 32);
	private const string WindowsToken = "https://db5.notify.windows.com/?token=AwYAAAA";
	private static readonly string WebToken = WebSubscription("https://fcm.googleapis.com/fcm/send/abc");

	private static string WebSubscription(string endpoint)
	{
		using var key = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
		var q = key.ExportParameters(false).Q;
		var point = new byte[65];
		point[0] = 0x04;
		q.X!.CopyTo(point, 1);
		q.Y!.CopyTo(point, 33);
		return System.Text.Json.JsonSerializer.Serialize(new { endpoint, keys = new { p256dh = PushContent.Base64Url(point), auth = PushContent.Base64Url(new byte[16]) } });
	}

	private static void Register_RejectsForeignWebPushEndpoint()
	{
		var fx = new Fx();
		var r = Register(fx.As("u1"), Reg(WebSubscription("https://evil.example/x"), "Web"));
		Check.Equal("foreign web push endpoint: 400", 400, Code(r));
		var text = System.Text.Json.JsonSerializer.Serialize((r as ObjectResult)?.Value);
		Check.That("the 400 names the fixed text and never echoes the token", text.Contains("Token is not a valid push token for this platform.") && !text.Contains("evil.example"));
		using (var db = fx.NewDb())
			Check.Equal("foreign web push endpoint: nothing stored", 0, db.NotificationDevices.Count());
		Check.Equal("a valid subscription: 200", 200, Code(Register(fx.As("u1"), Reg(WebToken, "Web"))));
		using var check = fx.NewDb();
		Check.Equal("a valid subscription: stored", 1, check.NotificationDevices.Count());
	}

	private static void Register_RejectsMalformedTokensPerPlatform()
	{
		var fx = new Fx();
		var c = fx.As("u1");
		Check.Equal("iOS non-hex token: 400", 400, Code(Register(c, Reg("not-hex-at-all", "iOS"))));
		Check.Equal("MacCatalyst non-hex token: 400", 400, Code(Register(c, Reg("zz" + IosToken, "MacCatalyst"))));
		Check.Equal("Windows non-URI token: 400", 400, Code(Register(c, Reg("just a string", "Windows"))));
		Check.Equal("Windows non-WNS URI: 400", 400, Code(Register(c, Reg("https://evil.example/?token=x", "Windows"))));
		Check.Equal("Android token with a trailing newline: 400", 400, Code(Register(c, Reg("abc:DEF\n", "Android"))));
		Check.Equal("Web token that is not JSON: 400", 400, Code(Register(c, Reg("https://fcm.googleapis.com/fcm/send/abc", "Web"))));
		using (var db = fx.NewDb())
			Check.Equal("malformed tokens: nothing stored", 0, db.NotificationDevices.Count());
		Check.Equal("valid iOS token: 200", 200, Code(Register(c, Reg(IosToken, "iOS"))));
		Check.Equal("valid Windows channel URI: 200", 200, Code(Register(c, Reg(WindowsToken, "Windows"))));
		Check.Equal("valid Android token: 200", 200, Code(Register(c, Reg("abc:DEF_123-x", "Android"))));
	}

	private static void Register_HonoursConfiguredHosts()
	{
		var fx = new Fx();
		var custom = WebSubscription("https://push.partner.example/v1/abc");
		Check.Equal("configured-out host is refused first", 400, Code(Register(fx.As("u1"), Reg(custom, "Web"))));
		fx.WebPush.AllowedEndpointHosts.Add("push.partner.example");
		Check.Equal("an AllowedEndpointHosts entry is accepted", 200, Code(Register(fx.As("u1"), Reg(custom, "Web"))));
		var wns = "https://wns.partner.example/?token=x";
		Check.Equal("unlisted WNS host is refused first", 400, Code(Register(fx.As("u1"), Reg(wns, "Windows"))));
		fx.Windows.AllowedHostSuffixes.Add(".partner.example");
		Check.Equal("an AllowedHostSuffixes entry is accepted", 200, Code(Register(fx.As("u1"), Reg(wns, "Windows"))));
	}

	private static string FakeVapidKeys(out string privateKey)
	{
		using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
		var p = key.ExportParameters(true);
		var point = new byte[65];
		point[0] = 0x04;
		p.Q.X!.CopyTo(point, 1);
		p.Q.Y!.CopyTo(point, 33);
		privateKey = PushContent.Base64Url(p.D!);
		return PushContent.Base64Url(point);
	}

	private static void PublicKey_404_WhenOffOrUnconfigured()
	{
		var fx = new Fx();
		Check.Equal("channel off (default), nothing configured: 404", 404, Code(fx.As(null).GetWebPushPublicKey()));
		fx.WebPush.PublicKey = FakeVapidKeys(out var priv);
		fx.WebPush.PrivateKey = priv;
		fx.WebPush.Subject = "mailto:ops@example.invalid";
		Check.Equal("fully configured but the channel is off: 404", 404, Code(fx.As(null).GetWebPushPublicKey()));
		fx.Notify.ChannelEnabled["WebPush"] = true;
		fx.WebPush.PrivateKey = null;
		Check.Equal("channel on but the private key missing: 404", 404, Code(fx.As(null).GetWebPushPublicKey()));
	}

	private static void PublicKey_ReturnsKey_WhenEnabledAndConfigured()
	{
		var fx = new Fx();
		var pub = FakeVapidKeys(out var priv);
		fx.WebPush.PublicKey = pub; fx.WebPush.PrivateKey = priv; fx.WebPush.Subject = "mailto:ops@example.invalid";
		fx.Notify.ChannelEnabled["WebPush"] = true;
		var r = fx.As(null).GetWebPushPublicKey();
		Check.Equal("enabled and configured: 200", 200, Code(r));
		var json = System.Text.Json.JsonSerializer.Serialize((r as OkObjectResult)?.Value);
		Check.Equal("body is exactly { publicKey }", "{\"publicKey\":\"" + pub + "\"}", json);
		Check.That("the private key is never in the body", !json.Contains(priv));
	}

	private static void PublicKey_IsAnonymousAndDoesNotCollideWithStatusRoute()
	{
		var m = typeof(NotificationsController).GetMethod(nameof(NotificationsController.GetWebPushPublicKey))!;
		Check.That("public key: [AllowAnonymous]", m.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>() != null);
		Check.That("public key: no [Authorize]", m.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>() == null);
		var route = m.GetCustomAttribute<Microsoft.AspNetCore.Mvc.HttpGetAttribute>();
		Check.Equal("public key route", "webpush/public-key", route?.Template);
		var status = typeof(NotificationsController).GetMethods().Select(x => x.GetCustomAttribute<Microsoft.AspNetCore.Mvc.HttpGetAttribute>())
			.Single(a => a?.Template != null && a.Template.StartsWith("{id", StringComparison.Ordinal));
		Check.Equal("the status route keeps its guid constraint (so 'webpush' never binds to it)", "{id:guid}", status!.Template);
	}

	private static void Device_Delete_OtherUsers_404()
	{
		var fx = new Fx();
		Register(fx.As("u1"), Reg("tok-1"));
		int id;
		using (var db = fx.NewDb()) id = db.NotificationDevices.Single().Id;
		Check.Equal("delete another user's device: 404", 404, Code(Delete(fx.As("u2"), id)));
		Check.Equal("delete a missing device: 404", 404, Code(Delete(fx.As("u1"), id + 100)));
		using var check = fx.NewDb();
		Check.That("the other user's device is untouched", check.NotificationDevices.Single().IsActive);
	}

	private static void Device_Delete_Own_Deactivates()
	{
		var fx = new Fx();
		Register(fx.As("u1"), Reg("tok-1"));
		int id;
		using (var db = fx.NewDb()) id = db.NotificationDevices.Single().Id;
		Check.Equal("delete own: 204", 204, Code(Delete(fx.As("u1"), id)));
		using (var check = fx.NewDb())
		{
			var row = check.NotificationDevices.Single();
			Check.That("delete own: row kept but inactive", !row.IsActive);
			Check.Equal("delete own: reason is user", "user", row.DeactivatedReason);
			Check.That("delete own: deactivated time set", row.DeactivatedAt != null);
		}
		Check.Equal("deleted device is no longer listed", 0, Listed(fx, "u1").Count);
		Check.Equal("deleting it again is still fine (idempotent)", 204, Code(Delete(fx.As("u1"), id)));
	}

	private static void Device_Actions_AreFarmerAccessAndAuthorized()
	{
		foreach (var name in new[] { nameof(NotificationsController.RegisterDevice), nameof(NotificationsController.ListDevices), nameof(NotificationsController.DeleteDevice) })
		{
			var m = typeof(NotificationsController).GetMethod(name)!;
			Check.That($"{name}: [FarmerAccess]", m.GetCustomAttribute<FarmerAccessAttribute>() != null);
			var auth = m.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>();
			Check.That($"{name}: [Authorize] on the default scheme (not the API key)", auth != null && string.IsNullOrEmpty(auth.AuthenticationSchemes));
		}
	}
}
