using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using System.Security.Claims;

namespace SpicAPI.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class UnavailabilityReasonController : ControllerBase
    {
        private readonly AppDbContext _db;

        public UnavailabilityReasonController(AppDbContext db)
        {
            _db = db;
        }

        private string CurrentUserId =>
            User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User?.FindFirst("sub")?.Value
            ?? User?.FindFirst("id")?.Value
            ?? User?.Identity?.Name
            ?? "System";

        private async Task<bool> HasMasterPermissionAsync(string action)
        {
            if (User.IsInRole("Admin") || User.IsInRole("SuperAdmin")) return true;

            var user = await _db.Users.AsNoTracking()
                .Where(u => u.Id == CurrentUserId)
                .Select(u => new { u.DesignationId })
                .FirstOrDefaultAsync();
            if (user?.DesignationId is not int designationId) return false;

            var designation = await _db.Designations.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == designationId && d.IsActive);
            if (designation is null) return false;

            if (action == "View")
                return RoleAccessPermissions.HasPage(designation.RoleAccess, PagePermission.UnavailabilityReasonMaster);

            var key = RoleAccessPermissions.KeyFor(PagePermission.UnavailabilityReasonMaster);
            var tokens = RoleAccessPermissions.ParseTokens(designation.RoleAccess);
            return tokens.Any(t =>
                string.Equals(t, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, $"{key}.{action}", StringComparison.OrdinalIgnoreCase));
        }

        [HttpGet("all")]
        public async Task<IActionResult> GetAll()
        {
            if (!await HasMasterPermissionAsync("View")) return Forbid();

            var data = await _db.UnavailabilityReasons
                .AsNoTracking()
                .OrderBy(x => x.ReasonName)
                .ToListAsync();

            return Ok(data);
        }

        [HttpGet("active")]
        public async Task<IActionResult> GetActive()
        {
            var data = await _db.UnavailabilityReasons
                .AsNoTracking()
                .Where(x => x.IsActive)
                .OrderBy(x => x.ReasonName)
                .ToListAsync();

            return Ok(data);
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            if (!await HasMasterPermissionAsync("View")) return Forbid();

            var data = await _db.UnavailabilityReasons
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id);

            if (data == null)
                return NotFound(new { message = "Unavailability reason not found." });

            return Ok(data);
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] UnavailabilityReason request)
        {
            if (!await HasMasterPermissionAsync("Entry")) return Forbid();

            var reasonName = request?.ReasonName?.Trim();
            if (string.IsNullOrWhiteSpace(reasonName))
                return BadRequest(new { message = "Reason Name is required." });

            var exists = await _db.UnavailabilityReasons
                .AsNoTracking()
                .AnyAsync(x => x.ReasonName.ToLower() == reasonName.ToLower());

            if (exists)
                return BadRequest(new { message = $"Reason '{reasonName}' already exists." });

            var entity = new UnavailabilityReason
            {
                ReasonName = reasonName,
                IsActive = request!.IsActive,
                CreatedBy = CurrentUserId,
                CreatedAt = DateTime.UtcNow
            };

            _db.UnavailabilityReasons.Add(entity);
            await _db.SaveChangesAsync();

            return Ok(entity);
        }

        [HttpPut("{id:int}")]
        public async Task<IActionResult> Update(int id, [FromBody] UnavailabilityReason request)
        {
            if (!await HasMasterPermissionAsync("Update")) return Forbid();

            var entity = await _db.UnavailabilityReasons.FirstOrDefaultAsync(x => x.Id == id);
            if (entity == null)
                return NotFound(new { message = "Unavailability reason not found." });

            var reasonName = request?.ReasonName?.Trim();
            if (string.IsNullOrWhiteSpace(reasonName))
                return BadRequest(new { message = "Reason Name is required." });

            var duplicate = await _db.UnavailabilityReasons
                .AsNoTracking()
                .AnyAsync(x => x.Id != id && x.ReasonName.ToLower() == reasonName.ToLower());

            if (duplicate)
                return BadRequest(new { message = $"Reason '{reasonName}' already exists." });

            entity.ReasonName = reasonName;
            entity.IsActive = request!.IsActive;
            entity.UpdatedBy = CurrentUserId;
            entity.UpdatedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            return Ok(entity);
        }

        [HttpPatch("{id:int}/status")]
        public async Task<IActionResult> ToggleStatus(int id)
        {
            if (!await HasMasterPermissionAsync("Update")) return Forbid();

            var entity = await _db.UnavailabilityReasons.FirstOrDefaultAsync(x => x.Id == id);
            if (entity == null)
                return NotFound(new { message = "Unavailability reason not found." });

            entity.IsActive = !entity.IsActive;
            entity.UpdatedBy = CurrentUserId;
            entity.UpdatedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            return Ok(entity);
        }

        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            if (!await HasMasterPermissionAsync("Delete")) return Forbid();

            var entity = await _db.UnavailabilityReasons.FirstOrDefaultAsync(x => x.Id == id);
            if (entity == null)
                return NotFound(new { message = "Unavailability reason not found." });

            var isUsed = await _db.JmdoTaskAllocationUnavailableDays
                .AsNoTracking()
                .AnyAsync(u => u.UnavailabilityReasonId == id);
            if (isUsed)
                return BadRequest(new { message = "This reason is already used in weekly allocations. Deactivate it instead." });

            _db.UnavailabilityReasons.Remove(entity);
            await _db.SaveChangesAsync();
            return Ok(new { message = "Unavailability reason deleted." });
        }
    }
}
