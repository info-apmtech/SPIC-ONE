using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Spic.Infrastructure.Data;
using Spic.Infrastructure.Services;
using Spic.Infrastructure.Services.Assistant;
using Spic.Infrastructure.Services.Help;
using Spic.Infrastructure.Services.Lab;
using Spic.Infrastructure.Services.LabReports;
using Spic.Infrastructure.Services.Payments;
using Spic.Infrastructure.Services.Sms;
using Spic.Infrastructure.Services.Telemetry;
using Microsoft.AspNetCore.Routing;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using SPIC.Notifications;
using SPIC.WhatsApp.Extensions;
using SpicAPI.Services;
using System.Security.Claims;
using System.Text;

AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

// QuestPDF looks for font files the first time a PDF needs them. By default it searches the whole
// app folder, which in Azure includes the mounted Azure Files shares (Uploads, wwwroot/uploads,
// PrivateUploads, keys). Every API start then listed every upload folder: hundreds of thousands
// of billed file-share operations and minutes of startup. Search only the two folders that hold
// fonts: LatoFont (QuestPDF's default font) and Fonts (lab report scripts, see LabFonts).
QuestPDF.Settings.FontDiscoveryPaths.Clear();
QuestPDF.Settings.FontDiscoveryPaths.Add(Path.Combine(AppContext.BaseDirectory, "LatoFont"));
QuestPDF.Settings.FontDiscoveryPaths.Add(Path.Combine(AppContext.BaseDirectory, "Fonts"));

var builder = WebApplication.CreateBuilder(args);

// Farmer portal hardening (docs/farmer-portal.md): a Farmer JWT comes from open phone sign-up, so the
// Farmer role is denied by default on every signed-in endpoint not marked [FarmerAccess]. Anonymous
// endpoints and every staff / dealer caller are untouched (SpicAPI/Controllers/FarmerAccessAttribute.cs).
builder.Services.AddControllers(o => o.Filters.Add<SpicAPI.Controllers.FarmerDenyByDefaultFilter>());
builder.Services.AddHttpClient();
builder.Services.AddHttpContextAccessor();
builder.Services.AddHealthChecks();
// Issue Tracker (docs/issue-tracker.md): saves issues and their private screenshots.
builder.Services.AddScoped<SpicAPI.Services.IssueTrackerStore>();

// In Azure the API runs as several replicas. Data-protection keys (Identity
// tokens) must be shared between them, so when DataProtection:KeysPath is
// configured the key ring is persisted to that (mounted) folder. Without the
// setting the default per-machine key ring is used, exactly as before.
var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    Directory.CreateDirectory(dataProtectionKeysPath);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));
}

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        b =>
        {
            b.MigrationsAssembly("Spic.Infrastructure");
            b.CommandTimeout(600);
        }));

// IFMS automation uses a separate database. The API reads the IFMS data but
// the portal and automation retain separate ownership of their own tables.
//
// The IFMS database sits on another host across the internet. Pooled
// connections to it go stale (the first command after a quiet spell failed
// with "Exception while writing to stream" on 8 Oct 2026, which the relay
// phone saw as a dead server), so keep them alive, drop idle ones early,
// and retry the transient failures that remain.
var ifmsConnection = new Npgsql.NpgsqlConnectionStringBuilder(
    builder.Configuration.GetConnectionString("IfmsConnection")
        ?? builder.Configuration.GetConnectionString("DefaultConnection"));
if (ifmsConnection.KeepAlive == 0) ifmsConnection.KeepAlive = 30;
if (ifmsConnection.ConnectionIdleLifetime == 300) ifmsConnection.ConnectionIdleLifetime = 60;

builder.Services.AddDbContext<IfmsDbContext>(options =>
    options.UseNpgsql(
        ifmsConnection.ConnectionString,
        b =>
        {
            b.MigrationsAssembly("Spic.Infrastructure");
            b.CommandTimeout(600);
            b.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null);
        }));

