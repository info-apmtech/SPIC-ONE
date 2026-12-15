using System.Reflection;
using Microsoft.Extensions.Logging;
using SPIC.MauiBlazorApp.Services;
using SPIC.Core.Entities;
using SPIC.MauiBlazorApp.Shared.Services;
using SPIC.MauiBlazorApp.Shared.Services.Telemetry;
#if MAUI_DEVFLOW
using Microsoft.Maui.DevFlow.Agent;
using Microsoft.Maui.DevFlow.Blazor;
#endif

namespace SPIC.MauiBlazorApp
{
    public static class MauiProgram
    {
        /// <summary>
        /// Set at build time with -p:SpicApiBaseUrl=... (see the csproj); defaults to production.
        /// </summary>
        public static string ApiBaseUrl { get; } =
            typeof(MauiProgram).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "SpicApiBaseUrl")?.Value
            ?? "https://api.spicone.in/";

        public static MauiApp CreateMauiApp()
        {
            var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "startup_log.txt");
            void Log(string msg) { try { File.AppendAllText(logPath, $"[{DateTime.UtcNow:O}] {msg}\n"); } catch { } }

            Log("MauiProgram.CreateMauiApp: starting");
            Log($"MauiProgram.CreateMauiApp: ApiBaseUrl = '{ApiBaseUrl}'");
            var builder = MauiApp.CreateBuilder();

            try
            {
                Log("MauiProgram.CreateMauiApp: UseMauiApp<App>() starting");
                builder.UseMauiApp<App>();
                Log("MauiProgram.CreateMauiApp: UseMauiApp<App>() succeeded");
#if MAUI_DEVFLOW
                builder.AddMauiDevFlowAgent();
#endif
            }
            catch (Exception ex)
            {
                Log($"MauiProgram.CreateMauiApp: UseMauiApp FAILED: {ex.GetType().FullName}: {ex.Message}\nInner: {ex.InnerException}\nStack: {ex.StackTrace}");
                throw;
            }

            Log("MauiProgram.CreateMauiApp: ConfigureFonts");
            builder.ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
            });

            Log("MauiProgram.CreateMauiApp: Registering base services");
            // Add device-specific services used by the SPIC.MauiBlazorApp.Shared project
            builder.Services.AddSingleton<IFormFactor, FormFactor>();
            builder.Services.AddSingleton<ISessionStore, SecureSessionStore>();
            builder.Services.AddScoped<FileDownloadService>();
            builder.Services.AddScoped<ToastService>();
            builder.Services.AddScoped<ConnectivityState>();

            Log("MauiProgram.CreateMauiApp: AddMauiBlazorWebView()");
            builder.Services.AddMauiBlazorWebView();
#if MAUI_DEVFLOW
            builder.AddMauiBlazorDevFlowTools();
