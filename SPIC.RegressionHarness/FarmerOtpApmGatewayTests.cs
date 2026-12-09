using SPIC.Core.FarmerPortal;
using SPIC.Core.Interfaces;
using Spic.Infrastructure.Services.Sms;

namespace SPIC.RegressionHarness;

/// <summary>
/// Farmer OTP via the APM SMS gateway (sms.apmtechnologies.in), Option C: the gateway generates its
/// own code; SPIC hashes/stores/verifies it exactly like any other provider's code. Pins the parts of
/// this change that are pure logic (provider selection, the SmsSendResult contract, FarmerAuthController's
/// re-hash branch) without making a real network call to the gateway.
/// </summary>
internal static class FarmerOtpApmGatewayTests
{
    public static void Run()
    {
        Console.WriteLine("Farmer OTP: APM gateway (Option C) provider selection, contract and controller wiring");
        ProviderSelection();
        SmsSendResultContract();
        GatewayCodeValidationRule();
        ControllerWiring();
        NeverLogsTheCode();
    }

    private static void ProviderSelection()
    {
        var none = new SmsOptions();
        Check.Equal("Sms:Provider empty -> Log", SmsOptions.LogProvider, none.EffectiveProvider);

        var msg91 = new SmsOptions { Provider = "Msg91" };
        Check.Equal("Sms:Provider = Msg91 -> Msg91", SmsOptions.Msg91Provider, msg91.EffectiveProvider);

        var apm = new SmsOptions { Provider = "ApmGateway" };
        Check.Equal("Sms:Provider = ApmGateway -> ApmGateway", SmsOptions.ApmGatewayProvider, apm.EffectiveProvider);

        var caseInsensitive = new SmsOptions { Provider = "apmgateway" };
        Check.Equal("Sms:Provider is case-insensitive", SmsOptions.ApmGatewayProvider, caseInsensitive.EffectiveProvider);

        var unknown = new SmsOptions { Provider = "SomethingElse" };
        Check.Equal("Sms:Provider unknown value -> Log (fail closed, never silently picks a real sender)",
            SmsOptions.LogProvider, unknown.EffectiveProvider);
    }

    private static void SmsSendResultContract()
    {
        Check.That("SmsSendResult.Ok carries no provider code (every existing sender: Msg91, Log)",
            SmsSendResult.Ok.Success && SmsSendResult.Ok.ProviderGeneratedCode is null);

        var withCode = SmsSendResult.WithProviderCode("482913");
        Check.That("SmsSendResult.WithProviderCode is a success carrying the gateway's own code",
            withCode.Success && withCode.ProviderGeneratedCode == "482913");

        var failure = new SmsSendResult(false, "SMS could not be sent.");
        Check.That("A failed send never carries a provider code either",
            !failure.Success && failure.ProviderGeneratedCode is null);
    }

    // Exercises the exact validation ApmGatewaySmsSender.ParseCode applies to whatever the gateway
    // returns (the method itself is private/network-bound, so this pins the shared rule it defers
    // to - the same FarmerOtpRules.IsWellFormedCode every other OTP in this module is checked
    // against - rather than re-implementing or guessing at gateway response parsing here).
    private static void GatewayCodeValidationRule()
    {
        Check.That("A 6-digit numeric string is well-formed", FarmerOtpRules.IsWellFormedCode("482913"));
        Check.That("5 digits is rejected", !FarmerOtpRules.IsWellFormedCode("48291"));
        Check.That("Non-digits are rejected", !FarmerOtpRules.IsWellFormedCode("48a913"));
        Check.That("Empty is rejected", !FarmerOtpRules.IsWellFormedCode(""));
        Check.That("An error message body would never pass as a code",
            !FarmerOtpRules.IsWellFormedCode("Error: Invalid ApiKey"));
    }

