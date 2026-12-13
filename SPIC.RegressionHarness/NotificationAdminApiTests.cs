using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;
using SpicAPI.Controllers;
using SpicAPI.Notifications;

namespace SPIC.RegressionHarness;

/// <summary>
/// The notification admin API (plan 3, task 4): the controller's door (JWT only, Admin / designation, never a Farmer or an
/// outside key), API clients (key shown once, validation, disable / enable / rotate / delete), devices (no token, deactivate)
/// and channel health (no configuration value). Controller built directly over an InMemory database.
/// </summary>
internal static class NotificationAdminApiTests
{
	private const string SecretValue = "SECRET-TEST-VALUE-9f3a";

	public static void Run()
	{
		Console.WriteLine("Notification admin API (controller, clients, devices, health)");

		Auth_JwtSchemeOnly();
		Auth_FarmerAndKeyRefused();
		Auth_AdminAllowed();
		Messages_ResendRoutesAndMissingRow();
		Clients_KeyShownOnce();
		Clients_EditValidation();
		Clients_DisableEnableDelete();
		Clients_MissingRows404();
		Devices_NoTokenAndDeactivate();
		Devices_FilterAndOrder();
		Health_NoSecrets();
		ChannelMap_RoundTrip();
	}

	// ---- fixture ----------------------------------------------------------------------------------

