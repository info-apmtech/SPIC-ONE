using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Channels.Apns;
using SPIC.Notifications.Channels.Fcm;
using SPIC.Notifications.Channels.Push;
using SPIC.Notifications.Channels.WhatsApp;
using SPIC.Notifications.Channels.WebPush;
using SPIC.Notifications.Channels.Windows;
using SPIC.WhatsApp.Extensions;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services.Sms;
using SpicAPI.Services;

namespace SPIC.RegressionHarness;

/// <summary>Plan 2, Task 6: the push channels' DI wiring, the committed configuration (no secrets, push still off) and the HTTP clients.</summary>
internal static class NotificationPushWiringTests
{
	public static void Run()
	{
		Console.WriteLine("Notification push wiring and configuration");
		Wiring_DiResolvesSevenChannels();
		Wiring_PushChannelsAreConfiguredOnlyWhenCredentialsExist();
		Wiring_NoPushSecretsInAppsettings();
		Wiring_AppsettingsHasNonSecretPushKeys();
		Wiring_PushHttpClientsDoNotFollowRedirects();
	}

	private sealed class Env : IHostEnvironment
	{
		public string EnvironmentName { get; set; } = Environments.Development;
		public string ApplicationName { get; set; } = "SpicAPI";
		public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
	}

	private static string RepoRoot()
	{
		var dir = new DirectoryInfo(AppContext.BaseDirectory);
		while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpicOne.sln"))) dir = dir.Parent;
		return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
	}

	private static ServiceProvider Build(IDictionary<string, string?>? settings = null)
	{
		var all = new Dictionary<string, string?> { ["Sms:Provider"] = "Log" };
		foreach (var (k, v) in settings ?? new Dictionary<string, string?>()) all[k] = v;
		var config = new ConfigurationBuilder().AddInMemoryCollection(all).Build();
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<IHostEnvironment>(new Env());
		services.AddSingleton<IConfiguration>(config);
		var dbName = Guid.NewGuid().ToString();
		services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
		// Same order as Program.cs.
		services.AddSpicSms(config);
		services.AddWhatsAppEventHandlers();
		services.AddWhatsAppIntegration(config);
		services.AddSpicNotifications(config);
		return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
	}

	private static void Wiring_DiResolvesSevenChannels()
	{
		using var provider = Build();
		using var scope = provider.CreateScope();
		var channels = scope.ServiceProvider.GetServices<INotificationChannel>().ToList();
		Check.Equal("seven channels", 7, channels.Count);
		Check.Equal("seven distinct kinds", 7, channels.Select(c => c.Kind).Distinct().Count());
		var push = channels.Where(c => c.Kind is NotificationChannelKind.Fcm or NotificationChannelKind.Apns or NotificationChannelKind.WebPush or NotificationChannelKind.Windows).ToList();
		Check.Equal("four push channels", 4, push.Count);
		Check.That("push channels resend after a crash", push.All(c => c.ResendAfterCrash));
		Check.That("push channels are not configured with empty config", push.All(c => !c.IsConfigured));
		Check.That("IPushTransport resolves", scope.ServiceProvider.GetService<IPushTransport>() != null);
		Check.That("IPushDeviceStore resolves", scope.ServiceProvider.GetService<IPushDeviceStore>() != null);
		Check.That("the option sections bind", scope.ServiceProvider.GetService<IOptionsMonitor<FcmOptions>>() != null && scope.ServiceProvider.GetService<IOptionsMonitor<ApnsOptions>>() != null
			&& scope.ServiceProvider.GetService<IOptionsMonitor<WebPushOptions>>() != null && scope.ServiceProvider.GetService<IOptionsMonitor<WindowsPushOptions>>() != null
			&& scope.ServiceProvider.GetService<IOptionsMonitor<PushOptions>>() != null);
	}

	private static void Wiring_PushChannelsAreConfiguredOnlyWhenCredentialsExist()
	{
		using var provider = Build(new Dictionary<string, string?>
		{
			["Notifications:Windows:TenantId"] = "contoso.onmicrosoft.com",
			["Notifications:Windows:ClientId"] = "00000000-0000-0000-0000-000000000001",
			["Notifications:Windows:ClientSecret"] = "test-secret",
		});
		using var scope = provider.CreateScope();
		var channels = scope.ServiceProvider.GetServices<INotificationChannel>().ToDictionary(c => c.Kind);
		Check.That("Windows is configured once tenant, client and secret exist", channels[NotificationChannelKind.Windows].IsConfigured);
		Check.That("the others stay unconfigured", !channels[NotificationChannelKind.Fcm].IsConfigured && !channels[NotificationChannelKind.Apns].IsConfigured && !channels[NotificationChannelKind.WebPush].IsConfigured);
	}

