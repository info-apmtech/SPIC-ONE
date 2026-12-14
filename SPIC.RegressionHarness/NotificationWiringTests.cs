using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.WhatsApp;
using SPIC.Notifications.Dispatch;
using SPIC.Notifications.Modules;
using SPIC.Notifications.Retention;
using SPIC.WhatsApp.Extensions;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;
using SPIC.WhatsApp.Services;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Sms;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// Task 9: the retention purge, and the wiring of the notification service into the API host (Program.cs, appsettings).
/// The retention checks run on the in-memory provider; when <c>SPIC_TEST_PG</c> names the local dev database the same purge
/// also runs against PostgreSQL inside a transaction that is rolled back, so no row in that database is changed.
/// </summary>
internal static class NotificationWiringTests
{
	public static void Run()
	{
		Console.WriteLine("Notification retention and wiring");
		Retention_DeletesOldFinalRows_KeepsQueuedAndRecent();
		Retention_DeletesSensitiveAfter7Days();
		Retention_ZeroDays_DisablesThatRule();
		Retention_Pg_DeletesOldFinalAndSensitive_CascadesAttachments();
		Retention_DoesNothing_WhenDispatcherDisabled();
		Retention_PurgesSensitiveRowStuckInSending_AfterSensitiveWindow();
		Retention_KeepsNonSensitiveSendingRow();
		Wiring_ProgramRegistersReceiptHandlerBeforeWhatsAppIntegration();
		Wiring_AppsettingsHasMaxRetries5();
		Wiring_AppSettingsModulesAllFalse();
		ModuleSwitch_DefaultOff();
		ModuleSwitch_OnWhenTrue_CaseInsensitiveName();
		ModuleSwitch_ReadsLiveValue();
		ModuleSwitch_MalformedOptions_OffWarnsOnce();
		Wiring_DevelopmentDispatcherIsOff();
		Wiring_DiResolves_ServiceQueueProcessorAndThreeChannels();
		WhatsAppWebhook_CallsBothExistingAndNotificationReceiptHandlers();
		WhatsAppComposite_FirstHandlerThrows_SecondStillRuns_AndNothingEscapes();
	}

	private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

	// ---- retention --------------------------------------------------------------------------------

