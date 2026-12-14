using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using SPIC.Notifications.Modules;
using SPIC.WhatsApp.Extensions;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services;
using Spic.Infrastructure.Services.Sms;
using SpicAPI.Controllers;
using SpicAPI.Services;
using SpicAPI.Services.Compliance;

namespace SPIC.RegressionHarness;

/// <summary>
/// Plan 4, Task 12: a missing registration for a class whose constructor changed in Tasks 6 to 10 must fail a test, not
/// fail at runtime. Builds a service provider the way <c>SpicAPI/Program.cs</c> does (in-memory configuration and database,
/// no host, no appsettings file, no network) and creates the six classes the way ASP.NET Core does.
///
/// What is covered: the registration extension methods Program.cs calls (<c>AddSpicSms</c>, <c>AddWhatsAppEventHandlers</c>,
/// <c>AddWhatsAppIntegration</c>, <c>AddSpicNotifications</c>) are the real ones. The registrations that are written inline
/// in Program.cs cannot be reused without starting the host, so this file repeats them, and a second test reads Program.cs
/// as text and checks that each repeated line is still there exactly once (a line renamed or removed fails that test; a
/// line that only changes its lifetime, for example Scoped to Singleton, would also fail it).
/// What is not covered: authentication, MVC, the hosted services' own behaviour, the real PostgreSQL provider, any
/// registration Program.cs makes that these six classes do not need.
/// </summary>
internal static class ModuleMoveWiringTests
{
	public static void Run()
	{
		Console.WriteLine("Module move wiring (DI)");
		Wiring_ProgramHasTheInlineRegistrationsTheTestRepeats();
		Wiring_ChangedClassesResolveFromTheApiRegistrations();
		Wiring_ChangedClassesAreScopedSafe();
	}

	// The inline registrations of SpicAPI/Program.cs that the six classes need, exactly as written there.
	private static readonly string[] InlineLines =
	{
		"builder.Services.AddScoped<SpicAPI.Services.Compliance.ComplianceAccess>();",
		"builder.Services.AddSingleton<SpicAPI.Services.Compliance.ComplianceMailService>();",
		"builder.Services.AddScoped<SpicAPI.Services.Compliance.IComplianceNotifier, SpicAPI.Services.Compliance.ComplianceNotifier>();",
		"builder.Services.AddScoped<ITokenIssuer, TokenIssuer>();",
		"builder.Services.AddSingleton<SpicAPI.Services.FarmerSignupLimiter>();",
		"builder.Services.AddSpicSms(builder.Configuration);",
		"builder.Services.AddWhatsAppEventHandlers();",
		"builder.Services.AddWhatsAppIntegration(builder.Configuration);",
		"builder.Services.AddSpicNotifications(builder.Configuration);",
		"builder.Services.AddScoped<SpicAPI.Services.IGuestHouseWhatsAppNotifier, SpicAPI.Services.GuestHouseWhatsAppNotifier>();",
		"builder.Services.AddScoped<SpicAPI.Services.IWelfareWhatsAppNotifier, SpicAPI.Services.WelfareWhatsAppNotifier>();",
		"builder.Services.AddScoped<IStockReconciliationService, StockReconciliationService>();",
		"builder.Services.AddScoped<IProductStockAvailabilityService, ProductStockAvailabilityService>();",
		"builder.Services.AddScoped<IContactUsMailService, ContactUsMailService>();",
		"builder.Services.AddIdentity<UserInfo, IdentityRole>(options =>",
		".AddEntityFrameworkStores<AppDbContext>()",
		"builder.Services.AddDbContext<AppDbContext>(options =>",
	};

	private static void Wiring_ProgramHasTheInlineRegistrationsTheTestRepeats()
	{
		var program = File.ReadAllText(Path.Combine(FindRepoRoot(), "SpicAPI/Program.cs"));
		foreach (var line in InlineLines)
			Check.Equal($"Program.cs holds once: {line}", 1, Count(program, line));
		Check.Equal("Program.cs: the GuestHouseWhatsApp options are bound from their section", 1,
			Count(program, "builder.Services.Configure<SpicAPI.Services.GuestHouseWhatsAppOptions>("));
		Check.Equal("Program.cs: the WelfareWhatsApp options are bound from their section", 1,
			Count(program, "builder.Services.Configure<SpicAPI.Services.WelfareWhatsAppOptions>("));
		Check.Equal("Program.cs: the ContactUsMail options are bound from their section", 1,
			Count(program, "builder.Services.Configure<ContactUsMailOptions>("));
	}

	private static ServiceProvider BuildApiProvider()
	{
		// In-memory values only. The Jwt key is a made-up string for this test, not a real key.
		var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
		{
			["Notifications:MaxRetries"] = "5",
			["Sms:Provider"] = "Log",
			["Jwt:Key"] = "wiring-test-only-key-not-a-secret-0123456789",
		}).Build();

		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton<IHostEnvironment>(new DevEnvironment());
		services.AddSingleton<IConfiguration>(config);

		// Database and Identity: the same calls as Program.cs, over the in-memory provider.
		var dbName = Guid.NewGuid().ToString();
		services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
		services.AddIdentity<UserInfo, IdentityRole>().AddEntityFrameworkStores<AppDbContext>().AddDefaultTokenProviders();

