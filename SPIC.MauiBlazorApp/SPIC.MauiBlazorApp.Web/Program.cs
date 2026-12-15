using System.Reflection;
using Microsoft.AspNetCore.Components.Server.Circuits;
using SPIC.Core.Entities;
using SPIC.MauiBlazorApp.Shared.Services;
using SPIC.MauiBlazorApp.Shared.Services.Telemetry;
using SPIC.MauiBlazorApp.Web.Components;
using SPIC.MauiBlazorApp.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using System.IO;

var builder = WebApplication.CreateBuilder(args);

var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("SPIC");

// Several replicas run behind the Azure load balancer; they must share the
// data-protection key ring or antiforgery tokens issued by one replica are
// rejected by another. DataProtection:KeysPath points at a mounted share.
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    Directory.CreateDirectory(dataProtectionKeysPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

builder.Services.AddHealthChecks();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(options =>
    {
        // A user whose connection drops (mobile network, laptop sleep) keeps the page and
        // the half-filled form on the server for 30 minutes; the browser retries for as long
        // (see Blazor.start in App.razor). Default was 3 minutes / 100 circuits.
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(30);
        options.DisconnectedCircuitMaxRetained = 500;
    })
    .AddHubOptions(options =>
    {
        options.MaximumReceiveMessageSize = 100 * 1024 * 1024; // 100 MB

        // Keep the SignalR heartbeat in step with Blazor Server's default
        // keep-alive and let the client/server tolerate short network or
        // proxy interruptions, so a brief stall no longer tears the circuit
        // down and forces the "Rejoining the server..." reconnect flow.
        options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        options.ClientTimeoutInterval = TimeSpan.FromSeconds(100);
    });

// Add device-specific services used by the SPIC.MauiBlazorApp.Shared project
builder.Services.AddSingleton<IFormFactor, FormFactor>();
builder.Services.AddScoped<ISessionStore, BrowserSessionStore>();
builder.Services.AddScoped<FileDownloadService>();
builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<ConnectivityState>();
builder.Services.AddScoped<LoginState>();
// Android-hardware-back-button bridge (see its own doc comment) - registered here too purely
// because MainLayout.razor is shared between both hosts and injects it; it's a no-op on the Web
// host since nothing ever calls DeviceInterop's native-only JSInvokable bridge from a browser.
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
// Pannai Seithi Receipt Management (2026-12-05): UI-only prototype state, in-memory per session -
// see PannaiSeithiMockState.cs header. No backend module exists for this yet.
builder.Services.AddScoped<PannaiSeithiMockState>();
builder.Services.AddScoped<FarmerConnectApi>();
builder.Services.AddScoped<FarmerAreaApi>();
builder.Services.AddScoped<FarmerFertilizerApi>();
builder.Services.AddScoped<FarmerAssistantApi>();
builder.Services.AddScoped<FarmerLeafCheckApi>();
builder.Services.AddScoped<FarmerYieldApi>();

// Usage + error telemetry (docs/metrics-telemetry-plan.md): the app / version header on every API
// call, page views and client errors per circuit, and anything this host logs at Error or above.
const string DefaultApiBaseUrl = "https://spicapi.apmiot.com/";
builder.Services.AddSingleton(new ClientInfo(TelemetryApp.Web,
    typeof(SPIC.MauiBlazorApp.Shared._Imports).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion));
builder.Services.AddSingleton<TelemetryCircuitRegistry>();
builder.Services.AddScoped<ClientTelemetry>();
// Routes.razor's AppUpdatePrompt needs it; it does nothing on the Web host (docs/app-updates.md).
builder.Services.AddScoped<AppUpdateService>();
builder.Services.AddScoped<CircuitHandler, TelemetryCircuitHandler>();
// Farmer portal OTP: pass each browser's IP to the API (Services/FarmerClientIp.cs) so its per-IP
// limit is per farmer rather than one bucket for the whole web portal.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<BrowserClientIp>();
builder.Services.AddScoped<CircuitHandler, BrowserClientIpCircuitHandler>();
builder.Logging.Services.AddSingleton<ILoggerProvider>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    return new TelemetryLoggerProvider(
        sp.GetRequiredService<ClientInfo>(),
        sp.GetRequiredService<TelemetryCircuitRegistry>(),
        config["ApiBaseUrl"] ?? DefaultApiBaseUrl,
        TelemetrySource.WebHost,
        config["Telemetry:IngestKey"]);
});

// ADD THIS
builder.Services.AddSingleton(new PlatformService
{
    IsWeb = true
});
// Leaf check "Take a photo": mobile browsers honour capture="environment" (recheck fix U2: no native camera here).
builder.Services.AddSingleton<INativeCamera, NoNativeCamera>();
builder.Services.AddTransient<AuthHttpMessageHandler>();
builder.Services.AddScoped(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var baseUrl = config["ApiBaseUrl"] ?? DefaultApiBaseUrl;
    var httpClientHandler = new HttpClientHandler();
    if (builder.Environment.IsDevelopment()
        && Uri.TryCreate(baseUrl, UriKind.Absolute, out var apiUri)
        && apiUri.IsLoopback
        && apiUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
    {
        httpClientHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
    }
    var handler = sp.GetRequiredService<AuthHttpMessageHandler>();
    // Farmer OTP request only: adds the browser IP + FarmerPortal:TrustedClientKey (no-op when the key is empty).
    handler.InnerHandler = new FarmerClientIpHandler(sp.GetRequiredService<BrowserClientIp>(), config["FarmerPortal:TrustedClientKey"])
    {
        InnerHandler = httpClientHandler
    };
    //var baseUrl = config["ApiBaseUrl"] ?? "https://previewspicapi.apmiot.com/";
    // var baseUrl = config["ApiBaseUrl"] ?? "https://localhost:7032/";
    return new HttpClient(handler)
    {
        BaseAddress = new Uri(baseUrl),
        Timeout = TimeSpan.FromMinutes(60)
    };
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
// ============================================================
// MAINTENANCE MODE
// ============================================================

app.Use(async (context, next) =>
{
    var maintenanceEnabled =
        app.Configuration.GetValue<bool>("MaintenanceMode:Enabled");

    if (maintenanceEnabled)
    {
        var maintenancePage =
            app.Configuration["MaintenanceMode:Page"]
            ?? "unavailable.html";

        var filePath = Path.Combine(
            app.Environment.WebRootPath,
            maintenancePage);

        if (File.Exists(filePath))
        {
            context.Response.StatusCode =
                StatusCodes.Status503ServiceUnavailable;

            context.Response.ContentType =
                "text/html; charset=utf-8";

            context.Response.Headers.RetryAfter = "300";

            await context.Response.SendFileAsync(filePath);
            return;
        }

        context.Response.StatusCode =
            StatusCodes.Status503ServiceUnavailable;

        await context.Response.WriteAsync(
            "Service temporarily unavailable.");

        return;
    }

    // Maintenance OFF means continue previous application normally
    await next();
});

app.UseAntiforgery();

// Explicitly enable persistent WebSocket transport for interactive server
// circuits, with a 15s ping keep-alive so the connection stays alive through
// proxy/IIS idle timeouts instead of dropping and showing the reconnect UI.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

app.MapStaticAssets();
app.MapHealthChecks("/health");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddAdditionalAssemblies(
        typeof(SPIC.MauiBlazorApp.Shared._Imports).Assembly);
    
app.Run();