	private static void Wiring_NoPushSecretsInAppsettings()
	{
		var dir = Path.Combine(RepoRoot(), "SpicAPI");
		var files = Directory.GetFiles(dir, "appsettings*.json");
		Check.That("at least appsettings.json and appsettings.Development.json are checked", files.Length >= 2);
		foreach (var file in files)
		{
			var name = Path.GetFileName(file);
			var cfg = new ConfigurationBuilder().AddJsonFile(file, optional: false).Build();
			foreach (var key in new[] { "Notifications:Fcm:ServiceAccountJson", "Notifications:Apns:PrivateKey", "Notifications:WebPush:PrivateKey", "Notifications:Windows:ClientSecret" })
				Check.That($"{name}: {key} is absent", string.IsNullOrEmpty(cfg[key]) && !cfg.GetSection(key).Exists());
			var o = new NotificationOptions();
			cfg.GetSection(NotificationOptions.SectionName).Bind(o);
			foreach (var kind in new[] { NotificationChannelKind.Fcm, NotificationChannelKind.Apns, NotificationChannelKind.WebPush, NotificationChannelKind.Windows })
				Check.That($"{name}: {kind} stays off", !o.IsChannelEnabled(kind));
		}
	}

	private static void Wiring_AppsettingsHasNonSecretPushKeys()
	{
		var cfg = new ConfigurationBuilder().AddJsonFile(Path.Combine(RepoRoot(), "SpicAPI", "appsettings.json"), optional: false).Build();
		Check.Equal("Push:DefaultTimeToLiveHours is 72", "72", cfg["Notifications:Push:DefaultTimeToLiveHours"]);
		foreach (var key in new[] { "Fcm:ProjectId", "Apns:KeyId", "Apns:TeamId", "Apns:BundleId", "Apns:UseSandbox", "WebPush:Subject", "WebPush:PublicKey", "Windows:TenantId", "Windows:ClientId" })
			Check.That($"Notifications:{key} is listed (non-secret)", cfg.GetSection("Notifications:" + key).Exists());
		Check.Equal("Apns:UseSandbox is false", "False", cfg["Notifications:Apns:UseSandbox"]);
		var push = new PushOptions();
		cfg.GetSection(PushOptions.SectionName).Bind(push);
		Check.Equal("Push options bind to 72 hours", 72, push.DefaultTimeToLiveHours);
	}

	/// <summary>A builder that records the handler the client factory's actions configure; nothing is sent.</summary>
	private sealed class ProbeBuilder(IServiceProvider services) : HttpMessageHandlerBuilder
	{
		private HttpMessageHandler? _primary;
		public override string? Name { get; set; }
		public override HttpMessageHandler PrimaryHandler { get => _primary ??= new HttpClientHandler(); set => _primary = value; }
		public override IList<DelegatingHandler> AdditionalHandlers { get; } = new List<DelegatingHandler>();
		public override IServiceProvider Services { get; } = services;
		public override HttpMessageHandler Build() => PrimaryHandler;
	}

	private static void Wiring_PushHttpClientsDoNotFollowRedirects()
	{
		using var provider = Build();
		var monitor = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();
		foreach (var name in new[] { PushHttpClients.Fcm, PushHttpClients.Apns, PushHttpClients.WebPush, PushHttpClients.Wns, PushHttpClients.OAuth })
		{
			var builder = new ProbeBuilder(provider) { Name = name };
			foreach (var action in monitor.Get(name).HttpMessageHandlerBuilderActions) action(builder);
			var redirects = builder.PrimaryHandler switch
			{
				SocketsHttpHandler s => (bool?)s.AllowAutoRedirect,
				HttpClientHandler h => h.AllowAutoRedirect,
				_ => null,
			};
			Check.That($"{name}: the primary handler is a configured one", builder.PrimaryHandler is SocketsHttpHandler);
			Check.Equal($"{name}: AllowAutoRedirect is false", false, redirects);
		}
	}
}