    private static void ControllerWiring()
    {
        var controller = Source("SpicAPI", "Controllers", "FarmerAuthController.cs");
        Check.That("RequestOtp keeps a reference to the challenge row it just inserted",
            controller.Contains("FarmerOtpChallenge? challenge = null;") && controller.Contains("challenge = new FarmerOtpChallenge"));
        Check.That("RequestOtp re-hashes to the gateway's own code only when one was returned",
            controller.Contains("if (sent.ProviderGeneratedCode is { } providerCode)"));
        Check.That("The re-hash uses the exact same HashCode/Pepper helpers as the original row - no separate hashing path",
            controller.Contains("FarmerOtpRules.HashCode(providerCode, phone, Pepper())"));
        Check.That("The re-hash is a plain ExecuteUpdate by Id - never re-reads or exposes the code in a response",
            controller.Contains("await _db.FarmerOtpChallenges.Where(c => c.Id == challenge!.Id)")
            && controller.Contains(".ExecuteUpdateAsync(s => s.SetProperty(c => c.CodeHash,"));
        Check.That("DevCode is still gated on !DeliversRealSms, so the gateway's real code is never echoed back even in Development",
            controller.Contains("DevCode = _env.IsDevelopment() && !_sms.DeliversRealSms ? code : null"));

        var sender = Source("Spic.Infrastructure", "Services", "Sms", "ApmGatewaySmsSender.cs");
        Check.That("ApmGatewaySmsSender reports DeliversRealSms = true", sender.Contains("public bool DeliversRealSms => true;"));
        Check.That("ApmGatewaySmsSender returns the code via WithProviderCode, never via the Error field",
            sender.Contains("SmsSendResult.WithProviderCode(returnedCode)"));

        var di = Source("Spic.Infrastructure", "Services", "Sms", "SmsServiceCollectionExtensions.cs");
        Check.That("DI registers ApmGatewaySmsSender only for the ApmGateway provider",
            di.Contains("else if (provider == SmsOptions.ApmGatewayProvider)") && di.Contains("services.AddSingleton<ISmsSender, ApmGatewaySmsSender>();"));

        // Confirmed defect, fixed in this review: the ApiKey travels in the request URI's query
        // string (the gateway's contract leaves no other option), and .NET's default HttpClient
        // logging handlers log the full request URI at Information level with no redaction for
        // query parameters (unlike headers, which ARE redacted by default - why Msg91's client,
        // whose key travels in a header, needs no such override). Without this, the ApiKey - and
        // every farmer's phone number - would land in application logs on every single OTP request.
        Check.That("The ApmGateway HttpClient has HTTP logging removed (its ApiKey travels in the URL query string, not a header)",
            System.Text.RegularExpressions.Regex.IsMatch(di,
                @"AddHttpClient\(ApmGatewaySmsSender\.HttpClientName,[^;]*\)\s*\.RemoveAllLoggers\(\);", System.Text.RegularExpressions.RegexOptions.Singleline));
    }

    // Confirms (by reading the source, since the harness makes no real network call) that the one
    // field which IS the OTP for this provider - the raw gateway response body - is never passed to
    // a logger anywhere in the sender, success or failure.
    private static void NeverLogsTheCode()
    {
        var sender = Source("Spic.Infrastructure", "Services", "Sms", "ApmGatewaySmsSender.cs");
        var logLines = sender.Split('\n').Where(l => l.Contains("_logger.Log")).ToList();
        Check.That("ApmGatewaySmsSender has at least one log statement to check", logLines.Count > 0);
        Check.That("No log statement in ApmGatewaySmsSender references the raw response body ('body')",
            logLines.All(l => !System.Text.RegularExpressions.Regex.IsMatch(l, @"\bbody\b")));
        Check.That("No log statement references the ApiKey option", logLines.All(l => !l.Contains("_options.ApiKey")));
    }

    private static string Source(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpicOne.sln")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(new[] { dir?.FullName ?? throw new InvalidOperationException("SpicOne.sln not found") }.Concat(parts).ToArray()));
    }
}
