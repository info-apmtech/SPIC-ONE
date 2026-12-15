using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.Notifications;
using SpicAPI.Notifications;

namespace SpicAPI.Controllers
{
	/// <summary>
	/// The administrator's window on the notification service: messages (list, counts, detail, resend / mark sent / cancel), outside API
	/// clients, push devices and channel health. Staff JWT only: an outside API key is never accepted here, and every action first
	/// asks <see cref="NotificationAdminAccess"/> (Admin / SuperAdmin, or an active designation holding the NotificationAdmin page).
	/// </summary>
	[ApiController]
	[Route("api/NotificationAdmin")]
	[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
	public class NotificationAdminController : ControllerBase
	{
		private readonly NotificationAdminAccess _access;
		private readonly NotificationAdminService _service;

		public NotificationAdminController(NotificationAdminAccess access, NotificationAdminService service)
		{
			_access = access;
			_service = service;
		}

		// ---- messages ---------------------------------------------------------------------------

		[HttpGet("messages")]
		public async Task<IActionResult> Messages([FromQuery] NotificationAdminQuery query, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Ok(await _service.ListAsync(query ?? new NotificationAdminQuery(), ct));
		}

		[HttpGet("messages/counts")]
		public async Task<IActionResult> MessageCounts([FromQuery] NotificationAdminQuery query, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Ok(await _service.CountsAsync(query ?? new NotificationAdminQuery(), ct));
		}

		[HttpGet("messages/modules")]
		public async Task<IActionResult> MessageModules(CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Ok(await _service.ModulesAsync(ct));
		}

		[HttpGet("messages/{id:guid}")]
		public async Task<IActionResult> MessageDetail(Guid id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			var detail = await _service.DetailAsync(id, ct);
			return detail is null ? NotFound(new { success = false, message = "Message not found." }) : Ok(detail);
		}

		/// <summary>An Unknown row is a "resend anyway" (needs ConfirmDuplicate); any other status is a plain resend. The action re-checks the status under the row lock.</summary>
		[HttpPost("messages/{id:guid}/resend")]
		public async Task<IActionResult> Resend(Guid id, [FromBody] NotificationAdminActionRequest? body, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			var status = await _service.StatusOfAsync(id, ct);
			if (status is null) return NotFound(new { success = false, message = "Message not found." });
			var action = status == NotificationStatus.Unknown ? NotificationAdminMessageAction.ResendUnknown : NotificationAdminMessageAction.Resend;
			return Map(await _service.ApplyAsync(id, action, body?.ConfirmDuplicate ?? false, _access.UserId, _access.UserName, ct));
		}

		[HttpPost("messages/{id:guid}/mark-sent")]
		public async Task<IActionResult> MarkSent(Guid id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Map(await _service.ApplyAsync(id, NotificationAdminMessageAction.MarkSent, false, _access.UserId, _access.UserName, ct));
		}

		[HttpPost("messages/{id:guid}/cancel")]
		public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Map(await _service.ApplyAsync(id, NotificationAdminMessageAction.Cancel, false, _access.UserId, _access.UserName, ct));
		}

		// ---- clients ----------------------------------------------------------------------------

		[HttpGet("clients")]
		public async Task<IActionResult> Clients(CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Ok(await _service.ListClientsAsync(ct));
		}

		[HttpPost("clients")]
		public async Task<IActionResult> CreateClient([FromBody] NotificationAdminClientEditDto edit, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			var result = await _service.CreateClientAsync(edit, _access.UserId, _access.UserName, ct);
			return MapKey(result);
		}

		[HttpPut("clients/{id:int}")]
		public async Task<IActionResult> UpdateClient(int id, [FromBody] NotificationAdminClientEditDto edit, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return MapValue(await _service.UpdateClientAsync(id, edit, _access.UserId, _access.UserName, ct));
		}

		[HttpPost("clients/{id:int}/enable")]
		public async Task<IActionResult> EnableClient(int id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return MapValue(await _service.SetClientActiveAsync(id, true, _access.UserId, _access.UserName, ct));
		}

		[HttpPost("clients/{id:int}/disable")]
		public async Task<IActionResult> DisableClient(int id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return MapValue(await _service.SetClientActiveAsync(id, false, _access.UserId, _access.UserName, ct));
		}

		[HttpPost("clients/{id:int}/rotate-key")]
		public async Task<IActionResult> RotateClientKey(int id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return MapKey(await _service.RotateClientKeyAsync(id, _access.UserId, _access.UserName, ct));
		}

		[HttpDelete("clients/{id:int}")]
		public async Task<IActionResult> DeleteClient(int id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return MapValue(await _service.DeleteClientAsync(id, _access.UserId, _access.UserName, ct));
		}

		// ---- devices ----------------------------------------------------------------------------

		[HttpGet("devices")]
		public async Task<IActionResult> Devices([FromQuery] NotificationAdminDeviceQuery query, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Ok(await _service.ListDevicesAsync(query ?? new NotificationAdminDeviceQuery(), ct));
		}

		[HttpPost("devices/{id:int}/deactivate")]
		public async Task<IActionResult> DeactivateDevice(int id, CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return MapValue(await _service.DeactivateDeviceAsync(id, _access.UserId, _access.UserName, ct));
		}

		// ---- health -----------------------------------------------------------------------------

		[HttpGet("health")]
		public async Task<IActionResult> Health(CancellationToken ct)
		{
			if (await RefuseAsync(ct) is { } refused) return refused;
			return Ok(await _service.HealthAsync());
		}

		// ---- helpers ----------------------------------------------------------------------------

		/// <summary>403 with the standard text unless the caller may use the screen.</summary>
		private async Task<IActionResult?> RefuseAsync(CancellationToken ct)
		{
			await _access.LoadAsync(User, ct);
			return _access.CanUse ? null : StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "You are not authorized to manage notifications." });
		}

		private IActionResult Map(NotificationAdminActionResult result) => result.Outcome switch
		{
			NotificationAdminOutcome.Ok => Ok(result),
			NotificationAdminOutcome.NotFound => NotFound(result),
			NotificationAdminOutcome.Conflict => Conflict(result),
			_ => BadRequest(result),
		};

		private IActionResult MapValue<T>(NotificationAdminResult<T> result) => result.Outcome switch
		{
			NotificationAdminOutcome.Ok => Ok(result.Value),
			NotificationAdminOutcome.NotFound => NotFound(new { success = false, message = result.Message }),
			NotificationAdminOutcome.Conflict => Conflict(new { success = false, message = result.Message }),
			_ => BadRequest(new { success = false, message = result.Message }),
		};

		/// <summary>A response that may carry a plain key must never be cached.</summary>
		private IActionResult MapKey(NotificationAdminResult<NotificationAdminClientKeyDto> result)
		{
			Response.Headers.CacheControl = "no-store";
			Response.Headers.Pragma = "no-cache";
			return MapValue(result);
		}
	}
}