builder.Services.AddIdentity<UserInfo, IdentityRole>(options =>
{
    options.Password.RequireDigit = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequiredLength = 8;
    // Only farmer logins count wrong passwords (AuthenticationController.Login), so this only ever locks farmers.
    options.Lockout.MaxFailedAccessAttempts = SPIC.Core.FarmerPortal.FarmerSignupRules.MaxFailedPasswords;
    options.Lockout.DefaultLockoutTimeSpan = SPIC.Core.FarmerPortal.FarmerSignupRules.LockoutDuration;
    options.User.RequireUniqueEmail = false;
    options.User.AllowedUserNameCharacters =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

builder.Services.AddScoped<IUserService, UserService>();
// Compliance module: page permission, stage designation and state-scope rules.
builder.Services.AddScoped<SpicAPI.Services.Compliance.ComplianceAccess>();
builder.Services.AddScoped<SpicAPI.Services.Compliance.ComplianceCertificateService>();
// Compliance notifications: in-app rows + email on a background task (mail is skipped and logged without an Alerts:Email host).
builder.Services.AddSingleton<SpicAPI.Services.Compliance.ComplianceMailService>();
builder.Services.AddScoped<SpicAPI.Services.Compliance.IComplianceNotifier, SpicAPI.Services.Compliance.ComplianceNotifier>();
builder.Services.AddScoped<SpicAPI.Services.Compliance.ComplianceInsightsService>();
builder.Services.AddScoped<SpicAPI.Services.Compliance.ComplianceExpiryScanner>();
// Daily Compliance expiry notices (Compliance:ExpiryJobEnabled, default false: off unless set to true).
builder.Services.AddHostedService<SpicAPI.Services.Compliance.ComplianceExpiryService>();
// JWT + refresh token issuing, shared by the username/password login and the farmer OTP login.
builder.Services.AddScoped<ITokenIssuer, TokenIssuer>();
// Outside notification door: in-memory per-client one-minute rate limit (per replica).
builder.Services.AddSingleton<SpicAPI.Notifications.NotifyRateLimiter>();

// Farmer password sign-up: in-memory per-IP / all-sign-ups hourly caps (FarmerPortal:Signup*HourlyCap).
builder.Services.AddSingleton<SpicAPI.Services.FarmerSignupLimiter>();
// Farmer password logins: at most 5 checks per user per 15 minutes, even in parallel (final review F5).
builder.Services.AddSingleton<SpicAPI.Services.FarmerLoginThrottle>();
// Farmer portal OTP SMS (docs/farmer-portal.md): Sms:Provider = Log (default) | Msg91.
builder.Services.AddSpicSms(builder.Configuration);
// WhatsApp webhook events go to a composite handler: first the notification service's receipt handler (Delivered /
// Read / Failed onto NotificationMessages), then the library's logging handler, which keeps logging every status, including
// Guest House and Welfare delivery failures with Meta's error code. Registered BEFORE AddWhatsAppIntegration, which only
// TryAdds the logging handler as its default (SpicAPI/Services/CompositeWhatsAppEventHandler.cs).
builder.Services.AddWhatsAppEventHandlers();
// WhatsApp Cloud API: webhook verification / events and message sending (SPIC.WhatsApp, "WhatsApp" section).
builder.Services.AddWhatsAppIntegration(builder.Configuration);
// Notification service (docs/notification-service.md): outbox, Email / SMS / WhatsApp channels ("Notifications" section;
// the channels keep reading Alerts:Email, Sms and WhatsApp), the dispatcher loop and the daily log clean-up.
builder.Services.AddSpicNotifications(builder.Configuration);
builder.Services.AddHostedService<SPIC.Notifications.Dispatch.NotificationDispatcher>();
builder.Services.AddHostedService<SPIC.Notifications.Retention.NotificationRetentionService>();
// Administrator's screen over the outbox (api/NotificationAdmin): who may use it, and the queries / actions.
builder.Services.AddScoped<SpicAPI.Notifications.NotificationAdminAccess>();
builder.Services.AddScoped<SpicAPI.Notifications.NotificationAdminService>();
builder.Services.PostConfigure<SPIC.WhatsApp.Models.WhatsAppOptions>(o =>
    o.EnvironmentName = builder.Environment.EnvironmentName);
// SDWA Guest House WhatsApp notifications (booking confirmation + Admin cancellation alerts) over the
// registered Meta templates; "GuestHouseWhatsApp" section (template languages).
builder.Services.Configure<SpicAPI.Services.GuestHouseWhatsAppOptions>(
    builder.Configuration.GetSection(SpicAPI.Services.GuestHouseWhatsAppOptions.SectionName));
builder.Services.AddScoped<SpicAPI.Services.IGuestHouseWhatsAppNotifier, SpicAPI.Services.GuestHouseWhatsAppNotifier>();
if (builder.Configuration.GetValue<bool>("GuestHouseWhatsApp:CheckOutReminderSweepEnabled"))
{
    builder.Services.AddHostedService<SpicAPI.Services.GuestHouseCheckOutReminderSweepService>();
}
// SDWA Welfare Scheme WhatsApp notifications (submitted / pending approver / final approval) over the registered
// Meta templates; "WelfareWhatsApp" section (template languages). Separate from the Guest House notifier.
builder.Services.Configure<SpicAPI.Services.WelfareWhatsAppOptions>(
    builder.Configuration.GetSection(SpicAPI.Services.WelfareWhatsAppOptions.SectionName));
builder.Services.AddScoped<SpicAPI.Services.IWelfareWhatsAppNotifier, SpicAPI.Services.WelfareWhatsAppNotifier>();
// Farmer portal Task 3 (docs/farmer-portal.md): Open-Meteo forecast (8 s timeout, cached 1 h per
// 0.1-degree point), area trends cache (1 h per district) and the Community "near me" author lookup.
builder.Services.AddMemoryCache();
// No HTTP loggers on this client: with FarmerPortal:WeatherApiKey the request URL carries the key.
builder.Services.AddHttpClient(FarmerWeatherService.HttpClientName, c => c.Timeout = FarmerWeatherService.Timeout)
    .RemoveAllLoggers();
builder.Services.AddSingleton<IFarmerWeatherService, FarmerWeatherService>();
// Farmer portal "Delete my account" (DELETE api/Farmer/profile, final fix wave).
builder.Services.AddScoped<FarmerAccountDeletion>();
builder.Services.AddScoped<CommunityNearResolver>();
builder.Services.AddScoped<FarmerAssistantContextLoader>();
builder.Services.AddScoped<IFarmerAiBudget, FarmerAiBudget>();
// Farmer portal Task 6: the leaf-photo check (Claude vision through the shared AnthropicMessagesClient).
builder.Services.AddScoped<LeafVisionService>();
builder.Services.AddScoped<IExcelBulkUploadService, ExcelBulkUploadService>();
builder.Services.AddScoped<IIfmsAccountStore, IfmsAccountStore>();
builder.Services.AddScoped<IIfmsRelayDeviceStore, IfmsRelayDeviceStore>();
builder.Services.AddScoped<IIfmsAlertSettingsStore, IfmsAlertSettingsStore>();
builder.Services.AddScoped(typeof(IGenericRepository<>), typeof(GenericRepository<>));
builder.Services.AddScoped<IStockReportService, StockReportService>();
// State-wise Global Stock Reconciliation: one calculation pipeline behind the
// screen, the Excel export and the emailed workbook.
builder.Services.AddScoped<IStockReconciliationService, StockReconciliationService>();
builder.Services.AddScoped<IPendingAckService, PendingAckService>();
builder.Services.AddScoped<IDealerInsightService, DealerInsightService>();
builder.Services.AddScoped<IAgeingReportService, AgeingReportService>();
// SAS Lab portal (docs/sas-lab-portal-plan.md): each workstream registers inside its own extension.
builder.Services.AddSasLab();
builder.Services.AddSasLabReports();
// Metrics & error telemetry (docs/metrics-telemetry-plan.md): channel, writer, rollup, the API
// logger provider (errors logged at Telemetry:MinimumLogLevel become AppErrorLogs rows) and the
// Metrics read services. The middlewares are added by app.UseSpicTelemetry() below.
builder.Services.AddSpicTelemetry(builder.Configuration);

// Application Insights (engineers' deep view: dependencies, live metrics, traces). Only when a
// connection string is configured - the bicep template sets APPLICATIONINSIGHTS_CONNECTION_STRING
// in Azure; locally and on the VPS it stays off (the SDK would otherwise fail / send nothing).
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]) ||
    !string.IsNullOrWhiteSpace(builder.Configuration["ApplicationInsights:ConnectionString"]))
{
    builder.Services.AddApplicationInsightsTelemetry();
    // Push provider calls carry device tokens in their URLs: never record them as dependencies.
    SpicAPI.Notifications.PushTelemetryFilter.ExcludePushFromHttpClientTelemetry(builder.Services);
}
builder.Services.AddScoped<IAckCycleService, AckCycleService>();
builder.Services.AddScoped<ILiquidationCycleService, LiquidationCycleService>();
builder.Services.AddScoped<IProductStockAvailabilityService, ProductStockAvailabilityService>();
builder.Services.AddScoped<IStockDetailsService, StockDetailsService>();