	private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
	{
		public T CurrentValue { get; } = value;
		public T Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<T, string?> listener) => null;
	}

	private sealed class FakeChannel(NotificationChannelKind kind, bool configured, bool throws = false) : INotificationChannel
	{
		public NotificationChannelKind Kind { get; } = kind;
		public bool IsConfigured => throws ? throw new InvalidOperationException("boom " + SecretValue) : configured;
		public bool ResendAfterCrash => true;
		public string Secret => SecretValue; // a configuration value the health DTO must never copy
		public Task<ChannelSendResult> SendAsync(NotificationDelivery delivery, CancellationToken ct) => throw new NotSupportedException();
	}

	private sealed class Fx
	{
		private readonly string _dbName = Guid.NewGuid().ToString();
		public NotificationOptions Options = new();
		public INotificationChannel[] Channels = Array.Empty<INotificationChannel>();

		public AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName)
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

		public NotificationAdminController Controller(ClaimsPrincipal user, AppDbContext? db = null)
		{
			db ??= NewDb();
			var service = new NotificationAdminService(db, new Monitor<NotificationOptions>(Options), Channels, NullLogger<NotificationAdminService>.Instance);
			var http = new DefaultHttpContext { User = user };
			return new NotificationAdminController(new NotificationAdminAccess(db), service)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
			};
		}

		public T Query<T>(Func<AppDbContext, T> f) { using var db = NewDb(); return f(db); }

		public void Seed(Action<AppDbContext> add) { using var db = NewDb(); add(db); db.SaveChanges(); }
	}

	private static ClaimsPrincipal Admin() => Principal("Bearer", "admin-1", "Admin One", "Admin");
	private static ClaimsPrincipal Farmer() => Principal("Bearer", "farmer-1", "Farmer One", "Farmer");

	private static ClaimsPrincipal Principal(string authType, string id, string name, string role) =>
		new(new ClaimsIdentity(new[]
		{
			new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role),
		}, authType));

	private static int? Code(IActionResult r) => (r as IStatusCodeActionResult)?.StatusCode;

	private static object? Body(IActionResult r) => (r as ObjectResult)?.Value;

	private static string Json(object? o) => JsonSerializer.Serialize(o);

	private static NotificationAdminClientEditDto Edit(Action<NotificationAdminClientEditDto>? tweak = null)
	{
		var e = new NotificationAdminClientEditDto
		{
			Name = "Weather Co", AllowedChannels = new[] { NotificationChannelKind.Email, NotificationChannelKind.Sms },
			AllowUserTargeting = false, RateLimitPerMinute = 60,
		};
		tweak?.Invoke(e);
		return e;
	}

	private static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();

	private static NotificationAdminClientKeyDto CreateClient(Fx fx, NotificationAdminClientEditDto? edit = null)
	{
		var r = Wait(fx.Controller(Admin()).CreateClient(edit ?? Edit(), CancellationToken.None));
		return (NotificationAdminClientKeyDto)Body(r)!;
	}

	// ---- auth -------------------------------------------------------------------------------------

	private static void Auth_JwtSchemeOnly()
	{
		var type = typeof(NotificationAdminController);
		var auth = type.GetCustomAttribute<AuthorizeAttribute>();
		Check.Equal("Auth_JwtSchemeOnly: class authorizes the JWT scheme only", JwtBearerDefaults.AuthenticationScheme, auth?.AuthenticationSchemes);
		Check.Equal("Auth_JwtSchemeOnly: route", "api/NotificationAdmin", type.GetCustomAttribute<RouteAttribute>()?.Template);
		Check.That("Auth_JwtSchemeOnly: class is not anonymous", type.GetCustomAttribute<AllowAnonymousAttribute>() == null);

		var actions = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName).ToList();
		Check.That("Auth_JwtSchemeOnly: the controller has actions", actions.Count == 17, $"{actions.Count}");
		foreach (var m in actions)
		{
			Check.That($"Auth_JwtSchemeOnly: {m.Name} is not anonymous", m.GetCustomAttribute<AllowAnonymousAttribute>() == null);
			Check.That($"Auth_JwtSchemeOnly: {m.Name} adds no other scheme", m.GetCustomAttributes<AuthorizeAttribute>().All(a => a.AuthenticationSchemes == JwtBearerDefaults.AuthenticationScheme));
			Check.That($"Auth_JwtSchemeOnly: {m.Name} is a routed action", m.GetCustomAttributes().OfType<HttpMethodAttribute>().Any());
		}
	}

	private static void Auth_FarmerAndKeyRefused()
	{
		var fx = new Fx();
		var id = Guid.NewGuid();
		var who = new (string Name, ClaimsPrincipal User)[]
		{
			("Farmer", Farmer()),
			("NotifyKey Admin", Principal(NotifyKeys.Scheme, "admin-1", "Admin One", "Admin")),
			("no identity", new ClaimsPrincipal(new ClaimsIdentity())),
		};
		foreach (var (name, user) in who)
		{
			var c = fx.Controller(user);
			var results = new (string, IActionResult)[]
			{
				("list", Wait(c.Messages(new NotificationAdminQuery(), CancellationToken.None))),
				("counts", Wait(c.MessageCounts(new NotificationAdminQuery(), CancellationToken.None))),
				("modules", Wait(c.MessageModules(CancellationToken.None))),
				("detail", Wait(c.MessageDetail(id, CancellationToken.None))),
				("resend", Wait(c.Resend(id, new NotificationAdminActionRequest(), CancellationToken.None))),
				("mark-sent", Wait(c.MarkSent(id, CancellationToken.None))),
				("cancel", Wait(c.Cancel(id, CancellationToken.None))),
				("clients", Wait(c.Clients(CancellationToken.None))),
				("create client", Wait(c.CreateClient(Edit(), CancellationToken.None))),
				("update client", Wait(c.UpdateClient(1, Edit(), CancellationToken.None))),
				("enable client", Wait(c.EnableClient(1, CancellationToken.None))),
				("disable client", Wait(c.DisableClient(1, CancellationToken.None))),
				("rotate key", Wait(c.RotateClientKey(1, CancellationToken.None))),
				("delete client", Wait(c.DeleteClient(1, CancellationToken.None))),
				("devices", Wait(c.Devices(new NotificationAdminDeviceQuery(), CancellationToken.None))),
				("deactivate device", Wait(c.DeactivateDevice(1, CancellationToken.None))),
				("health", Wait(c.Health(CancellationToken.None))),
			};
			foreach (var (action, r) in results)
				Check.Equal($"Auth_FarmerAndKeyRefused: {name} -> 403 on {action}", 403, Code(r));
			var body = Json(Body(results[0].Item2));
			Check.That($"Auth_FarmerAndKeyRefused: {name} gets the standard refusal", body.Contains("You are not authorized to manage notifications.") && body.Contains("\"success\":false"), body);
		}
		Check.Equal("Auth_FarmerAndKeyRefused: nothing was written", 0, fx.Query(db => db.NotificationAdminActions.Count() + db.NotificationApiClients.Count()));
	}

	private static void Auth_AdminAllowed()
	{
		var fx = new Fx();
		var c = fx.Controller(Admin());
		Check.Equal("Auth_AdminAllowed: list", 200, Code(Wait(c.Messages(new NotificationAdminQuery(), CancellationToken.None))));
		Check.Equal("Auth_AdminAllowed: health", 200, Code(Wait(c.Health(CancellationToken.None))));
		Check.Equal("Auth_AdminAllowed: modules", 200, Code(Wait(c.MessageModules(CancellationToken.None))));
		Check.Equal("Auth_AdminAllowed: missing message detail", 404, Code(Wait(c.MessageDetail(Guid.NewGuid(), CancellationToken.None))));
	}

	// ---- messages ---------------------------------------------------------------------------------

	private static void Messages_ResendRoutesAndMissingRow()
	{
		var fx = new Fx();
		NotificationMessage Row(NotificationStatus s) => new()
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Email, Recipient = "a@x.in", Title = "Hello", Body = "Body", SourceModule = "Test",
			Status = s, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow, AttemptCount = 3,
		};
		var failed = Row(NotificationStatus.Failed);
		var unknown = Row(NotificationStatus.Unknown);
		var unknown2 = Row(NotificationStatus.Unknown);
		fx.Seed(db => db.NotificationMessages.AddRange(failed, unknown, unknown2));

		Check.Equal("Resend: missing row -> 404", 404, Code(Wait(fx.Controller(Admin()).Resend(Guid.NewGuid(), new NotificationAdminActionRequest(), CancellationToken.None))));
		Check.Equal("Resend: Failed row -> 200", 200, Code(Wait(fx.Controller(Admin()).Resend(failed.Id, null, CancellationToken.None))));
		Check.Equal("Resend: Failed row is Queued", NotificationStatus.Queued, fx.Query(db => db.NotificationMessages.Single(m => m.Id == failed.Id).Status));
		Check.Equal("Resend: Unknown without confirmation -> 400", 400, Code(Wait(fx.Controller(Admin()).Resend(unknown.Id, new NotificationAdminActionRequest(), CancellationToken.None))));
		Check.Equal("Resend: Unknown with confirmation -> 200", 200, Code(Wait(fx.Controller(Admin()).Resend(unknown.Id, new NotificationAdminActionRequest { ConfirmDuplicate = true }, CancellationToken.None))));
		Check.Equal("Resend: Unknown row audited as ResendUnknown", 1, fx.Query(db => db.NotificationAdminActions.Count(a => a.Action == "ResendUnknown" && a.TargetId == unknown.Id.ToString("D"))));
		Check.Equal("Resend: audit carries the admin", "Admin One", fx.Query(db => db.NotificationAdminActions.First(a => a.Action == "Resend").UserName));
		Check.Equal("Resend: a Queued row cannot be resent -> 409", 409, Code(Wait(fx.Controller(Admin()).Resend(failed.Id, null, CancellationToken.None))));
		Check.Equal("MarkSent: Unknown row -> 200", 200, Code(Wait(fx.Controller(Admin()).MarkSent(unknown2.Id, CancellationToken.None))));
		Check.Equal("MarkSent: Sent row -> 409", 409, Code(Wait(fx.Controller(Admin()).MarkSent(unknown2.Id, CancellationToken.None))));
		Check.Equal("Cancel: Queued row -> 200", 200, Code(Wait(fx.Controller(Admin()).Cancel(failed.Id, CancellationToken.None))));
		Check.Equal("Cancel: missing -> 404", 404, Code(Wait(fx.Controller(Admin()).Cancel(Guid.NewGuid(), CancellationToken.None))));
	}

	// ---- clients ----------------------------------------------------------------------------------

	private static void Clients_KeyShownOnce()
	{
		var fx = new Fx();
		var c = fx.Controller(Admin());
		var createResult = Wait(c.CreateClient(Edit(), CancellationToken.None));
		Check.Equal("Clients_KeyShownOnce: create -> 200", 200, Code(createResult));
		Check.Equal("Clients_KeyShownOnce: create is no-store", "no-store", c.Response.Headers.CacheControl.ToString());
		var created = (NotificationAdminClientKeyDto)Body(createResult)!;
		Check.That("Clients_KeyShownOnce: key starts ntf_", created.Key.StartsWith("ntf_", StringComparison.Ordinal));
		Check.That("Clients_KeyShownOnce: notice text", created.Notice == "Copy this key now. It is not stored and will not be shown again.");
		Check.That("Clients_KeyShownOnce: client is active", created.Client.IsActive && created.Client.KeyPrefix == created.Key[..8]);

		var stored = fx.Query(db => db.NotificationApiClients.Single());
		Check.Equal("Clients_KeyShownOnce: stored hash is the key's hash", NotifyKeys.Hash(created.Key), stored.KeyHash);
		Check.That("Clients_KeyShownOnce: no stored column holds the plain key",
			new[] { stored.Name, stored.KeyHash, stored.KeyPrefix, stored.FixedAudienceRole, stored.FixedAudiencePermission }.All(v => v != created.Key));
		Check.That("Clients_KeyShownOnce: stored prefix is 8 characters", stored.KeyPrefix == created.Key[..8]);

		var listResult = Wait(fx.Controller(Admin()).Clients(CancellationToken.None));
		var listJson = Json(Body(listResult));
		Check.That("Clients_KeyShownOnce: list has the client", listJson.Contains("Weather Co"));
		Check.That("Clients_KeyShownOnce: list holds neither key nor hash", !listJson.Contains(created.Key) && !listJson.Contains(stored.KeyHash) && !listJson.Contains("KeyHash", StringComparison.OrdinalIgnoreCase));

		var rotateCtl = fx.Controller(Admin());
		var rotateResult = Wait(rotateCtl.RotateClientKey(stored.Id, CancellationToken.None));
		Check.Equal("Clients_KeyShownOnce: rotate -> 200", 200, Code(rotateResult));
		Check.Equal("Clients_KeyShownOnce: rotate is no-store", "no-store", rotateCtl.Response.Headers.CacheControl.ToString());
		var rotated = (NotificationAdminClientKeyDto)Body(rotateResult)!;
		Check.That("Clients_KeyShownOnce: rotate returns a different key", rotated.Key != created.Key && rotated.Key.StartsWith("ntf_"));
		var after = fx.Query(db => db.NotificationApiClients.Single());
		Check.Equal("Clients_KeyShownOnce: new hash stored", NotifyKeys.Hash(rotated.Key), after.KeyHash);
		Check.That("Clients_KeyShownOnce: old hash is gone", after.KeyHash != stored.KeyHash && fx.Query(db => db.NotificationApiClients.Count(x => x.KeyHash == stored.KeyHash)) == 0);
		Check.Equal("Clients_KeyShownOnce: prefix follows the new key", rotated.Key[..8], after.KeyPrefix);

		var details = fx.Query(db => db.NotificationAdminActions.Select(a => a.Detail ?? "").ToList());
		Check.Equal("Clients_KeyShownOnce: two audit rows (create, rotate)", 2, details.Count);
		Check.That("Clients_KeyShownOnce: audit rows hold no key or hash",
			details.All(d => !d.Contains(created.Key) && !d.Contains(rotated.Key) && !d.Contains(stored.KeyHash) && !d.Contains(after.KeyHash)));
		var audit = fx.Query(db => db.NotificationAdminActions.OrderBy(a => a.Id).Select(a => new { a.Action, a.TargetType, a.TargetId }).ToList());
		Check.That("Clients_KeyShownOnce: audit names", audit[0].Action == "ClientCreate" && audit[1].Action == "ClientRotateKey" && audit.All(a => a.TargetType == "Client" && a.TargetId == stored.Id.ToString()));
	}

	private static void Clients_EditValidation()
	{
		var fx = new Fx();
		var c = fx.Controller(Admin());
		int Create(Action<NotificationAdminClientEditDto> tweak) => Code(Wait(c.CreateClient(Edit(tweak), CancellationToken.None))) ?? 0;

		Check.Equal("Clients_EditValidation: rate limit 0 -> 400", 400, Create(e => e.RateLimitPerMinute = 0));
		Check.Equal("Clients_EditValidation: rate limit 10001 -> 400", 400, Create(e => e.RateLimitPerMinute = 10001));
		Check.Equal("Clients_EditValidation: no channels -> 400", 400, Create(e => e.AllowedChannels = Array.Empty<NotificationChannelKind>()));
		Check.Equal("Clients_EditValidation: unknown channel -> 400", 400, Create(e => e.AllowedChannels = new[] { (NotificationChannelKind)99 }));
		Check.Equal("Clients_EditValidation: blank name -> 400", 400, Create(e => e.Name = "   "));
		Check.Equal("Clients_EditValidation: 101-char name -> 400", 400, Create(e => e.Name = new string('n', 101)));
		Check.Equal("Clients_EditValidation: Farmer audience -> 400", 400, Create(e => e.FixedAudienceRole = "Farmer"));
		Check.Equal("Clients_EditValidation: unknown role -> 400", 400, Create(e => e.FixedAudienceRole = "Nobody"));
		Check.Equal("Clients_EditValidation: unknown permission -> 400", 400, Create(e => e.FixedAudiencePermission = "NoSuchPage"));
		Check.Equal("Clients_EditValidation: nothing stored by refused creates", 0, fx.Query(db => db.NotificationApiClients.Count() + db.NotificationAdminActions.Count()));

		var good = CreateClient(fx);
		var id = good.Client.Id;
		var bad = Wait(c.UpdateClient(id, Edit(e => e.RateLimitPerMinute = 0), CancellationToken.None));
		Check.Equal("Clients_EditValidation: update with rate limit 0 -> 400", 400, Code(bad));
		Check.That("Clients_EditValidation: the 400 names the problem", Json(Body(bad)).Contains("Rate limit", StringComparison.OrdinalIgnoreCase), Json(Body(bad)));

		var okResult = Wait(c.UpdateClient(id, Edit(e =>
		{
			e.Name = "  Renamed  ";
			e.AllowedChannels = new[] { NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.Fcm };
			e.AllowUserTargeting = true;
			e.FixedAudienceRole = "mdo";
			e.FixedAudiencePermission = PagePermission.NotificationAdmin.ToString();
			e.RateLimitPerMinute = 120;
		}), CancellationToken.None));
		Check.Equal("Clients_EditValidation: valid edit -> 200", 200, Code(okResult));
		var stored = fx.Query(db => db.NotificationApiClients.Single());
		Check.Equal("Clients_EditValidation: stored flags equal the chosen channels", NotificationChannelFlags.Fcm | NotificationChannelFlags.Apns, stored.AllowedChannels);
		Check.Equal("Clients_EditValidation: name trimmed", "Renamed", stored.Name);
		Check.That("Clients_EditValidation: targeting, role, permission, rate stored",
			stored.AllowUserTargeting && stored.FixedAudienceRole == "MDO" && stored.FixedAudiencePermission == "NotificationAdmin" && stored.RateLimitPerMinute == 120,
			$"{stored.FixedAudienceRole}/{stored.FixedAudiencePermission}/{stored.RateLimitPerMinute}");
		var dto = (NotificationAdminClientDto)Body(okResult)!;
		Check.That("Clients_EditValidation: response lists the channels", dto.AllowedChannels.SequenceEqual(new[] { NotificationChannelKind.Fcm, NotificationChannelKind.Apns }));
		Check.That("Clients_EditValidation: the key is untouched by an edit", stored.KeyHash == NotifyKeys.Hash(good.Key));
		var update = fx.Query(db => db.NotificationAdminActions.Single(a => a.Action == "ClientUpdate").Detail ?? "");
		Check.That("Clients_EditValidation: audit lists the changed fields", update.Contains("Name") && update.Contains("AllowedChannels") && update.Contains("RateLimitPerMinute"), update);
		Check.That("Clients_EditValidation: audit never holds the key", !update.Contains(good.Key) && !update.Contains(stored.KeyHash));
	}

	private static void Clients_DisableEnableDelete()
	{
		var fx = new Fx();
		var created = CreateClient(fx);
		var id = created.Client.Id;

		Check.Equal("Clients_DisableEnableDelete: disable -> 200", 200, Code(Wait(fx.Controller(Admin()).DisableClient(id, CancellationToken.None))));
		var off = fx.Query(db => db.NotificationApiClients.Single());
		Check.That("Clients_DisableEnableDelete: disable sets IsActive false and RevokedAt", !off.IsActive && off.RevokedAt != null);
		Check.Equal("Clients_DisableEnableDelete: enable -> 200", 200, Code(Wait(fx.Controller(Admin()).EnableClient(id, CancellationToken.None))));
		var on = fx.Query(db => db.NotificationApiClients.Single());
		Check.That("Clients_DisableEnableDelete: enable clears RevokedAt", on.IsActive && on.RevokedAt == null);
		Check.That("Clients_DisableEnableDelete: key survives disable / enable", on.KeyHash == NotifyKeys.Hash(created.Key));

		var msg = new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Email, Recipient = "a@x.in", Title = "Hello", Body = "Body", SourceModule = $"ext:id:{id}",
			ClientId = id, Status = NotificationStatus.Sent, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
		};
		fx.Seed(db => db.NotificationMessages.Add(msg));
		var before = Wait(fx.Controller(Admin()).Messages(new NotificationAdminQuery { ClientId = id }, CancellationToken.None));
		var beforeRow = ((PageResult<NotificationAdminMessageRowDto>)Body(before)!).Items.Single();
		Check.Equal("Clients_DisableEnableDelete: row labelled with the client name before delete", "Weather Co", beforeRow.SourceLabel);

		Check.Equal("Clients_DisableEnableDelete: delete -> 200", 200, Code(Wait(fx.Controller(Admin()).DeleteClient(id, CancellationToken.None))));
		Check.Equal("Clients_DisableEnableDelete: client row removed", 0, fx.Query(db => db.NotificationApiClients.Count()));
		var kept = fx.Query(db => db.NotificationMessages.Single(m => m.Id == msg.Id));
		Check.That("Clients_DisableEnableDelete: message kept with ClientId null and its SourceModule", kept.ClientId == null && kept.SourceModule == $"ext:id:{id}");
		var after = Wait(fx.Controller(Admin()).Messages(new NotificationAdminQuery(), CancellationToken.None));
		var afterRow = ((PageResult<NotificationAdminMessageRowDto>)Body(after)!).Items.Single();
		Check.Equal("Clients_DisableEnableDelete: list shows the deleted-client label", $"Deleted client {id}", afterRow.SourceLabel);
		Check.That("Clients_DisableEnableDelete: the deleted client's key no longer resolves", fx.Query(db => db.NotificationApiClients.Count(c => c.KeyHash == NotifyKeys.Hash(created.Key))) == 0);
		var actions = fx.Query(db => db.NotificationAdminActions.OrderBy(a => a.Id).Select(a => a.Action).ToList());
		Check.That("Clients_DisableEnableDelete: audit rows in order", actions.SequenceEqual(new[] { "ClientCreate", "ClientDisable", "ClientEnable", "ClientDelete" }), string.Join(",", actions));
	}

	private static void Clients_MissingRows404()
	{
		var fx = new Fx();
		Check.Equal("Clients_MissingRows404: update", 404, Code(Wait(fx.Controller(Admin()).UpdateClient(42, Edit(), CancellationToken.None))));
		Check.Equal("Clients_MissingRows404: enable", 404, Code(Wait(fx.Controller(Admin()).EnableClient(42, CancellationToken.None))));
		Check.Equal("Clients_MissingRows404: disable", 404, Code(Wait(fx.Controller(Admin()).DisableClient(42, CancellationToken.None))));
		Check.Equal("Clients_MissingRows404: rotate", 404, Code(Wait(fx.Controller(Admin()).RotateClientKey(42, CancellationToken.None))));
		Check.Equal("Clients_MissingRows404: delete", 404, Code(Wait(fx.Controller(Admin()).DeleteClient(42, CancellationToken.None))));
		Check.Equal("Clients_MissingRows404: device deactivate", 404, Code(Wait(fx.Controller(Admin()).DeactivateDevice(42, CancellationToken.None))));
		Check.Equal("Clients_MissingRows404: no audit rows", 0, fx.Query(db => db.NotificationAdminActions.Count()));
	}

	// ---- devices ----------------------------------------------------------------------------------

	private static NotificationDevice Device(string userId, NotificationDevicePlatform platform, DateTime lastSeen, bool active = true, string? name = null) => new()
	{
		UserId = userId, Platform = platform, Token = "TOKEN-" + Guid.NewGuid().ToString("N"), TokenHash = "HASH-" + Guid.NewGuid().ToString("N"),
		AppVersion = "1.0", DeviceName = name, IsActive = active, CreatedAt = lastSeen.AddDays(-1), LastSeenAt = lastSeen,
	};

	private static UserInfo User(string id, string userName, string email) => new()
	{
		Id = id, UserName = userName, Email = email, Name = userName + " Name", Password = "x", UpdatedBy = "t", IsActive = true,
	};

	private static void Devices_NoTokenAndDeactivate()
	{
		var fx = new Fx();
		var d = Device("u1", NotificationDevicePlatform.Android, DateTime.UtcNow, name: "Pixel");
		fx.Seed(db => { db.Users.Add(User("u1", "ravi", "ravi@x.in")); db.NotificationDevices.Add(d); });

		var list = Wait(fx.Controller(Admin()).Devices(new NotificationAdminDeviceQuery(), CancellationToken.None));
		Check.Equal("Devices_NoTokenAndDeactivate: list -> 200", 200, Code(list));
		var json = Json(Body(list));
		Check.That("Devices_NoTokenAndDeactivate: JSON has no token or hash", !json.Contains("token", StringComparison.OrdinalIgnoreCase) && !json.Contains(d.Token) && !json.Contains(d.TokenHash), json);
		var row = ((PageResult<NotificationAdminDeviceDto>)Body(list)!).Items.Single();
		Check.That("Devices_NoTokenAndDeactivate: user name and device name shown", row.UserName == "ravi Name" && row.DeviceName == "Pixel" && row.UserId == "u1" && row.IsActive);

		Check.Equal("Devices_NoTokenAndDeactivate: deactivate -> 200", 200, Code(Wait(fx.Controller(Admin()).DeactivateDevice(d.Id, CancellationToken.None))));
		var stored = fx.Query(db => db.NotificationDevices.Single());
		Check.That("Devices_NoTokenAndDeactivate: inactive, stamped, reason admin", !stored.IsActive && stored.DeactivatedAt != null && stored.DeactivatedReason == "admin");
		Check.Equal("Devices_NoTokenAndDeactivate: second deactivate -> 409", 409, Code(Wait(fx.Controller(Admin()).DeactivateDevice(d.Id, CancellationToken.None))));
		var audit = fx.Query(db => db.NotificationAdminActions.Where(a => a.TargetType == "Device").ToList());
		Check.Equal("Devices_NoTokenAndDeactivate: exactly one audit row", 1, audit.Count);
		Check.That("Devices_NoTokenAndDeactivate: audit names and holds no token", audit[0].Action == "DeviceDeactivate" && audit[0].TargetId == d.Id.ToString() && !(audit[0].Detail ?? "").Contains(d.Token));
	}

	private static void Devices_FilterAndOrder()
	{
		var fx = new Fx();
		var now = DateTime.UtcNow;
		var a = Device("u1", NotificationDevicePlatform.Android, now.AddHours(-3));
		var b = Device("u1", NotificationDevicePlatform.iOS, now.AddHours(-1), active: false);
		var c = Device("u2", NotificationDevicePlatform.Android, now.AddHours(-2));
		fx.Seed(db =>
		{
			db.Users.AddRange(User("u1", "Ravi.Kumar", "ravi@x.in"), User("u2", "meena", "Meena.S@y.in"));
			db.NotificationDevices.AddRange(a, b, c);
		});
		List<NotificationAdminDeviceDto> Q(Action<NotificationAdminDeviceQuery>? edit = null)
		{
			var q = new NotificationAdminDeviceQuery();
			edit?.Invoke(q);
			return ((PageResult<NotificationAdminDeviceDto>)Body(Wait(fx.Controller(Admin()).Devices(q, CancellationToken.None)))!).Items;
		}
		Check.That("Devices_FilterAndOrder: newest LastSeenAt first", Q().Select(x => x.Id).SequenceEqual(new[] { b.Id, c.Id, a.Id }));
		Check.Equal("Devices_FilterAndOrder: user id exact", 2, Q(q => q.User = "u1").Count);
		Check.Equal("Devices_FilterAndOrder: user name contains, any case", 2, Q(q => q.User = "RAVI.k").Count);
		Check.Equal("Devices_FilterAndOrder: email contains, any case", 1, Q(q => q.User = "meena.s@Y").Count);
		Check.Equal("Devices_FilterAndOrder: a partial id is not an id match", 0, Q(q => q.User = "1").Count);
		Check.Equal("Devices_FilterAndOrder: platform", 1, Q(q => q.Platform = NotificationDevicePlatform.iOS).Count);
		Check.Equal("Devices_FilterAndOrder: active only", 2, Q(q => q.Active = true).Count);
		Check.Equal("Devices_FilterAndOrder: inactive only", 1, Q(q => q.Active = false).Count);
		var paged = (PageResult<NotificationAdminDeviceDto>)Body(Wait(fx.Controller(Admin()).Devices(new NotificationAdminDeviceQuery { Page = 2, PageSize = 2 }, CancellationToken.None)))!;
		Check.That("Devices_FilterAndOrder: paged", paged.Total == 3 && paged.Items.Count == 1 && paged.Items[0].Id == a.Id);
	}

	// ---- health -----------------------------------------------------------------------------------

	private static void Health_NoSecrets()
	{
		var fx = new Fx
		{
			Options = new NotificationOptions { DispatcherEnabled = false, ChannelEnabled = new() { ["Fcm"] = true, ["Windows"] = true, ["Sms"] = false } },
			Channels = new INotificationChannel[]
			{
				new FakeChannel(NotificationChannelKind.Email, configured: true),
				new FakeChannel(NotificationChannelKind.Sms, configured: true),
				new FakeChannel(NotificationChannelKind.Fcm, configured: false),
				new FakeChannel(NotificationChannelKind.Windows, configured: true, throws: true),
				new FakeChannel(NotificationChannelKind.Apns, configured: true),
			},
		};
		var result = Wait(fx.Controller(Admin()).Health(CancellationToken.None));
		Check.Equal("Health_NoSecrets: -> 200", 200, Code(result));
		var health = (NotificationAdminHealthDto)Body(result)!;
		string State(NotificationChannelKind k) => health.Channels.Single(x => x.Channel == k).State;
		Check.That("Health_NoSecrets: dispatcher flag", !health.DispatcherEnabled);
		Check.Equal("Health_NoSecrets: one entry per channel", 7, health.Channels.Count);
		Check.Equal("Health_NoSecrets: enabled and unconfigured push -> Not configured", "Not configured", State(NotificationChannelKind.Fcm));
		Check.Equal("Health_NoSecrets: a channel that throws -> Not configured", "Not configured", State(NotificationChannelKind.Windows));
		Check.Equal("Health_NoSecrets: configured and on -> Ready", "Ready", State(NotificationChannelKind.Email));
		Check.Equal("Health_NoSecrets: switched off in options -> Switched off", "Switched off", State(NotificationChannelKind.Sms));
		Check.Equal("Health_NoSecrets: push off by default -> Switched off", "Switched off", State(NotificationChannelKind.Apns));
		Check.Equal("Health_NoSecrets: no registered channel -> Not installed", "Not installed", State(NotificationChannelKind.WhatsApp));
		var fcm = health.Channels.Single(x => x.Channel == NotificationChannelKind.Fcm);
		Check.That("Health_NoSecrets: flags", fcm.Enabled && fcm.Registered && !fcm.Configured);
		var json = Json(Body(result));
		Check.That("Health_NoSecrets: JSON holds no configuration or error text", !json.Contains(SecretValue) && !json.Contains("boom", StringComparison.OrdinalIgnoreCase), json);
	}

	private static void ChannelMap_RoundTrip()
	{
		foreach (var kind in Enum.GetValues<NotificationChannelKind>())
		{
			var flag = NotificationChannelMap.ToFlag(kind);
			Check.That($"ChannelMap_RoundTrip: {kind} is one flag with the same name", flag.ToString() == kind.ToString());
			Check.That($"ChannelMap_RoundTrip: {kind} back", NotificationChannelMap.ToKinds(flag).SequenceEqual(new[] { kind }));
		}
		var all = NotificationChannelMap.ToFlags(Enum.GetValues<NotificationChannelKind>());
		Check.Equal("ChannelMap_RoundTrip: all flags", 127, (int)all);
		Check.Equal("ChannelMap_RoundTrip: all kinds back", 7, NotificationChannelMap.ToKinds(all).Length);
		Check.Equal("ChannelMap_RoundTrip: none", 0, NotificationChannelMap.ToKinds(NotificationChannelFlags.None).Length);
	}
}
