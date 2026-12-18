using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SpicAPI.Services.Compliance;

namespace SpicAPI.Controllers.Compliance
{
    /// <summary>
    /// Compliance notifications (the caller's own only), dashboard (one view per role) and reports. Thin: the query
    /// code is in ComplianceInsightsService, and every certificate query starts from VisibleCertificates.
    /// 403 = no access (or a view the caller is not entitled to), 404 = not the caller's notification, 400 = bad filter.
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/Compliance")]
    public class ComplianceInsightsController : ControllerBase
    {
        private readonly ComplianceAccess _access;
        private readonly ComplianceCertificateService _svc;
        private readonly ComplianceInsightsService _insights;

        public ComplianceInsightsController(ComplianceAccess access, ComplianceCertificateService svc, ComplianceInsightsService insights)
        {
            _access = access;
            _svc = svc;
            _insights = insights;
        }

        private string Me => ComplianceAccess.UserIdOf(User);

        // ---------------------------------------------------------------- notifications

        [HttpGet("notifications")]
        public async Task<IActionResult> Notifications([FromQuery] bool unreadOnly = false, [FromQuery] int? page = 1, [FromQuery] int? pageSize = 10)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            return Ok(await _insights.NotificationsAsync(Me, unreadOnly, page, pageSize));
        }

        [HttpGet("notifications/unread-count")]
        public async Task<IActionResult> UnreadCount()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            return Ok(new CmpUnreadCountDto { Count = await _insights.UnreadCountAsync(Me) });
        }

        [HttpPost("notifications/{id:int}/read")]
        public async Task<IActionResult> MarkRead(int id)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var n = await _insights.MarkReadAsync(Me, id);
            return n is null ? NotFound(new { message = "Notification not found." }) : Ok(n);
        }

        [HttpPost("notifications/read-all")]
        public async Task<IActionResult> MarkAllRead()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            return Ok(new CmpMarkedReadDto { Updated = await _insights.MarkAllReadAsync(Me) });
        }

        // ---------------------------------------------------------------- dashboard

        [HttpGet("dashboard")]
        public async Task<IActionResult> Dashboard([FromQuery] string? view, [FromQuery] int? stateId, [FromQuery] int? typeId,
            [FromQuery] ComplianceValidity? validity)
        {
            if (!await _access.HasPageAsync(User, PagePermission.ComplianceDashboard, "View")) return Forbid();
            var caller = await _access.CallerAsync(User);
            var rights = await _svc.RightsAsync(User);
            var available = ComplianceInsightsService.AvailableViews(caller, rights);
            if (available.Count == 0) return Forbid();

            var chosen = string.IsNullOrWhiteSpace(view) ? available[0] : view.Trim().ToLowerInvariant();
            if (!available.Contains(chosen))
                return Forbid();
            return Ok(await _insights.DashboardAsync(chosen, caller, rights, stateId, typeId, User, validity));
        }

        // ---------------------------------------------------------------- reports

        private async Task<(IActionResult? Error, ComplianceCaller? Caller, CmpRights? Rights)> ReportGuardAsync(CmpReportFilter f)
        {
            if (!await _access.HasPageAsync(User, PagePermission.ComplianceReports, "View")) return (Forbid(), null, null);
            var error = ComplianceInsightsService.ValidateFilter(f);
            if (error is not null) return (BadRequest(new { message = error }), null, null);
            return (null, await _access.CallerAsync(User), await _svc.RightsAsync(User));
        }

        /// <summary>Submitted certificates. versions=latest (default) hides replaced approved versions; versions=all keeps them.</summary>
        [HttpGet("reports/register")]
        public async Task<IActionResult> Register([FromQuery] CmpReportFilter f, [FromQuery] string? versions)
        {
            var (error, caller, rights) = await ReportGuardAsync(f);
            if (error is not null) return error;
            var v = (versions ?? "latest").Trim().ToLowerInvariant();
            if (v is not ("latest" or "all")) return BadRequest(new { message = "versions must be latest or all." });
            return Ok(await _insights.RegisterAsync(caller!, rights!, f, v == "all", User));
        }

        /// <summary>window = 30, 60, 90 or expired (default 30): current approved certificates, soonest expiry first.</summary>
        [HttpGet("reports/expiry")]
        public async Task<IActionResult> Expiry([FromQuery] CmpReportFilter f, [FromQuery] string? window)
        {
            var (error, caller, rights) = await ReportGuardAsync(f);
            if (error is not null) return error;
            var w = (window ?? "30").Trim().ToLowerInvariant();
            if (w is not ("30" or "60" or "90" or "expired")) return BadRequest(new { message = "window must be 30, 60, 90 or expired." });
            return Ok(await _insights.ExpiryAsync(caller!, rights!, f, w, User));
        }

        [HttpGet("reports/turnaround")]
        public async Task<IActionResult> Turnaround([FromQuery] CmpReportFilter f)
        {
            var (error, caller, rights) = await ReportGuardAsync(f);
            if (error is not null) return error;
            return Ok(await _insights.TurnaroundAsync(caller!, rights!, f, User));
        }

        [HttpGet("reports/renewals")]
        public async Task<IActionResult> Renewals([FromQuery] CmpReportFilter f)
        {
            var (error, caller, rights) = await ReportGuardAsync(f);
            if (error is not null) return error;
            return Ok(await _insights.RenewalsAsync(caller!, rights!, f, User));
        }
    }
}
