using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SPIC.Core.AppUpdates;
using SpicAPI.Services;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// App update check (docs/app-updates.md). Anonymous on purpose: the login screen must be able
    /// to block an app that is too old. It reads only configuration (AppUpdates:*), never the
    /// database, so it is cheap and cannot leak data.
    /// </summary>
    [AllowAnonymous]
    [ApiController]
    [Route("api/[controller]")]
    public class AppUpdateController : ControllerBase
    {
        private readonly IOptionsMonitor<AppUpdateOptions> _options;

        public AppUpdateController(IOptionsMonitor<AppUpdateOptions> options) => _options = options;

        /// <summary>
        /// GET api/AppUpdate?platform=android&amp;version=1.6.0. Platform and version fall back to the
        /// X-Spic-Client / X-Spic-Version headers every app already sends.
        /// </summary>
        [HttpGet]
        [ResponseCache(NoStore = true)]
        public ActionResult<AppUpdateInfo> Get([FromQuery] string? platform, [FromQuery] string? version)
        {
            platform ??= Request.Headers["X-Spic-Client"].FirstOrDefault();
            version ??= Request.Headers["X-Spic-Version"].FirstOrDefault();

            var entry = _options.CurrentValue.For(platform);
            if (entry is null)
                return Ok(new AppUpdateInfo(AppUpdateStatus.UpToDate, null, null, null, null));

            var status = AppVersionRules.Evaluate(version, entry.LatestVersion, entry.MinimumVersion);
            return Ok(new AppUpdateInfo(
                status,
                Clean(entry.LatestVersion),
                Clean(entry.MinimumVersion),
                Clean(entry.UpdateUrl),
                status == AppUpdateStatus.UpToDate ? null : Clean(entry.Notes)));
        }

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