// Digital Library assistant (SPIC AI). The keyword provider needs no network and
// always works; the Anthropic provider is used only when Assistant:AnthropicApiKey
// is configured (in Azure: the Assistant__AnthropicApiKey env var from Key Vault)
// and itself falls back to the keyword provider on any error.
builder.Services.Configure<AssistantOptions>(
    builder.Configuration.GetSection(AssistantOptions.SectionName));
builder.Services.AddScoped<LibraryRetriever>();
// The Messages API call itself (shared by the library assistant, SPIC AI for farmers and the leaf check).
builder.Services.AddScoped<AnthropicMessagesClient>();
builder.Services.AddScoped<KeywordAssistantProvider>();
builder.Services.AddScoped<AnthropicAssistantProvider>();
builder.Services.AddScoped<IAssistantProvider>(sp =>
{
    var options = sp.GetRequiredService<IOptions<AssistantOptions>>().Value;
    return options.HasAnthropicKey
        ? sp.GetRequiredService<AnthropicAssistantProvider>()
        : sp.GetRequiredService<KeywordAssistantProvider>();
});
// Help Desk voice (docs/superpowers/specs/2026-11-16-help-desk-design.md §6.6). Guides are embedded
// in SPIC.Core; clips are generated once by Azure AI Speech (Help__SpeechKey / Help__SpeechRegion,
// from Key Vault in Azure) and saved under Uploads/Help/audio, which is Azure Files in production.
// With no key the Listen button is hidden.
builder.Services.Configure<HelpSpeechOptions>(builder.Configuration.GetSection(HelpSpeechOptions.SectionName));
// App update check (docs/app-updates.md): GET api/AppUpdate answers the installed apps from the
// AppUpdates section (AppUpdates__Android__LatestVersion etc. in Azure). Empty = nothing announced.
builder.Services.Configure<SpicAPI.Services.AppUpdateOptions>(
    builder.Configuration.GetSection(SpicAPI.Services.AppUpdateOptions.SectionName));
