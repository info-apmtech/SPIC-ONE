using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Spic.Infrastructure.Services.Telemetry;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
	/// <summary>
	/// Usage Summary (management) and Developer Metrics pages (2026-12-13; contract and route list in
	/// SPIC.Core/DTOs/MetricsAnalyticsDtos.cs). Read-only, JWT, every list paged or capped.
	///   usage/* : role SuperAdmin / Admin / CorporateAdmin, or page key Metrics or UsageSummary.
	///   dev/*   : role SuperAdmin / Admin, or page key DeveloperMetrics.
	/// Anyone else gets 403 { Success, Message }. Queries live in MetricsAnalyticsService.
	/// </summary>
	[Authorize]
	[ApiController]
	[Route("api/Metrics")]
	public class MetricsAnalyticsController : ControllerBase
	{
		private readonly MetricsAccess _access;
		private readonly MetricsAnalyticsService _analytics;

		public MetricsAnalyticsController(MetricsAccess access, MetricsAnalyticsService analytics)
		{
			_access = access;
			_analytics = analytics;
		}

		private async Task<ObjectResult?> DenyUsageAsync(CancellationToken ct)
		{
			await _access.LoadAsync(User, ct);
			return _access.CanViewUsage
				? null
				: StatusCode(403, new { Success = false, Message = "You are not authorized to view the usage summary." });
		}

		private async Task<ObjectResult?> DenyDeveloperAsync(CancellationToken ct)
		{
			await _access.LoadAsync(User, ct);
			return _access.CanViewDeveloper
				? null
				: StatusCode(403, new { Success = false, Message = "You are not authorized to view developer metrics." });
		}

		// ------------------------------------------------------------------ usage

		[HttpGet("usage/overview")]
		public async Task<IActionResult> Overview([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] TelemetryApp? app, CancellationToken ct)
		{
			if (await DenyUsageAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.OverviewAsync(from, to, app, ct));
		}

		[HttpGet("usage/pages")]
		public async Task<IActionResult> UsagePages([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] TelemetryApp? app, CancellationToken ct)
		{
			if (await DenyUsageAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.PagesAsync(from, to, app, ct));
		}

		[HttpGet("usage/users")]
		public async Task<IActionResult> UsageUsers([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] TelemetryApp? app,
			[FromQuery] string? role, [FromQuery] string? q, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct)
		{
			if (await DenyUsageAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.UsersAsync(from, to, app, role, q, page, pageSize, ct));
		}

		[HttpGet("usage/users/{userId}")]
		public async Task<IActionResult> UsageUser(string userId, [FromQuery] DateTime? from, [FromQuery] DateTime? to,
			[FromQuery] TelemetryApp? app, CancellationToken ct)
		{
			if (await DenyUsageAsync(ct) is { } denied) return denied;
			var detail = await _analytics.UserAsync(userId, from, to, app, ct);
			return detail is null ? NotFound(new { Success = false, Message = "User not found." }) : Ok(detail);
		}

		// ------------------------------------------------------------------ developer

		/// <summary>sort = p95 (default) | total | requests | errors | errorrate | p99 | max | avg; status = 2xx | 3xx | 4xx | 5xx | errors;
		/// minRequests leaves out endpoints with fewer calls from the listed items (totals still count them).</summary>
		[HttpGet("dev/endpoints")]
		public async Task<IActionResult> DevEndpoints([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] TelemetryApp? app,
			[FromQuery] string? endpoint, [FromQuery] string? status, [FromQuery] string? user, [FromQuery] string? sort,
			[FromQuery] int? page, [FromQuery] int? pageSize, [FromQuery] int? minRequests, CancellationToken ct)
		{
			if (await DenyDeveloperAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.EndpointsAsync(from, to, app, Blank(endpoint), status, user, sort, page, pageSize, ct, minRequests));
		}

		[HttpGet("dev/slow-requests")]
		public async Task<IActionResult> DevSlowRequests([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] TelemetryApp? app,
			[FromQuery] string? endpoint, [FromQuery] string? status, [FromQuery] string? user,
			[FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct)
		{
			if (await DenyDeveloperAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.SlowRequestsAsync(from, to, app, Blank(endpoint), status, user, page, pageSize, ct));
		}

		[HttpGet("dev/errors")]
		public async Task<IActionResult> DevErrors([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] TelemetryApp? app,
			[FromQuery] string? endpoint, [FromQuery] string? status, [FromQuery] string? user, CancellationToken ct)
		{
			if (await DenyDeveloperAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.ErrorBreakdownAsync(from, to, app, Blank(endpoint), status, user, ct));
		}

		[HttpGet("dev/trend")]
		public async Task<IActionResult> DevTrend([FromQuery] string? endpoint, [FromQuery] DateTime? from, [FromQuery] DateTime? to,
			[FromQuery] TelemetryApp? app, CancellationToken ct)
		{
			if (await DenyDeveloperAsync(ct) is { } denied) return denied;
			if (Blank(endpoint) is not { } e) return BadRequest(new { Success = false, Message = "Choose an endpoint." });
			return Ok(await _analytics.TrendAsync(e, from, to, app, ct));
		}

		[HttpGet("dev/endpoint-names")]
		public async Task<IActionResult> DevEndpointNames([FromQuery] string? q, CancellationToken ct)
		{
			if (await DenyDeveloperAsync(ct) is { } denied) return denied;
			return Ok(await _analytics.EndpointNamesAsync(q, ct));
		}

		private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
	}
}
