using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using SPIC.Core.Entities;
using SPIC.Core.IssueTracker;
using SpicAPI.Controllers;

namespace SPIC.RegressionHarness;

/// <summary>Issue Tracker (docs/issue-tracker.md): who may do what, the captcha and the upload checks.</summary>
internal static class IssueTrackerTests
{
    private const string Key = "harness-signing-key-for-issue-captcha";

    public static void Run()
    {
        Console.WriteLine("Issue tracker (access, captcha, fields, images)");

        Check.That("issue: Admin and SuperAdmin may raise without a designation",
            IssueRules.CanRaise(AppRole.Admin, null) && IssueRules.CanRaise(AppRole.SuperAdmin, null));
        Check.That("issue: another role needs the IssueTracker page",
            !IssueRules.CanRaise(AppRole.MDO, "Dashboard") && IssueRules.CanRaise(AppRole.MDO, "Dashboard,IssueTracker"));
        Check.That("issue: a farmer and a token without a role are refused",
            !IssueRules.CanRaise(AppRole.Farmer, "IssueTracker") && !IssueRules.CanRaise(null, "IssueTracker"));
        Check.That("issue: only SuperAdmin manages",
            Enum.GetValues<AppRole>().Where(r => IssueRules.CanManage(r)).SequenceEqual(new[] { AppRole.SuperAdmin }));

        var now = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        var token = IssueCaptcha.CreateToken("04217", now, Key);
        Check.That("captcha: our token reads back", IssueCaptcha.TryRead(token, now, Key, out var nonce, out _) && nonce.Length == 32);
        Check.That("captcha: the right answer matches", IssueCaptcha.AnswerMatches(token, " 04217 ", Key));
        Check.That("captcha: a wrong or empty answer does not",
            !IssueCaptcha.AnswerMatches(token, "04218", Key) && !IssueCaptcha.AnswerMatches(token, null, Key));
        Check.That("captcha: expired, altered, foreign-key and junk tokens are refused",
            !IssueCaptcha.TryRead(token, now + IssueCaptcha.Lifetime, Key, out _, out _)
            && !IssueCaptcha.TryRead("0" + token[1..] == token ? "1" + token[1..] : "0" + token[1..], now, Key, out _, out _)
            && !IssueCaptcha.TryRead(token, now, Key + "x", out _, out _)
            && !IssueCaptcha.TryRead("a.b.c.d", now, Key, out _, out _));
        var png = IssueCaptcha.Png(IssueCaptcha.NewAnswer());
        Check.That("captcha: the picture is a PNG", IssueRules.ImageType(png)?.ContentType == "image/png" && png.Length > 500);

        Check.That("issue: module and description are required and bounded",
            IssueRules.FieldsError("", "x") is not null && IssueRules.FieldsError("Sales", " ") is not null
            && IssueRules.FieldsError("Sales", new string('a', 2001)) is not null
            && IssueRules.FieldsError("Sales", new string('a', 2000)) is null);
        Check.That("issue: an image is recognised by its bytes, not its name",
            IssueRules.ImageType(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })?.Extension == ".jpg"
            && IssueRules.ImageType("RIFF0000WEBPVP8 "u8)?.Extension == ".webp"
            && IssueRules.ImageType("<html><script>"u8) is null
            && IssueRules.ImageType("%PDF-1.7"u8) is null);
        Check.That("issue: reference number", IssueRules.ReferenceNo(104) == "ISS-000104");

        Check.That("issue: the signed-in API needs a sign-in and the public API is anonymous",
            typeof(IssueTrackerController).GetCustomAttribute<AuthorizeAttribute>() is not null
            && typeof(IssueTrackerController).GetCustomAttribute<AllowAnonymousAttribute>() is null
            && typeof(IssueTrackerPublicController).GetCustomAttribute<AllowAnonymousAttribute>() is not null);
        Check.That("issue: neither API is opened to farmers",
            typeof(IssueTrackerController).GetCustomAttribute<FarmerAccessAttribute>() is null
            && typeof(IssueTrackerPublicController).GetCustomAttribute<FarmerAccessAttribute>() is null);
        Check.That("issue: the page permission is not open to all",
            !PageAuthorization.OpenAccessPages.Contains(nameof(PagePermission.IssueTracker)));
    }
}