builder.Services.AddSingleton(SPIC.Core.Help.HelpLibrary.FromEmbedded());
builder.Services.AddSingleton<ISpeechSynthesizer, AzureSpeechSynthesizer>();
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IOptions<HelpSpeechOptions>>().Value;
    var root = string.IsNullOrWhiteSpace(options.AudioCacheRoot)
        ? Path.Combine(builder.Environment.ContentRootPath, "Uploads", "Help", "audio")
        : options.AudioCacheRoot;
    return new HelpAudioCache(root, sp.GetRequiredService<ISpeechSynthesizer>());
});
// Contact Us enquiry email. Options bind to the SAME "Alerts:Email" section that
// SPIC.Ifms.Automation uses, so both apps share one SMTP configuration/pattern.
builder.Services.Configure<ContactUsMailOptions>(
    builder.Configuration.GetSection(ContactUsMailOptions.SectionName));
builder.Services.AddScoped<IContactUsMailService, ContactUsMailService>();

// Daily cleanup of JMDO location history beyond JmdoTracking:RetentionDays (appsettings.json).
builder.Services.AddHostedService<SpicAPI.Services.TrackingRetentionCleanupService>();

// SDWA Guest House online payment. KeySecret comes from the Razorpay__KeySecret
// environment variable in Azure (never from appsettings.json) - see RazorpayOptions.
builder.Services.Configure<RazorpayOptions>(
    builder.Configuration.GetSection(RazorpayOptions.SectionName));