	private static AppDbContext InMemoryDb(string name) => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name)
		.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);

	private static NotificationMessage Row(string key, NotificationStatus status, double ageDays, bool sensitive = false, string module = "RetentionTest",
		double? lockedAgeDays = null)
	{
		var created = Now.AddDays(-ageDays);
		return new NotificationMessage
		{
			Id = Guid.NewGuid(), Channel = NotificationChannelKind.Email, Recipient = "someone@example.invalid", Title = key,
			SourceModule = module, SourceKey = key, Status = status, Sensitive = sensitive,
			NextAttemptAt = created, CreatedAt = created, LockedUntil = lockedAgeDays is { } l ? Now.AddDays(-l) : null,
		};
	}

	private static List<string> Remaining(AppDbContext db, string module = "RetentionTest") =>
		db.NotificationMessages.AsNoTracking().Where(m => m.SourceModule == module).Select(m => m.SourceKey!).OrderBy(k => k).ToList();

	private static void Retention_DeletesOldFinalRows_KeepsQueuedAndRecent()
	{
		var name = Guid.NewGuid().ToString();
		using (var db = InMemoryDb(name))
		{
			var old = Row("old-sent", NotificationStatus.Sent, 200);
			old.Attachments.Add(new NotificationAttachment { FileName = "a.txt", ContentType = "text/plain", Content = new byte[] { 1 } });
			db.NotificationMessages.AddRange(
				old,
				Row("old-delivered", NotificationStatus.Delivered, 200), Row("old-read", NotificationStatus.Read, 200),
				Row("old-failed", NotificationStatus.Failed, 181), Row("old-notsent", NotificationStatus.NotSent, 181),
				Row("old-skipped", NotificationStatus.Skipped, 181), Row("old-expired", NotificationStatus.Expired, 181),
				Row("old-unknown", NotificationStatus.Unknown, 181),
				Row("old-queued", NotificationStatus.Queued, 400), Row("old-sending", NotificationStatus.Sending, 400),
				Row("recent-sent", NotificationStatus.Sent, 179), Row("recent-failed", NotificationStatus.Failed, 10));
			db.SaveChanges();
		}

		int deleted;
		using (var db = InMemoryDb(name))
			deleted = NotificationRetentionService.PurgeAsync(db, new NotificationOptions(), Now, CancellationToken.None).GetAwaiter().GetResult();

		using (var db = InMemoryDb(name))
		{
			var left = Remaining(db);
			Check.Equal("retention: eight old final rows deleted", 8, deleted);
			Check.Equal("retention: Queued and Sending rows are never purged, whatever their age; recent rows stay",
				"old-queued,old-sending,recent-failed,recent-sent", string.Join(",", left));
			Check.Equal("retention: the deleted row's attachment is gone too", 0, db.NotificationAttachments.Count());
		}
	}

	private static void Retention_DeletesSensitiveAfter7Days()
	{
		var name = Guid.NewGuid().ToString();
		using (var db = InMemoryDb(name))
		{
			db.NotificationMessages.AddRange(
				Row("sens-8d-sent", NotificationStatus.Sent, 8, sensitive: true),
				Row("sens-8d-failed", NotificationStatus.Failed, 8, sensitive: true),
				Row("sens-8d-unknown", NotificationStatus.Unknown, 7.5, sensitive: true),
				Row("sens-8d-sending", NotificationStatus.Sending, 8, sensitive: true),
				Row("sens-6d-sent", NotificationStatus.Sent, 6, sensitive: true),
				Row("plain-8d-sent", NotificationStatus.Sent, 8));
			db.SaveChanges();
		}

		int deleted;
		using (var db = InMemoryDb(name))
			deleted = NotificationRetentionService.PurgeAsync(db, new NotificationOptions(), Now, CancellationToken.None).GetAwaiter().GetResult();

		using (var db = InMemoryDb(name))
		{
			Check.Equal("retention: sensitive final rows older than 7 days deleted", 3, deleted);
			Check.Equal("retention: a sensitive row in flight, a recent sensitive row and a plain 8-day row stay",
				"plain-8d-sent,sens-6d-sent,sens-8d-sending", string.Join(",", Remaining(db)));
		}
	}

	private static void Retention_ZeroDays_DisablesThatRule()
	{
		var name = Guid.NewGuid().ToString();
		using (var db = InMemoryDb(name))
		{
			db.NotificationMessages.AddRange(Row("old-sent", NotificationStatus.Sent, 500), Row("sens-old", NotificationStatus.Sent, 30, sensitive: true));
			db.SaveChanges();
		}

		using (var db = InMemoryDb(name))
		{
			var deleted = NotificationRetentionService.PurgeAsync(db, new NotificationOptions { RetentionDays = 0 }, Now, CancellationToken.None).GetAwaiter().GetResult();
			Check.Equal("retention: RetentionDays 0 keeps plain rows, the sensitive rule still runs", 1, deleted);
		}
		using (var db = InMemoryDb(name))
		{
			var deleted = NotificationRetentionService.PurgeAsync(db, new NotificationOptions { RetentionDays = 0, SensitiveRetentionDays = 0 }, Now, CancellationToken.None).GetAwaiter().GetResult();
			Check.Equal("retention: both 0 deletes nothing", 0, deleted);
			Check.Equal("retention: the old plain row is still there", "old-sent", string.Join(",", Remaining(db)));
		}
	}

	/// <summary>
	/// The real SQL against local PostgreSQL. Everything (insert, purge, read back) happens in one transaction that is
	/// rolled back, so rows that are not ours are never deleted even though the purge itself is database-wide.
	/// </summary>
	private static void Retention_Pg_DeletesOldFinalAndSensitive_CascadesAttachments()
	{
		var cs = Environment.GetEnvironmentVariable("SPIC_TEST_PG");
		if (string.IsNullOrWhiteSpace(cs))
		{
			Console.WriteLine("  SKIP  retention on PostgreSQL (SPIC_TEST_PG not set)");
			return;
		}

		var module = "test-" + Guid.NewGuid().ToString("N");
		var now = DateTime.UtcNow;
		NotificationMessage At(string key, NotificationStatus status, double ageDays, bool sensitive = false)
		{
			// Kind Utc: without the API's legacy-timestamp switch (not set in this process) Npgsql writes only UTC DateTimes.
			var created = now.AddDays(-ageDays);
			return new NotificationMessage
			{
				Id = Guid.NewGuid(), Channel = NotificationChannelKind.Email, Recipient = "someone@example.invalid", Title = key,
				SourceModule = module, SourceKey = key, Status = status, Sensitive = sensitive, NextAttemptAt = created, CreatedAt = created,
			};
		}

		using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);
		using var tx = db.Database.BeginTransaction();
		try
		{
			var old = At("old-sent", NotificationStatus.Sent, 200);
			old.Attachments.Add(new NotificationAttachment { FileName = "a.txt", ContentType = "text/plain", Content = new byte[] { 1, 2 } });
			db.NotificationMessages.AddRange(old, At("old-queued", NotificationStatus.Queued, 200), At("old-sending", NotificationStatus.Sending, 200),
				At("recent-sent", NotificationStatus.Sent, 10), At("sens-8d", NotificationStatus.Failed, 8, sensitive: true),
				At("sens-8d-sending", NotificationStatus.Sending, 8, sensitive: true), At("sens-6d", NotificationStatus.Sent, 6, sensitive: true));
			db.SaveChanges();
			var attachmentId = old.Attachments[0].Id;
			db.ChangeTracker.Clear();

			NotificationRetentionService.PurgeAsync(db, new NotificationOptions(), now, CancellationToken.None).GetAwaiter().GetResult();
			db.ChangeTracker.Clear();

			Check.Equal("retention (Pg): old final and old sensitive rows deleted; in-flight and recent rows stay",
				"old-queued,old-sending,recent-sent,sens-6d,sens-8d-sending", string.Join(",", Remaining(db, module)));
			Check.That("retention (Pg): the attachment went with its message (cascade)", !db.NotificationAttachments.Any(a => a.Id == attachmentId));
		}
		finally
		{
			tx.Rollback();
		}
	}

	private static (int Deleted, string Left) PurgeInMemory(NotificationOptions o, params NotificationMessage[] rows)
	{
		var name = Guid.NewGuid().ToString();
		using (var db = InMemoryDb(name)) { db.NotificationMessages.AddRange(rows); db.SaveChanges(); }
		int deleted;
		using (var db = InMemoryDb(name)) deleted = NotificationRetentionService.PurgeAsync(db, o, Now, CancellationToken.None).GetAwaiter().GetResult();
		using (var db = InMemoryDb(name)) return (deleted, string.Join(",", Remaining(db)));
	}

	/// <summary>A host whose dispatcher is off (any Development host) may point at another environment's database: it deletes nothing there.</summary>
	private static void Retention_DoesNothing_WhenDispatcherDisabled()
	{
		var (deleted, left) = PurgeInMemory(new NotificationOptions { DispatcherEnabled = false },
			Row("old-sent", NotificationStatus.Sent, 400), Row("sens-old", NotificationStatus.Failed, 30, sensitive: true),
			Row("sens-stuck", NotificationStatus.Sending, 30, sensitive: true, lockedAgeDays: 30));
		Check.Equal("retention: DispatcherEnabled false deletes nothing", 0, deleted);
		Check.Equal("retention: DispatcherEnabled false keeps every row", "old-sent,sens-old,sens-stuck", left);
	}

	/// <summary>An OTP row whose process died mid-send stays Sending only until the stale-lock sweep runs; one whose lock expired more than 7 days ago is purged.</summary>
	private static void Retention_PurgesSensitiveRowStuckInSending_AfterSensitiveWindow()
	{
		var (deleted, left) = PurgeInMemory(new NotificationOptions(),
			Row("sens-sending-lock-8d", NotificationStatus.Sending, 8, sensitive: true, lockedAgeDays: 8),
			Row("sens-sending-lock-6d", NotificationStatus.Sending, 8, sensitive: true, lockedAgeDays: 6),
			Row("sens-queued-8d", NotificationStatus.Queued, 8, sensitive: true));
		Check.Equal("retention: a sensitive Sending row whose lock expired over 7 days ago is deleted", 1, deleted);
		Check.Equal("retention: a sensitive Sending row with a lock inside the window, and a Queued one, stay", "sens-queued-8d,sens-sending-lock-6d", left);
	}

	private static void Retention_KeepsNonSensitiveSendingRow()
	{
		var (deleted, left) = PurgeInMemory(new NotificationOptions(),
			Row("plain-sending-400d", NotificationStatus.Sending, 400, lockedAgeDays: 400));
		Check.Equal("retention: a non-sensitive Sending row is never deleted, however old its lock", 0, deleted);
		Check.Equal("retention: the non-sensitive Sending row is still there", "plain-sending-400d", left);
	}

	// ---- wiring -----------------------------------------------------------------------------------

	private static string FindRepoRoot()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpicOne.sln"))) dir = dir.Parent;
		return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
	}

	private static int Count(string text, string part)
	{
		var n = 0;
		for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
		return n;
	}

	private static void Wiring_ProgramRegistersReceiptHandlerBeforeWhatsAppIntegration()
	{
		var program = File.ReadAllText(Path.Combine(FindRepoRoot(), "SpicAPI/Program.cs"));
		var handler = program.IndexOf("builder.Services.AddWhatsAppEventHandlers();", StringComparison.Ordinal);
		var integration = program.IndexOf("builder.Services.AddWhatsAppIntegration(builder.Configuration);", StringComparison.Ordinal);
		Check.That("wiring: the composite WhatsApp event handler is registered before AddWhatsAppIntegration (which uses TryAdd)", handler > 0 && integration > handler);
		Check.That("wiring: Program.cs no longer registers the receipt handler alone as THE handler",
			!program.Contains("AddSingleton<SPIC.WhatsApp.Interfaces.IWhatsAppEventHandler, SPIC.Notifications.Channels.WhatsApp.WhatsAppReceiptHandler>"));
		Check.Equal("wiring: AddSpicNotifications called once", 1, Count(program, "AddSpicNotifications(builder.Configuration)"));
		Check.Equal("wiring: the dispatcher is hosted once", 1, Count(program, "AddHostedService<SPIC.Notifications.Dispatch.NotificationDispatcher>()"));
		Check.Equal("wiring: the retention service is hosted once", 1, Count(program, "AddHostedService<SPIC.Notifications.Retention.NotificationRetentionService>()"));
		Check.Equal("wiring: NotifyRateLimiter registered once", 1, Count(program, "AddSingleton<SpicAPI.Notifications.NotifyRateLimiter>()"));
		Check.Equal("wiring: the NotifyKey scheme is added once", 1, Count(program, "NotifyKeyAuthenticationHandler>(SpicAPI.Notifications.NotifyKeys.Scheme, null)"));
		Check.That("wiring: JWT stays the default scheme",
			program.Contains("options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;") && program.Contains("options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;"));
	}

	private static NotificationOptions BindFrom(params string[] files)
	{
		var builder = new ConfigurationBuilder().SetBasePath(Path.Combine(FindRepoRoot(), "SpicAPI"));
		foreach (var f in files) builder.AddJsonFile(f, optional: false);
		var o = new NotificationOptions();
		builder.Build().GetSection(NotificationOptions.SectionName).Bind(o);
		return o;
	}

	/// <summary>Reads only the Notifications:Modules block of appsettings.json (the file also holds live secrets: nothing else is touched or printed).</summary>
	private static void Wiring_AppSettingsModulesAllFalse()
	{
		var modules = new ConfigurationBuilder().SetBasePath(Path.Combine(FindRepoRoot(), "SpicAPI")).AddJsonFile("appsettings.json", optional: false).Build()
			.GetSection("Notifications:Modules");
		var names = new[] { "GuestHouse", "Welfare", "Compliance", "ContactUs", "StockReconciliation", "FarmerOtp" };
		Check.Equal("appsettings Modules: exactly the six names", string.Join(",", names.OrderBy(n => n)),
			string.Join(",", modules.GetChildren().Select(c => c.Key).OrderBy(n => n)));
		foreach (var n in names) Check.Equal($"appsettings Modules:{n} is false", "False", modules[n] ?? "(missing)");
	}

	private sealed class MutableMonitor(NotificationOptions value) : IOptionsMonitor<NotificationOptions>
	{
		public NotificationOptions CurrentValue { get; set; } = value;
		public NotificationOptions Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<NotificationOptions, string?> listener) => null;
	}

	private static void ModuleSwitch_DefaultOff()
	{
		var sw = new NotificationModuleSwitch(new MutableMonitor(new NotificationOptions()));
		Check.That("ModuleSwitch default: every named module off", new[] { NotificationModules.GuestHouse, NotificationModules.Welfare, NotificationModules.Compliance,
			NotificationModules.ContactUs, NotificationModules.StockReconciliation, NotificationModules.FarmerOtp, NotificationModules.Ifms }.All(m => !sw.IsOn(m)));
		Check.That("ModuleSwitch default: unknown name and empty name are off", !sw.IsOn("NoSuchModule") && !sw.IsOn("") && !sw.IsOn(null!));
		var o = new NotificationOptions(); o.Modules["Welfare"] = false;
		Check.That("ModuleSwitch: an explicit false is off", !new NotificationModuleSwitch(new MutableMonitor(o)).IsOn("Welfare"));
	}

	private static void ModuleSwitch_OnWhenTrue_CaseInsensitiveName()
	{
		var o = new NotificationOptions();
		o.Modules["Welfare"] = true;
		var sw = new NotificationModuleSwitch(new MutableMonitor(o));
		Check.That("ModuleSwitch: true is on", sw.IsOn(NotificationModules.Welfare));
		Check.That("ModuleSwitch: name matched ignoring case", sw.IsOn("welfare") && sw.IsOn("WELFARE"));
		Check.That("ModuleSwitch: other modules stay off", !sw.IsOn(NotificationModules.GuestHouse));
		// A config binder may replace the dictionary with a case-sensitive one.
		var replaced = new NotificationOptions { Modules = new Dictionary<string, bool>(StringComparer.Ordinal) { ["GuestHouse"] = true } };
		Check.That("ModuleSwitch: tolerates a case-sensitive dictionary", new NotificationModuleSwitch(new MutableMonitor(replaced)).IsOn("guesthouse"));
		// Bound from real configuration.
		var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
		{
			["Notifications:Modules:ContactUs"] = "true", ["Notifications:Modules:Welfare"] = "yes-please",
		}).Build();
		var bound = new NotificationOptions();
		cfg.GetSection("Notifications").Bind(bound);
		var sw2 = new NotificationModuleSwitch(new MutableMonitor(bound));
		Check.That("ModuleSwitch: bound true is on", sw2.IsOn("ContactUs"));
		Check.That("ModuleSwitch: a value that is not true is off", !sw2.IsOn("Welfare"));
	}

	private static void ModuleSwitch_ReadsLiveValue()
	{
		var monitor = new MutableMonitor(new NotificationOptions());
		var sw = new NotificationModuleSwitch(monitor);
		Check.That("ModuleSwitch live: off at first", !sw.IsOn("Compliance"));
		var on = new NotificationOptions(); on.Modules["Compliance"] = true;
		monitor.CurrentValue = on;
		Check.That("ModuleSwitch live: on after the value changes", sw.IsOn("Compliance"));
		monitor.CurrentValue = new NotificationOptions();
		Check.That("ModuleSwitch live: off again", !sw.IsOn("Compliance"));
	}

	private sealed class ThrowingMonitor : IOptionsMonitor<NotificationOptions>
	{
		// What a malformed Notifications scalar (Notifications__PollSeconds=abc) makes the configuration binder throw.
		public NotificationOptions CurrentValue => throw new InvalidOperationException("Failed to convert configuration value 'secret-looking-value' at 'Notifications:PollSeconds'.");
		public NotificationOptions Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<NotificationOptions, string?> listener) => null;
	}

	private sealed class ListLogger<T> : ILogger<T>
	{
		public readonly List<(LogLevel Level, string Text, Exception? Ex)> Lines = new();
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Lines.Add((logLevel, formatter(state, exception), exception));
	}

	/// <summary>Every old sender asks the switch first: a malformed Notifications value must mean "off", never an exception.</summary>
	private static void ModuleSwitch_MalformedOptions_OffWarnsOnce()
	{
		var log = new ListLogger<NotificationModuleSwitch>();
		var sw = new NotificationModuleSwitch(new ThrowingMonitor(), log);
		var modules = new[] { NotificationModules.GuestHouse, NotificationModules.Welfare, NotificationModules.Compliance,
			NotificationModules.ContactUs, NotificationModules.StockReconciliation, NotificationModules.FarmerOtp, NotificationModules.Ifms };
		var results = new List<bool>();
		Exception? thrown = null;
		try { foreach (var m in modules) { results.Add(sw.IsOn(m)); results.Add(sw.IsOn(m)); } }
		catch (Exception ex) { thrown = ex; }
		Check.That("ModuleSwitch malformed options: IsOn does not throw", thrown == null, thrown?.GetType().Name);
		Check.That("ModuleSwitch malformed options: every module is off", thrown == null && results.Count == modules.Length * 2 && results.All(r => !r));
		var warnings = log.Lines.Where(l => l.Level == LogLevel.Warning).ToList();
		Check.Equal("ModuleSwitch malformed options: one warning for the process", 1, warnings.Count);
		Check.That("ModuleSwitch malformed options: the warning names the exception type only",
			warnings.Count == 1 && warnings[0].Text.Contains(nameof(InvalidOperationException)) && !warnings[0].Text.Contains("secret-looking-value") && warnings[0].Ex == null,
			warnings.FirstOrDefault().Text);
	}

	private static void Wiring_AppsettingsHasMaxRetries5()
	{
		var o = BindFrom("appsettings.json");
		Check.Equal("appsettings: Notifications:MaxRetries is 5", 5, o.MaxRetries);
		Check.Equal("appsettings: RetryDelaysMinutes is exactly 1, 5, 30, 120, 360", "1,5,30,120,360", string.Join(",", o.RetryDelaysMinutes));
		Check.Equal("appsettings: effective delays are the configured ones", "1,5,30,120,360", string.Join(",", o.EffectiveRetryDelaysMinutes));
		Check.That("appsettings: dispatcher on in production", o.DispatcherEnabled);
		Check.That("appsettings: poll 5 s, batch 20", o.PollSeconds == 5 && o.BatchSize == 20);
		Check.That("appsettings: retention 180 days, sensitive 7 days", o.RetentionDays == 180 && o.SensitiveRetentionDays == 7);
		bool On(string k) => o.ChannelEnabled.TryGetValue(k, out var v) && v;
		bool Off(string k) => o.ChannelEnabled.TryGetValue(k, out var v) && !v;
		Check.That("appsettings: Email, Sms, WhatsApp on", On("Email") && On("Sms") && On("WhatsApp"));
		Check.That("appsettings: Fcm, Apns, WebPush, Windows explicitly off", Off("Fcm") && Off("Apns") && Off("WebPush") && Off("Windows"));
	}

	/// <summary>
	/// Any host with ASPNETCORE_ENVIRONMENT=Development (whose connection strings may name a shared server) must not claim
	/// (and send, or mark Skipped) or purge another environment's queue unless switched on deliberately.
	/// </summary>
	private static void Wiring_DevelopmentDispatcherIsOff()
	{
		var o = BindFrom("appsettings.json", "appsettings.Development.json");
		Check.That("appsettings.Development: dispatcher off", !o.DispatcherEnabled);
		Check.Equal("appsettings.Development: still 5 retries", 5, o.MaxRetries);
		Check.Equal("appsettings.Development: delays not doubled by the overlay", "1,5,30,120,360", string.Join(",", o.EffectiveRetryDelaysMinutes));
	}

	private sealed class DevEnvironment : IHostEnvironment
	{
		public string EnvironmentName { get; set; } = Environments.Development;
		public string ApplicationName { get; set; } = "SpicAPI";
		public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
	}

	private static void Wiring_DiResolves_ServiceQueueProcessorAndThreeChannels()
	{
		var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
		{
			["Notifications:MaxRetries"] = "5",
			["Sms:Provider"] = "Log",
		}).Build();

		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<IHostEnvironment>(new DevEnvironment());
		services.AddSingleton<IConfiguration>(config);
		var dbName = Guid.NewGuid().ToString();
		services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
		// Same order as Program.cs.
		services.AddSpicSms(config);
		services.AddWhatsAppEventHandlers();
		services.AddWhatsAppIntegration(config);
		services.AddSpicNotifications(config);
		services.AddHostedService<NotificationDispatcher>();
		services.AddHostedService<NotificationRetentionService>();

		using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
		using var scope = provider.CreateScope();
		var sp = scope.ServiceProvider;
		Check.That("DI: INotificationService resolves", sp.GetService<INotificationService>() is NotificationService);
		Check.That("DI: INotificationQueue resolves to the Postgres queue", sp.GetService<INotificationQueue>() is PostgresNotificationQueue);
		Check.That("DI: NotificationProcessor resolves", sp.GetService<NotificationProcessor>() != null);
		var kinds = sp.GetServices<INotificationChannel>().Select(c => c.Kind).OrderBy(k => k).ToList();
		Check.Equal("DI: exactly the seven channels (Email, Sms, WhatsApp, Fcm, Apns, WebPush, Windows)", "Email,Sms,WhatsApp,Fcm,Apns,WebPush,Windows", string.Join(",", kinds));
		var hosted = provider.GetServices<IHostedService>().Select(h => h.GetType()).ToList();
		Check.That("DI: dispatcher and retention service are hosted",
			hosted.Contains(typeof(NotificationDispatcher)) && hosted.Contains(typeof(NotificationRetentionService)));
		Check.That("DI: the webhook's event handler is the composite", provider.GetService<IWhatsAppEventHandler>() is CompositeWhatsAppEventHandler);
		Check.That("DI: the WhatsApp webhook service resolves with it", provider.GetService<IWhatsAppWebhookService>() != null);
		Check.Equal("DI: options read MaxRetries", 5, provider.GetRequiredService<IOptionsMonitor<NotificationOptions>>().CurrentValue.MaxRetries);
	}

	// ---- WhatsApp event handlers: receipts AND the library's logging -------------------------------

	private sealed class CapturingLogger : ILoggerProvider
	{
		public readonly List<(string Category, LogLevel Level, string Text)> Lines = new();
		public ILogger CreateLogger(string categoryName) => new L(this, categoryName);
		public void Dispose() { }
		private sealed class L(CapturingLogger owner, string category) : ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
			public bool IsEnabled(LogLevel logLevel) => true;
			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			{
				lock (owner.Lines) owner.Lines.Add((category, logLevel, formatter(state, exception)));
			}
		}
	}

	private static void WhatsAppWebhook_CallsBothExistingAndNotificationReceiptHandlers()
	{
		var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
		var capture = new CapturingLogger();
		var services = new ServiceCollection();
		services.AddLogging(b => b.AddProvider(capture));
		var dbName = Guid.NewGuid().ToString();
		services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
		// Same order as Program.cs.
		services.AddWhatsAppEventHandlers();
		services.AddWhatsAppIntegration(config);
		using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

		var wamid = "wamid.test." + Guid.NewGuid().ToString("N");
		using (var scope = provider.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
			db.NotificationMessages.Add(new NotificationMessage
			{
				Id = Guid.NewGuid(), Channel = NotificationChannelKind.WhatsApp, Recipient = "919000000000", Title = "t", SourceModule = "Test",
				Status = NotificationStatus.Sent, ProviderMessageId = wamid, AttemptCount = 1, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
			});
			db.SaveChanges();
		}

		var handler = provider.GetRequiredService<IWhatsAppEventHandler>();
		Check.That("composite: the webhook resolves the composite handler", handler is CompositeWhatsAppEventHandler);

		// A Guest House style failure (id not in NotificationMessages) and a notification-service failure.
		handler.OnStatusUpdatedAsync(new WhatsAppStatusUpdate("wamid.guesthouse.1", null, WhatsAppDeliveryState.Failed, DateTimeOffset.UtcNow, 131026, "undeliverable"), CancellationToken.None).GetAwaiter().GetResult();
		handler.OnStatusUpdatedAsync(new WhatsAppStatusUpdate(wamid, null, WhatsAppDeliveryState.Failed, DateTimeOffset.UtcNow, 131049, "x"), CancellationToken.None).GetAwaiter().GetResult();
		using (var scope = provider.CreateScope())
		{
			var row = scope.ServiceProvider.GetRequiredService<AppDbContext>().NotificationMessages.AsNoTracking().Single(m => m.ProviderMessageId == wamid);
			Check.That("composite: the status update reached the receipt handler (row Failed with Meta's code)", row.Status == NotificationStatus.Failed && row.ErrorCode == "131049");
		}
		var loggingCategory = typeof(LoggingWhatsAppEventHandler).FullName!;
		var warnings = capture.Lines.Where(l => l.Category == loggingCategory && l.Level == LogLevel.Warning).Select(l => l.Text).ToList();
		Check.That("composite: the status update reached the logging handler (Guest House failure logged with its code)",
			warnings.Any(w => w.Contains("wamid.guesthouse.1") && w.Contains("131026")), string.Join(" | ", warnings));

		capture.Lines.Clear();
		handler.OnMessageReceivedAsync(new WhatsAppIncomingMessage("wamid.in.1", "919000000000", "text", DateTimeOffset.UtcNow, "hi", true), CancellationToken.None).GetAwaiter().GetResult();
		Check.That("composite: the incoming message reached the logging handler", capture.Lines.Any(l => l.Category == loggingCategory && l.Text.Contains("wamid.in.1")));
		Check.That("composite: the incoming message reached the receipt handler",
			capture.Lines.Any(l => l.Category == typeof(WhatsAppReceiptHandler).FullName && l.Text.Contains("wamid.in.1")));
	}

	private sealed class Recording : IWhatsAppEventHandler
	{
		public int Messages, Statuses;
		public Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken cancellationToken) { Messages++; return Task.CompletedTask; }
		public Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken) { Statuses++; return Task.CompletedTask; }
	}

	private sealed class Throwing(bool synchronously) : IWhatsAppEventHandler
	{
		public Task OnMessageReceivedAsync(WhatsAppIncomingMessage message, CancellationToken cancellationToken) =>
			synchronously ? throw new InvalidOperationException("boom") : Task.FromException(new InvalidOperationException("boom"));
		public Task OnStatusUpdatedAsync(WhatsAppStatusUpdate status, CancellationToken cancellationToken) =>
			synchronously ? throw new InvalidOperationException("boom") : Task.FromException(new InvalidOperationException("boom"));
	}

	private static void WhatsAppComposite_FirstHandlerThrows_SecondStillRuns_AndNothingEscapes()
	{
		foreach (var sync in new[] { true, false })
		{
			var second = new Recording();
			var composite = new CompositeWhatsAppEventHandler(new IWhatsAppEventHandler[] { new Throwing(sync), second }, NullLogger<CompositeWhatsAppEventHandler>.Instance);
			var escaped = false;
			try
			{
				composite.OnStatusUpdatedAsync(new WhatsAppStatusUpdate("w1", null, WhatsAppDeliveryState.Delivered, null, null, null), CancellationToken.None).GetAwaiter().GetResult();
				composite.OnMessageReceivedAsync(new WhatsAppIncomingMessage("w2", "919000000000", "text", null, null, true), CancellationToken.None).GetAwaiter().GetResult();
			}
			catch { escaped = true; }
			var how = sync ? "throws" : "returns a faulted task";
			Check.That($"composite: first handler {how}, nothing escapes", !escaped);
			Check.That($"composite: first handler {how}, the second still gets the status and the message", second.Statuses == 1 && second.Messages == 1);
		}
	}
}