		// Inline registrations of Program.cs that the six classes need.
		services.AddScoped<ComplianceAccess>();
		services.AddSingleton<ComplianceMailService>();
		services.AddScoped<IComplianceNotifier, ComplianceNotifier>();
		services.AddScoped<ITokenIssuer, TokenIssuer>();
		services.AddSingleton<FarmerSignupLimiter>();
		services.AddScoped<IStockReconciliationService, StockReconciliationService>();
		services.AddScoped<IProductStockAvailabilityService, ProductStockAvailabilityService>();
		services.Configure<ContactUsMailOptions>(config.GetSection(ContactUsMailOptions.SectionName));
		services.AddScoped<IContactUsMailService, ContactUsMailService>();
		services.Configure<GuestHouseWhatsAppOptions>(config.GetSection(GuestHouseWhatsAppOptions.SectionName));
		services.AddScoped<IGuestHouseWhatsAppNotifier, GuestHouseWhatsAppNotifier>();
		services.Configure<WelfareWhatsAppOptions>(config.GetSection(WelfareWhatsAppOptions.SectionName));
		services.AddScoped<IWelfareWhatsAppNotifier, WelfareWhatsAppNotifier>();

		// The registration extensions Program.cs calls (the real ones), in Program.cs's order.
		services.AddSpicSms(config);
		services.AddWhatsAppEventHandlers();
		services.AddWhatsAppIntegration(config);
		services.AddSpicNotifications(config);

		return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
	}

	private static void Wiring_ChangedClassesResolveFromTheApiRegistrations()
	{
		using var provider = BuildApiProvider();
		using var scope = provider.CreateScope();
		var sp = scope.ServiceProvider;

		// Services DI hands out: a missing registration is an exception from GetRequiredService.
		Check.That("DI: IComplianceNotifier resolves to ComplianceNotifier", Resolves(() => sp.GetRequiredService<IComplianceNotifier>() is ComplianceNotifier));
		Check.That("DI: IGuestHouseWhatsAppNotifier resolves to GuestHouseWhatsAppNotifier",
			Resolves(() => sp.GetRequiredService<IGuestHouseWhatsAppNotifier>() is GuestHouseWhatsAppNotifier));
		Check.That("DI: IWelfareWhatsAppNotifier resolves to WelfareWhatsAppNotifier",
			Resolves(() => sp.GetRequiredService<IWelfareWhatsAppNotifier>() is WelfareWhatsAppNotifier));

		// Controllers are not in the container: MVC creates them with ActivatorUtilities over the request's service provider,
		// which is what this does, so an unregistered constructor argument throws here as it would on the first request.
		Check.That("DI: ContactUsController can be created", Resolves(() => ActivatorUtilities.CreateInstance<ContactUsController>(sp) != null));
		Check.That("DI: StockReconciliationController can be created", Resolves(() => ActivatorUtilities.CreateInstance<StockReconciliationController>(sp) != null));
		Check.That("DI: FarmerAuthController can be created", Resolves(() => ActivatorUtilities.CreateInstance<FarmerAuthController>(sp) != null));

		// The pieces the Task 6 to 10 constructors added, each one resolved on its own.
		Check.That("DI: INotificationService is registered", Resolves(() => sp.GetRequiredService<INotificationService>() is NotificationService));
		Check.That("DI: INotificationModuleSwitch is registered and starts off for every module",
			Resolves(() => { var m = sp.GetRequiredService<INotificationModuleSwitch>(); return !m.IsOn(NotificationModules.GuestHouse) && !m.IsOn(NotificationModules.FarmerOtp); }));
		Check.That("DI: ISmsSender is registered", Resolves(() => sp.GetRequiredService<ISmsSender>() != null));
		Check.That("DI: IContactUsMailService is registered", Resolves(() => sp.GetRequiredService<IContactUsMailService>() != null));
		Check.That("DI: ITokenIssuer is registered", Resolves(() => sp.GetRequiredService<ITokenIssuer>() != null));
		Check.That("DI: UserManager<UserInfo> is registered", Resolves(() => sp.GetRequiredService<UserManager<UserInfo>>() != null));
	}

	private static void Wiring_ChangedClassesAreScopedSafe()
	{
		// ValidateScopes: the singleton ComplianceMailService must not capture a scoped service, and the scoped notifiers may
		// use the scoped INotificationService. Two scopes give two different notifiers.
		using var provider = BuildApiProvider();
		using var a = provider.CreateScope();
		using var b = provider.CreateScope();
		var first = a.ServiceProvider.GetRequiredService<IGuestHouseWhatsAppNotifier>();
		var second = b.ServiceProvider.GetRequiredService<IGuestHouseWhatsAppNotifier>();
		Check.That("DI: the Guest House notifier is one per scope", !ReferenceEquals(first, second));
		Check.That("DI: the singleton Compliance mail service is the same in every scope",
			ReferenceEquals(a.ServiceProvider.GetRequiredService<ComplianceMailService>(), b.ServiceProvider.GetRequiredService<ComplianceMailService>()));
		Check.That("DI: the module switch is a singleton",
			ReferenceEquals(a.ServiceProvider.GetRequiredService<INotificationModuleSwitch>(), b.ServiceProvider.GetRequiredService<INotificationModuleSwitch>()));
	}

	private static bool Resolves(Func<bool> make)
	{
		try { return make(); }
		catch (Exception ex)
		{
			Console.WriteLine($"        {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
			return false;
		}
	}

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

	private sealed class DevEnvironment : IHostEnvironment
	{
		public string EnvironmentName { get; set; } = Environments.Development;
		public string ApplicationName { get; set; } = "SpicAPI";
		public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
		public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
	}
}