builder.Services.AddScoped<IRazorpayService, RazorpayService>();


builder.Services.AddSingleton<IPlantOnnxService, PlantOnnxService>();

builder.Services.AddSingleton<LocalAgricultureOnnxService>();

builder.Services.AddSingleton<ImageNetAutoIdentifyService>();

builder.Services.AddScoped<DetailedAgricultureAnalysisService>();

builder.Services.AddSingleton<OfflineOnnxBoxDetector>();

builder.Services.AddHttpClient<
    IPlantImageAnalysisService,
    LocalPlantVisionService>();

builder.Services.AddHttpClient<
    IAgriculturalVisionService,
    AgriculturalVisionService>();

builder.Services.AddHttpClient<AgriculturalVisionAnalysisService>(
    client =>
    {
        client.Timeout = TimeSpan.FromSeconds(90);
    });
builder.Services.AddSingleton<SpicAPI.Services.PlantDiseaseStandaloneService>();
builder.Services.AddSingleton<SpicAPI.Services.DownloadedAgricultureOnnxService>();

builder.Services.AddSingleton<HarvestedGrainOnnxService>();
builder.Services.AddSingleton<ConfiguredDiseaseOnnxService>();
builder.Services.AddSingleton<AgricultureVisionAnalysisService>();
builder.Services.AddSingleton<FreeCropOnnxService>();
// How long a PendingPayment Guest House booking still holds its room slot before the
// hold lapses and the room becomes bookable by someone else again - see
// GuestHouseBookingOptions.
builder.Services.Configure<GuestHouseBookingOptions>(
    builder.Configuration.GetSection(GuestHouseBookingOptions.SectionName));

// Shares the IFMS portal-password encryption keys with the automation service.
// The application name is part of the key derivation, so it must match the
// automation exactly or neither can read what the other wrote.
// The IFMS credential protector has its OWN key ring (spiconeifms). The API's
// Data Protection stays on its default key ring, as production ran before.
builder.Services.AddSingleton<IIfmsDataProtection>(_ =>
    new IfmsDataProtection(
        builder.Configuration.GetConnectionString("IfmsConnection")
        ?? builder.Configuration.GetConnectionString("DefaultConnection")
        ?? string.Empty));

// Fail fast at startup when required JWT settings are missing.
var jwtKey = builder.Configuration["Jwt:Key"]
    ?? throw new InvalidOperationException("Jwt:Key is not configured.");

var jwtIssuer = builder.Configuration["Jwt:Issuer"]
    ?? throw new InvalidOperationException("Jwt:Issuer is not configured.");