#endif
			builder.Services.AddScoped<LoginState>();
			builder.Services.AddScoped<NavHistoryService>();
			builder.Services.AddScoped<FieldAttendanceState>();
			// Shell state shared by MainLayout and the parameterless Components/Shell components.
			builder.Services.AddScoped<ShellSession>();
			builder.Services.AddScoped<LoadingService>();
			builder.Services.AddScoped<AppSearchState>();
			builder.Services.AddScoped<LookupCacheService>();
			builder.Services.AddScoped<GuestHouseBookingState>();
			builder.Services.AddScoped<DigitalLibraryApi>();
			builder.Services.AddScoped<CommunityApi>();
			builder.Services.AddScoped<SasApi>();
			builder.Services.AddScoped<PublicityApi>();
			builder.Services.AddScoped<ComplianceApi>();
			builder.Services.AddScoped<ComplianceNotificationState>();
			builder.Services.AddScoped<PublicityNotificationState>();
			builder.Services.AddScoped<SasPaymentApi>();
			builder.Services.AddScoped<LabApi>();
			builder.Services.AddScoped<MetricsApi>();
			builder.Services.AddScoped<NotificationAdminApi>();
			builder.Services.AddScoped<JMDOAttendanceApi>();
			builder.Services.AddScoped<JMDOTrackingApi>();
			// Help Desk: guides embedded in SPIC.Core, filtered per user, language remembered per device.
			builder.Services.AddSingleton(SPIC.Core.Help.HelpLibrary.FromEmbedded());
			builder.Services.AddScoped<HelpCatalog>();
			builder.Services.AddScoped<HelpLanguageState>();
			builder.Services.AddScoped<HelpProgressState>();
			builder.Services.AddScoped<HelpTourState>();
			builder.Services.AddScoped<HelpPanelState>();
			builder.Services.AddScoped<HelpApi>();
			builder.Services.AddScoped<JmdoTrackingClientLoop>();
			// Farmer portal (docs/farmer-portal.md): OTP sign-in + profile calls and the farmer's profile state.
			builder.Services.AddScoped<FarmerApi>();
			builder.Services.AddScoped<FarmerSession>();
			// Pannai Seithi Receipt Management (2026-12-05): UI-only prototype state, in-memory per
			// session - see PannaiSeithiMockState.cs header. No backend module exists for this yet.
			builder.Services.AddScoped<PannaiSeithiMockState>();
			builder.Services.AddScoped<FarmerConnectApi>();
			builder.Services.AddScoped<FarmerAreaApi>();
			builder.Services.AddScoped<FarmerFertilizerApi>();
			builder.Services.AddScoped<FarmerAssistantApi>();
			builder.Services.AddScoped<FarmerLeafCheckApi>();
			builder.Services.AddScoped<FarmerYieldApi>();

			// Usage + error telemetry (docs/metrics-telemetry-plan.md): the app / version header on
			// every API call, page views and client errors, and anything the app logs at Error+.
			builder.Services.AddSingleton(new ClientInfo(CurrentApp(), AppInfo.Current.VersionString));
			builder.Services.AddSingleton<TelemetryCircuitRegistry>();
			builder.Services.AddScoped<ClientTelemetry>();
			// Update check against api/AppUpdate (docs/app-updates.md); shown by AppUpdatePrompt in Routes.razor.
			builder.Services.AddScoped<AppUpdateService>();
			builder.Logging.Services.AddSingleton<ILoggerProvider>(sp => new TelemetryLoggerProvider(
				sp.GetRequiredService<ClientInfo>(),
				sp.GetRequiredService<TelemetryCircuitRegistry>(),
				ApiBaseUrl,
				TelemetrySource.Client));

			// ADD THIS
			builder.Services.AddSingleton(new PlatformService
            {
                IsWeb = false
            });
            // Leaf check "Take a photo": MediaPicker on Android, the file input elsewhere (recheck fix U2).
            builder.Services.AddSingleton<INativeCamera, SPIC.MauiBlazorApp.Services.MauiCamera>();
            builder.Services.AddTransient<AuthHttpMessageHandler>();
            builder.Services.AddScoped(sp =>
            {
                var handler = sp.GetRequiredService<AuthHttpMessageHandler>();
                handler.InnerHandler = new HttpClientHandler();
                return new HttpClient(handler)
                {
                    // Build-time setting: -p:SpicApiBaseUrl=... (see csproj); defaults to production.
                    BaseAddress = new Uri(ApiBaseUrl),
                    Timeout = TimeSpan.FromMinutes(30)
                };
            });

#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
            builder.Logging.AddDebug();
#endif

            // Wire native persistent GPS interval preferences
            GpsTrackingConfiguration.OnGetNativeInterval = () =>
            {
                try { return Preferences.Default.Get("GpsTrackingIntervalSeconds", 10); }
                catch { return 10; }
            };
            GpsTrackingConfiguration.OnSaveNativeInterval = (val) =>
            {
                try { Preferences.Default.Set("GpsTrackingIntervalSeconds", val); }
                catch { }
            };

            Log("MauiProgram.CreateMauiApp: Calling builder.Build()");
            var app = builder.Build();
            Log("MauiProgram.CreateMauiApp: builder.Build() complete");
            return app;
        }

        private static TelemetryApp CurrentApp()
        {
            var platform = DeviceInfo.Platform;
            if (platform == DevicePlatform.Android) return TelemetryApp.Android;
            if (platform == DevicePlatform.iOS) return TelemetryApp.iOS;
            if (platform == DevicePlatform.WinUI) return TelemetryApp.Windows;
            if (platform == DevicePlatform.MacCatalyst || platform == DevicePlatform.macOS) return TelemetryApp.MacCatalyst;
            return TelemetryApp.Unknown;
        }
    }
}