var jwtAudience = builder.Configuration["Jwt:Audience"]
    ?? throw new InvalidOperationException("Jwt:Audience is not configured.");

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
// Outside notification door: not a default scheme, so only endpoints that name it (NotificationsController send/status) ever run it.
.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, SpicAPI.Notifications.NotifyKeyAuthenticationHandler>(SpicAPI.Notifications.NotifyKeys.Scheme, null)
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;

    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtIssuer,
        ValidAudience = jwtAudience,
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(jwtKey)),
        RoleClaimType = ClaimTypes.Role,
        NameClaimType = ClaimTypes.Name,

        // Expired JWTs are rejected immediately, with no default grace period.
        ClockSkew = TimeSpan.Zero
    };

    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;

            if (!string.IsNullOrEmpty(accessToken) &&
                (path.StartsWithSegments("/api/DealerFile/view") ||
                 path.StartsWithSegments("/api/LogisticsFile/view") ||
                 path.StartsWithSegments("/api/LogisticsFile/download") ||
                 path.StartsWithSegments("/api/SDWAWelfareApplication/document") ||
                 path.StartsWithSegments("/api/WelfareSchemeApproval/document") ||
                 path.StartsWithSegments("/api/GuestHouseBooking/image") ||
                 path.StartsWithSegments("/api/Library/file") ||
                 path.StartsWithSegments("/api/Community/file") ||
                 path.StartsWithSegments("/api/Sas/file") ||
                 path.StartsWithSegments("/api/Publicity/file") ||
                 // Compliance certificate files opened in a new tab / <img>: api/Compliance/certificates/files/{id}
                 path.StartsWithSegments("/api/Compliance/certificates/files") ||
                 // Help Desk voice clips played by an <audio> tag.
                 path.StartsWithSegments("/api/Help/audio") ||
                 // SAS lab reports: api/Lab/reports/{id}/pdf|xlsx and api/Lab/batches/{id}/report/download
                 (path.StartsWithSegments("/api/Lab") && path.Value is string labPath &&
                  (labPath.EndsWith("/pdf", StringComparison.OrdinalIgnoreCase) ||
                   labPath.EndsWith("/xlsx", StringComparison.OrdinalIgnoreCase) ||
                   labPath.EndsWith("/report/download", StringComparison.OrdinalIgnoreCase))) ||
                 // SAS payment proof: api/Sas/payments/{id}/proof
                 (path.StartsWithSegments("/api/Sas/payments") &&
                  path.Value!.EndsWith("/proof", StringComparison.OrdinalIgnoreCase))))
            {
                context.Token = accessToken;
            }

            return Task.CompletedTask;
        }
    };
});
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CSR1HistoricalImport", policy => policy
        .RequireAuthenticatedUser()
        .RequireRole("SMD", "SMDO", "RMD", "RMDO"));
});
builder.Services.AddAuthorization();

builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "SPIC API",
        Version = "v1"
    });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT token"
    });

    c.AddSecurityRequirement(document =>
    {
        return new OpenApiSecurityRequirement
        {
            [
                new OpenApiSecuritySchemeReference("Bearer", document)
            ] = new List<string>()
        };
    });
});

// Kept unchanged to avoid altering the current production flow.
// For production hardening, replace AllowAll with explicit trusted origins.
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials()
              // Lab report downloads: the web client reads the file name and whether the PDF
              // fell back to English (LabReportsController).
              .WithExposedHeaders("X-Report-Language-Fallback", "Content-Disposition");
    });
});

var app = builder.Build();

// Farmer portal (final fix wave, review M7 / #49): warn once when the private leaf photo root is not a usable
// volume in Production, and refuse a FarmerPortal:LeafPhotoRoot inside Uploads / wwwroot.
SpicAPI.Controllers.FarmerLeafCheckController.CheckPhotoRootAtStartup(
    app.Environment, app.Configuration, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("FarmerPortal.LeafPhotoRoot"));

// Telemetry FIRST: the exception middleware (outermost; unhandled exception -> error row + JSON 500)
// and the request middleware (one row per request, written after the pipeline ran so the JWT claims
// and the matched route template are known, and 401 / 403 short-circuits are counted as well).
// /health, /swagger and / are excluded (Telemetry:ExcludePaths).
app.UseSpicTelemetry(ctx => (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);

// Kept unchanged from the existing application behavior.
app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();

// Serves everything under wwwroot (e.g. uploads/subdealers/..., uploads/jmdo-closeouts/...)
// as plain anonymous static files - this was never actually registered, so every
// controller that stores a file under wwwroot and links to it directly (SubDealerFileController,
// JmdoTaskAllocationController's closeout uploads) was 404'ing regardless of whether the
// file existed on disk.
app.UseStaticFiles();

app.UseCors("AllowAll");
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => "SPIC API is running");
app.MapHealthChecks("/health");
app.MapControllers();

app.Run();
