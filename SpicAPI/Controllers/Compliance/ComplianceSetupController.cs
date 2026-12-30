using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using static SPIC.Core.Entities.EmployeeRegistration;
using SpicAPI.Services.Compliance;

namespace SpicAPI.Controllers.Compliance
{
    /// <summary>Compliance setup: document types, specialties, approval configuration, settings, lookups and "me".</summary>
    [Authorize]
    [ApiController]
    [Route("api/Compliance")]
    public class ComplianceSetupController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly ComplianceAccess _access;

        public ComplianceSetupController(AppDbContext db, ComplianceAccess access)
        {
            _db = db;
            _access = access;
        }

        private static readonly ComplianceFieldKey[] AllKeys = Enum.GetValues<ComplianceFieldKey>();

        private static readonly HashSet<ComplianceFieldKey> DefaultVisible = new()
        {
            ComplianceFieldKey.State, ComplianceFieldKey.DateOfIssue, ComplianceFieldKey.DateOfExpiry,
            ComplianceFieldKey.ReminderDays, ComplianceFieldKey.UploadDoc, ComplianceFieldKey.Remarks
        };

        private Task<bool> Has(PagePermission page, string action) => _access.HasPageAsync(User, page, action);

        private async Task<bool> HasAny(string action, params PagePermission[] pages)
        {
            foreach (var p in pages)
                if (await Has(p, action)) return true;
            return false;
        }

        // ---------------------------------------------------------------- document types

        private static List<ComplianceDocumentTypeField> DefaultFields() =>
            AllKeys.Select((k, i) => new ComplianceDocumentTypeField
            {
                FieldKey = k,
                IsVisible = DefaultVisible.Contains(k),
                IsRequired = DefaultVisible.Contains(k) && k != ComplianceFieldKey.Remarks,
                SortOrder = i
            }).ToList();

        private static CmpDocumentTypeDto ToDto(ComplianceDocumentType t, int certificateCount, List<CmpLookupDto> roles) => new()
        {
            Id = t.Id,
            Name = t.Name,
            Description = t.Description,
            DefaultReminderDays = t.DefaultReminderDays,
            RequiresStateApproval = t.RequiresStateApproval,
            RequiresCentralApproval = t.RequiresCentralApproval,
            RequiresGovernmentApproval = t.RequiresGovernmentApproval,
            IsActive = t.IsActive,
            CertificateCount = certificateCount,
            Roles = roles,
            Fields = t.Fields.OrderBy(f => f.SortOrder).ThenBy(f => f.FieldKey)
                .Select(f => new CmpDocumentTypeFieldDto
                {
                    FieldKey = f.FieldKey,
                    IsVisible = f.IsVisible,
                    IsRequired = f.IsRequired,
                    SortOrder = f.SortOrder
                }).ToList()
        };

        // Match the AppRole options used by EmployeeRegistration and DocumentTypes.razor.
        private static readonly HashSet<int> AllowedRoleIds = new[]
        {
            AppRole.CorporateAdmin, AppRole.Director, AppRole.AVP, AppRole.SMD,
            AppRole.SMM, AppRole.RM, AppRole.RMD, AppRole.MDO, AppRole.MO,
            AppRole.JMDO, AppRole.SpecialAdmin, AppRole.CommonRole,
            AppRole.MDAdmin, AppRole.MDHOD
        }.Select(r => (int)r).ToHashSet();

        private async Task<Dictionary<int, List<CmpLookupDto>>> LoadDocumentTypeRolesAsync(IEnumerable<int> documentTypeIds)
        {
            var ids = documentTypeIds.Distinct().ToArray();
            if (ids.Length == 0) return new();
            var rows = await _db.CmpDocumentTypeRoles.AsNoTracking()
                .Where(x => ids.Contains(x.DocumentTypeId))
                .Select(x => new { x.DocumentTypeId, x.RoleId }).ToListAsync();
            return rows.GroupBy(x => x.DocumentTypeId).ToDictionary(g => g.Key,
                g => g.Select(x => x.RoleId).Distinct().OrderBy(id => id)
                    .Select(id => new CmpLookupDto { Id = id, Name = ((AppRole)id).ToString() }).ToList());
        }

        private async Task<List<CmpLookupDto>> LoadDocumentTypeRolesAsync(int documentTypeId)
        {
            var roles = await LoadDocumentTypeRolesAsync(new[] { documentTypeId });
            return roles.GetValueOrDefault(documentTypeId) ?? new();
        }

        // Null preserves mappings for old clients; an explicit empty list clears them.
        private async Task SyncDocumentTypeRolesAsync(int documentTypeId, List<int>? roleIds)
        {
            if (roleIds is null) return;
            var wanted = roleIds.ToHashSet();
            var existing = await _db.CmpDocumentTypeRoles
                .Where(x => x.DocumentTypeId == documentTypeId).ToListAsync();
            var existingIds = existing.Select(x => x.RoleId).ToHashSet();
            _db.CmpDocumentTypeRoles.RemoveRange(existing.Where(x => !wanted.Contains(x.RoleId)));
            _db.CmpDocumentTypeRoles.AddRange(wanted.Where(id => !existingIds.Contains(id))
                .Select(id => new CmpDocumentTypeRole { DocumentTypeId = documentTypeId, RoleId = id }));
        }

        /// <summary>Active employee logins (Name, User Name, Role).</summary>
        private async Task<List<CmpEmployeeDto>> EmployeesAsync()
        {
            var rows = await (from login in _db.Employeelogins.AsNoTracking()
                              join user in _db.Users.AsNoTracking() on login.UserId equals user.Id
                              join info in _db.EmployeeInformation.AsNoTracking() on login.EmployeeInformationID equals info.Id
                              where login.IsActive
                              orderby info.Name
                              select new { user.Id, info.Name, user.UserName, login.Role }).ToListAsync();
            return rows.GroupBy(r => r.Id).Select(g => g.First())
                .Select(r => new CmpEmployeeDto { UserId = r.Id, Name = r.Name, UserName = r.UserName ?? "", Role = r.Role.ToString() })
                .ToList();
        }

        [HttpGet("lookups/employees")]
        public async Task<IActionResult> LookupEmployees()
        {
            if (!await HasAny("Entry", PagePermission.ComplianceDocumentTypes)
                && !await HasAny("Update", PagePermission.ComplianceDocumentTypes))
                return Forbid();
            return Ok(await EmployeesAsync());
        }

        private async Task AttachEmployeesAsync(params CmpDocumentTypeDto[] types)
        {
            var ids = types.Select(t => t.Id).ToArray();
            var rows = await _db.CmpDocumentTypeEmployees.AsNoTracking()
                .Where(x => ids.Contains(x.DocumentTypeId)).ToListAsync();
            if (rows.Count == 0) return;
            var employees = (await EmployeesAsync()).ToDictionary(e => e.UserId);
            foreach (var type in types)
                type.Employees = rows.Where(r => r.DocumentTypeId == type.Id)
                    .Select(r => employees.GetValueOrDefault(r.UserId)
                        ?? new CmpEmployeeDto { UserId = r.UserId, Name = "Inactive employee" })
                    .OrderBy(e => e.Name).ToList();
        }

        private async Task SyncDocumentTypeEmployeesAsync(int documentTypeId, List<string>? userIds)
        {
            if (userIds is null) return;
            var wanted = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet();
            var existing = await _db.CmpDocumentTypeEmployees
                .Where(x => x.DocumentTypeId == documentTypeId).ToListAsync();
            var existingIds = existing.Select(x => x.UserId).ToHashSet();
            _db.CmpDocumentTypeEmployees.RemoveRange(existing.Where(x => !wanted.Contains(x.UserId)));
            _db.CmpDocumentTypeEmployees.AddRange(wanted.Where(id => !existingIds.Contains(id))
                .Select(id => new CmpDocumentTypeEmployee { DocumentTypeId = documentTypeId, UserId = id }));
        }

        [HttpGet("lookups/fertilizers")]
        public async Task<IActionResult> LookupFertilizers()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rows = await ComplianceCertificateService.FertilizerProducts(_db)
                .OrderBy(p => p.Name)
                .Select(p => new CmpLookupDto { Id = p.Id, Name = p.Name }).ToListAsync();
            return Ok(rows);
        }

        private async Task<Dictionary<int, int>> CertificateCountsAsync() =>
            await _db.ComplianceCertificates.AsNoTracking()
                .GroupBy(c => c.DocumentTypeId)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count);

        private string? ValidateType(CmpDocumentTypeSaveDto? dto)
        {
            if (dto is null) return "Request body is required.";
            if (string.IsNullOrWhiteSpace(dto.Name)) return "Name is required.";
            if (dto.Name.Trim().Length > 150) return "Name must be 150 characters or fewer.";
            if (dto.Description is { Length: > 500 }) return "Description must be 500 characters or fewer.";
            if (dto.DefaultReminderDays < 0 || dto.DefaultReminderDays > 3650) return "Reminder days must be between 0 and 3650.";
            if (dto.RoleIds is not null && dto.RoleIds.Any(id => !AllowedRoleIds.Contains(id)))
                return "One or more selected roles are invalid.";
            if (dto.Fields is not null)
            {
                if (dto.Fields.GroupBy(f => f.FieldKey).Any(g => g.Count() > 1)) return "A field key appears more than once.";
                if (dto.Fields.Any(f => !Enum.IsDefined(f.FieldKey))) return "Unknown field key.";
            }
            return null;
        }

        private static void ApplyFields(ComplianceDocumentType entity, List<CmpDocumentTypeFieldDto> incoming)
        {
            foreach (var f in incoming)
            {
                var row = entity.Fields.FirstOrDefault(x => x.FieldKey == f.FieldKey);
                if (row is null)
                {
                    row = new ComplianceDocumentTypeField { FieldKey = f.FieldKey };
                    entity.Fields.Add(row);
                }
                row.IsVisible = f.IsVisible;
                row.IsRequired = f.IsVisible && f.IsRequired; // a hidden field can never be required
                row.SortOrder = f.SortOrder;
            }
        }

        private async Task<bool> TypeNameTakenAsync(string name, int? exceptId)
        {
            var lower = name.ToLower();
            return await _db.ComplianceDocumentTypes.AsNoTracking()
                .AnyAsync(t => t.Name.ToLower() == lower && (exceptId == null || t.Id != exceptId));
        }

        [HttpGet("document-types")]
        public async Task<IActionResult> GetDocumentTypes()
        {
            if (!await HasAny("View", PagePermission.ComplianceDocumentTypes, PagePermission.ComplianceConfiguration))
                return Forbid();

            var counts = await CertificateCountsAsync();
            var types = await _db.ComplianceDocumentTypes.AsNoTracking().Include(t => t.Fields)
                .OrderBy(t => t.Name).ToListAsync();
            var roles = await LoadDocumentTypeRolesAsync(types.Select(t => t.Id));
            var result = types.Select(t => ToDto(t, counts.GetValueOrDefault(t.Id), roles.GetValueOrDefault(t.Id) ?? new())).ToList();
            await AttachEmployeesAsync(result.ToArray());
            return Ok(result);
        }

        /// <summary>Dropdown source for any signed-in user; includes the field rules.</summary>
        [HttpGet("document-types/active")]
        public async Task<IActionResult> GetActiveDocumentTypes()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var types = await _db.ComplianceDocumentTypes.AsNoTracking().Include(t => t.Fields)
                .Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync();
            var roles = await LoadDocumentTypeRolesAsync(types.Select(t => t.Id));
            return Ok(types.Select(t => ToDto(t, 0, roles.GetValueOrDefault(t.Id) ?? new())).ToList());
        }

        /// <summary>Active document types selectable by the authenticated caller for new certificates.</summary>
        [HttpGet("document-types/selectable")]
        public async Task<IActionResult> GetSelectableDocumentTypes()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);
            var types = await ComplianceDocumentTypeRoleAccess.ForSelection(_db, User, caller)
                .Include(t => t.Fields).OrderBy(t => t.Name).ToListAsync();
            var roles = await LoadDocumentTypeRolesAsync(types.Select(t => t.Id));
            return Ok(types.Select(t => ToDto(t, 0, roles.GetValueOrDefault(t.Id) ?? new())).ToList());
        }

        [HttpGet("document-types/{id:int}")]
        public async Task<IActionResult> GetDocumentType(int id)
        {
            if (!await HasAny("View", PagePermission.ComplianceDocumentTypes, PagePermission.ComplianceConfiguration))
                return Forbid();

            var t = await _db.ComplianceDocumentTypes.AsNoTracking().Include(x => x.Fields)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (t is null) return NotFound(new { message = "Document type not found." });
            var count = await _db.ComplianceCertificates.CountAsync(c => c.DocumentTypeId == id);
            var result = ToDto(t, count, await LoadDocumentTypeRolesAsync(id));
            await AttachEmployeesAsync(result);
            return Ok(result);
        }

        [HttpPost("document-types")]
        public async Task<IActionResult> CreateDocumentType([FromBody] CmpDocumentTypeSaveDto dto)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Entry")) return Forbid();
            var error = ValidateType(dto);
            if (error is not null) return BadRequest(new { message = error });

            var name = dto.Name.Trim();
            if (await TypeNameTakenAsync(name, null))
                return BadRequest(new { message = $"Document type '{name}' already exists." });

            var caller = await _access.CallerAsync(User);
            var entity = new ComplianceDocumentType
            {
                Name = name,
                Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim(),
                DefaultReminderDays = dto.DefaultReminderDays,
                RequiresStateApproval = dto.RequiresStateApproval,
                RequiresCentralApproval = dto.RequiresCentralApproval,
                RequiresGovernmentApproval = dto.RequiresGovernmentApproval,
                IsActive = dto.IsActive,
                CreatedBy = caller.UserId,
                CreatedAt = DateTime.Now,
                Fields = DefaultFields()
            };
            if (dto.Fields is { Count: > 0 }) ApplyFields(entity, dto.Fields);

            await using var tx = await _db.Database.BeginTransactionAsync();
            _db.ComplianceDocumentTypes.Add(entity);
            try
            {
                await _db.SaveChangesAsync(); // Generate the document type ID first.
                await SyncDocumentTypeRolesAsync(entity.Id, dto.RoleIds);
                await SyncDocumentTypeEmployeesAsync(entity.Id, dto.EmployeeUserIds);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync();
                return Conflict(new { message = "Could not save the document type and its roles. Check the mapping configuration or refresh and retry." });
            }
            var result = ToDto(entity, 0, await LoadDocumentTypeRolesAsync(entity.Id));
            await AttachEmployeesAsync(result);
            return Ok(result);
        }

        [HttpPut("document-types/{id:int}")]
        public async Task<IActionResult> UpdateDocumentType(int id, [FromBody] CmpDocumentTypeSaveDto dto)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Update")) return Forbid();
            var error = ValidateType(dto);
            if (error is not null) return BadRequest(new { message = error });

            var entity = await _db.ComplianceDocumentTypes.Include(t => t.Fields).FirstOrDefaultAsync(t => t.Id == id);
            if (entity is null) return NotFound(new { message = "Document type not found." });

            var name = dto.Name.Trim();
            if (await TypeNameTakenAsync(name, id))
                return BadRequest(new { message = $"Document type '{name}' already exists." });

            var caller = await _access.CallerAsync(User);
            entity.Name = name;
            entity.Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
            entity.DefaultReminderDays = dto.DefaultReminderDays;
            entity.RequiresStateApproval = dto.RequiresStateApproval;
            entity.RequiresCentralApproval = dto.RequiresCentralApproval;
            entity.RequiresGovernmentApproval = dto.RequiresGovernmentApproval;
            entity.IsActive = dto.IsActive;
            entity.UpdatedBy = caller.UserId;
            entity.UpdatedAt = DateTime.Now;
            if (dto.Fields is not null) ApplyFields(entity, dto.Fields);

            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                // Save the parent first; its update holds the row lock until commit.
                await _db.SaveChangesAsync();
                await SyncDocumentTypeRolesAsync(id, dto.RoleIds);
                await SyncDocumentTypeEmployeesAsync(id, dto.EmployeeUserIds);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync();
                return Conflict(new { message = "Could not save the document type and its roles. Check the mapping configuration or refresh and retry." });
            }
            var count = await _db.ComplianceCertificates.CountAsync(c => c.DocumentTypeId == id);
            var result = ToDto(entity, count, await LoadDocumentTypeRolesAsync(id));
            await AttachEmployeesAsync(result);
            return Ok(result);
        }

        [HttpPatch("document-types/{id:int}/status")]
        public async Task<IActionResult> SetDocumentTypeStatus(int id, [FromBody] CmpStatusDto dto)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Update")) return Forbid();
            var entity = await _db.ComplianceDocumentTypes.FirstOrDefaultAsync(t => t.Id == id);
            if (entity is null) return NotFound(new { message = "Document type not found." });

            entity.IsActive = dto.IsActive;
            entity.UpdatedBy = ComplianceAccess.UserIdOf(User);
            entity.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();
            return Ok(new { entity.Id, entity.IsActive });
        }

        [HttpDelete("document-types/{id:int}")]
        public async Task<IActionResult> DeleteDocumentType(int id)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Delete")) return Forbid();
            var entity = await _db.ComplianceDocumentTypes.Include(t => t.Fields).FirstOrDefaultAsync(t => t.Id == id);
            if (entity is null) return NotFound(new { message = "Document type not found." });

            if (await _db.ComplianceCertificates.AnyAsync(c => c.DocumentTypeId == id))
                return BadRequest(new { message = "This document type has certificates and cannot be deleted. Deactivate it instead." });

            // Remove role mappings too (works whether the FK cascades or restricts).
            var roles = await _db.CmpDocumentTypeRoles.Where(x => x.DocumentTypeId == id).ToListAsync();
            _db.CmpDocumentTypeRoles.RemoveRange(roles);
            _db.CmpDocumentTypeEmployees.RemoveRange(
                await _db.CmpDocumentTypeEmployees.Where(x => x.DocumentTypeId == id).ToListAsync());
            _db.ComplianceDocumentTypes.Remove(entity); // fields cascade
            await _db.SaveChangesAsync();
            return Ok(new { message = "Document type deleted." });
        }

        // ---------------------------------------------------------------- specialties

        private async Task<bool> SpecialtyNameTakenAsync(string name, int? exceptId)
        {
            var lower = name.ToLower();
            return await _db.ComplianceSpecialties.AsNoTracking()
                .AnyAsync(s => s.Name.ToLower() == lower && (exceptId == null || s.Id != exceptId));
        }

        private static CmpSpecialtyDto ToDto(ComplianceSpecialty s) => new() { Id = s.Id, Name = s.Name, IsActive = s.IsActive };

        private static string? ValidateSpecialty(CmpSpecialtyDto? dto)
        {
            if (dto is null) return "Request body is required.";
            if (string.IsNullOrWhiteSpace(dto.Name)) return "Name is required.";
            if (dto.Name.Trim().Length > 150) return "Name must be 150 characters or fewer.";
            return null;
        }

        [HttpGet("specialties")]
        public async Task<IActionResult> GetSpecialties()
        {
            if (!await HasAny("View", PagePermission.ComplianceDocumentTypes, PagePermission.ComplianceConfiguration))
                return Forbid();
            var rows = await _db.ComplianceSpecialties.AsNoTracking().OrderBy(s => s.Name).ToListAsync();
            return Ok(rows.Select(ToDto).ToList());
        }

        [HttpGet("specialties/active")]
        public async Task<IActionResult> GetActiveSpecialties()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rows = await _db.ComplianceSpecialties.AsNoTracking().Where(s => s.IsActive).OrderBy(s => s.Name).ToListAsync();
            return Ok(rows.Select(ToDto).ToList());
        }

        [HttpPost("specialties")]
        public async Task<IActionResult> CreateSpecialty([FromBody] CmpSpecialtyDto dto)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Entry")) return Forbid();
            var error = ValidateSpecialty(dto);
            if (error is not null) return BadRequest(new { message = error });

            var name = dto.Name.Trim();
            if (await SpecialtyNameTakenAsync(name, null))
                return BadRequest(new { message = $"Specialty '{name}' already exists." });

            var entity = new ComplianceSpecialty
            {
                Name = name,
                IsActive = dto.IsActive,
                CreatedBy = ComplianceAccess.UserIdOf(User),
                CreatedAt = DateTime.Now
            };
            _db.ComplianceSpecialties.Add(entity);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return BadRequest(new { message = $"Specialty '{name}' already exists." }); }
            return Ok(ToDto(entity));
        }

        [HttpPut("specialties/{id:int}")]
        public async Task<IActionResult> UpdateSpecialty(int id, [FromBody] CmpSpecialtyDto dto)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Update")) return Forbid();
            var error = ValidateSpecialty(dto);
            if (error is not null) return BadRequest(new { message = error });

            var entity = await _db.ComplianceSpecialties.FirstOrDefaultAsync(s => s.Id == id);
            if (entity is null) return NotFound(new { message = "Specialty not found." });

            var name = dto.Name.Trim();
            if (await SpecialtyNameTakenAsync(name, id))
                return BadRequest(new { message = $"Specialty '{name}' already exists." });

            entity.Name = name;
            entity.IsActive = dto.IsActive;
            entity.UpdatedBy = ComplianceAccess.UserIdOf(User);
            entity.UpdatedAt = DateTime.Now;
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return BadRequest(new { message = $"Specialty '{name}' already exists." }); }
            return Ok(ToDto(entity));
        }

        [HttpPatch("specialties/{id:int}/status")]
        public async Task<IActionResult> SetSpecialtyStatus(int id, [FromBody] CmpStatusDto dto)
        {
            if (!await Has(PagePermission.ComplianceDocumentTypes, "Update")) return Forbid();
            var entity = await _db.ComplianceSpecialties.FirstOrDefaultAsync(s => s.Id == id);
            if (entity is null) return NotFound(new { message = "Specialty not found." });

            entity.IsActive = dto.IsActive;
            entity.UpdatedBy = ComplianceAccess.UserIdOf(User);
            entity.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();
            return Ok(ToDto(entity));
        }

        // ---------------------------------------------------------------- configuration (approval chain per type)

        [HttpGet("configuration")]
        public async Task<IActionResult> GetConfiguration()
        {
            if (!await Has(PagePermission.ComplianceConfiguration, "View")) return Forbid();
            var rows = await _db.ComplianceDocumentTypes.AsNoTracking().OrderBy(t => t.Name)
                .Select(t => new CmpConfigRowDto
                {
                    Id = t.Id,
                    Name = t.Name,
                    RequiresState = t.RequiresStateApproval,
                    RequiresCentral = t.RequiresCentralApproval,
                    RequiresGovernment = t.RequiresGovernmentApproval,
                    ReminderDays = t.DefaultReminderDays,
                    IsActive = t.IsActive
                }).ToListAsync();
            return Ok(rows);
        }

        [HttpPut("configuration/{id:int}")]
        public async Task<IActionResult> UpdateConfiguration(int id, [FromBody] CmpConfigUpdateDto dto)
        {
            if (!await Has(PagePermission.ComplianceConfiguration, "Update")) return Forbid();
            if (dto is null) return BadRequest(new { message = "Request body is required." });
            if (dto.ReminderDays < 0 || dto.ReminderDays > 3650)
                return BadRequest(new { message = "Reminder days must be between 0 and 3650." });

            var entity = await _db.ComplianceDocumentTypes.FirstOrDefaultAsync(t => t.Id == id);
            if (entity is null) return NotFound(new { message = "Document type not found." });

            entity.RequiresStateApproval = dto.RequiresState;
            entity.RequiresCentralApproval = dto.RequiresCentral;
            entity.RequiresGovernmentApproval = dto.RequiresGovernment;
            entity.DefaultReminderDays = dto.ReminderDays;
            // The Configuration page's active switch saves here (Configuration Update), so a full row is sent:
            // the flags, the days and IsActive. Document Types keeps its own PATCH document-types/{id}/status.
            // A body without isActive leaves the status as it is (it must not silently deactivate the type).
            if (dto.IsActive is bool active) entity.IsActive = active;
            entity.UpdatedBy = ComplianceAccess.UserIdOf(User);
            entity.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();

            return Ok(new CmpConfigRowDto
            {
                Id = entity.Id,
                Name = entity.Name,
                RequiresState = entity.RequiresStateApproval,
                RequiresCentral = entity.RequiresCentralApproval,
                RequiresGovernment = entity.RequiresGovernmentApproval,
                ReminderDays = entity.DefaultReminderDays,
                IsActive = entity.IsActive
            });
        }

        // ---------------------------------------------------------------- settings

        [HttpGet("settings")]
        public async Task<IActionResult> GetSettings()
        {
            if (!await Has(PagePermission.ComplianceConfiguration, "View")) return Forbid();
            var s = await _db.ComplianceSettings.AsNoTracking().Include(x => x.LimitStates)
                .FirstOrDefaultAsync(x => x.Id == 1);
            return Ok(ToDto(s));
        }

        private static CmpSettingsDto ToDto(ComplianceSetting? s) => s is null
            ? new CmpSettingsDto()
            : new CmpSettingsDto
            {
                StateApproverDesignationId = s.StateApproverDesignationId,
                CentralApproverDesignationId = s.CentralApproverDesignationId,
                GovernmentApproverDesignationId = s.GovernmentApproverDesignationId,
                WatcherDesignationId = s.WatcherDesignationId,
                StateApproverStateIds = s.LimitStates.Select(l => l.StateId).OrderBy(i => i).ToList()
            };

        [HttpPut("settings")]
        public async Task<IActionResult> PutSettings([FromBody] CmpSettingsDto dto)
        {
            if (!await Has(PagePermission.ComplianceConfiguration, "Update")) return Forbid();
            if (dto is null) return BadRequest(new { message = "Request body is required." });

            var designationIds = new[]
            {
                dto.StateApproverDesignationId, dto.CentralApproverDesignationId,
                dto.GovernmentApproverDesignationId, dto.WatcherDesignationId
            }.Where(i => i.HasValue).Select(i => i!.Value).Distinct().ToList();
            if (designationIds.Count > 0)
            {
                var found = await _db.Designations.AsNoTracking().Where(d => designationIds.Contains(d.Id))
                    .Select(d => new { d.Name, d.IsActive }).ToListAsync();
                if (found.Count != designationIds.Count)
                    return BadRequest(new { message = "One of the selected designations does not exist." });
                // Only active designations can approve or watch (the lookup lists only active ones too).
                var inactive = found.Where(d => !d.IsActive).Select(d => d.Name).OrderBy(n => n).ToList();
                if (inactive.Count > 0)
                    return BadRequest(new { message = $"The designation {string.Join(", ", inactive)} is inactive. Choose an active designation." });
            }

            var stateIds = (dto.StateApproverStateIds ?? new List<int>()).Distinct().ToList();
            if (stateIds.Count > 0)
            {
                var found = await _db.States.AsNoTracking().CountAsync(s => stateIds.Contains(s.Id));
                if (found != stateIds.Count)
                    return BadRequest(new { message = "One of the selected states does not exist." });
            }

            var entity = await _db.ComplianceSettings.Include(s => s.LimitStates).FirstOrDefaultAsync(s => s.Id == 1);
            if (entity is null)
            {
                entity = new ComplianceSetting { Id = 1 };
                _db.ComplianceSettings.Add(entity);
            }

            entity.StateApproverDesignationId = dto.StateApproverDesignationId;
            entity.CentralApproverDesignationId = dto.CentralApproverDesignationId;
            entity.GovernmentApproverDesignationId = dto.GovernmentApproverDesignationId;
            entity.WatcherDesignationId = dto.WatcherDesignationId;
            entity.UpdatedBy = ComplianceAccess.UserIdOf(User);
            entity.UpdatedAt = DateTime.Now;

            _db.ComplianceSettingStates.RemoveRange(entity.LimitStates.Where(l => !stateIds.Contains(l.StateId)).ToList());
            var existing = entity.LimitStates.Select(l => l.StateId).ToHashSet();
            foreach (var sid in stateIds.Where(i => !existing.Contains(i)))
                entity.LimitStates.Add(new ComplianceSettingState { StateId = sid });

            await _db.SaveChangesAsync();
            return Ok(ToDto(entity));
        }

        // ---------------------------------------------------------------- lookups

        [HttpGet("lookups/designations")]
        public async Task<IActionResult> LookupDesignations()
        {
            if (!await Has(PagePermission.ComplianceConfiguration, "View")) return Forbid();
            var rows = await _db.Designations.AsNoTracking().Where(d => d.IsActive).OrderBy(d => d.Name)
                .Select(d => new CmpLookupDto { Id = d.Id, Name = d.Name }).ToListAsync();
            return Ok(rows);
        }

        [HttpGet("lookups/states")]
        public async Task<IActionResult> LookupStates()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var rows = await _db.States.AsNoTracking().Where(s => s.IsActive).OrderBy(s => s.StateName)
                .Select(s => new CmpLookupDto { Id = s.Id, Name = s.StateName, Code = s.StateCode }).ToListAsync();
            return Ok(rows);
        }

        [HttpGet("lookups/regions")]
        public async Task<IActionResult> LookupRegions([FromQuery] int? stateId)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var q = _db.Regions.AsNoTracking().Where(r => r.IsActive);
            if (stateId is not null) q = q.Where(r => r.StateId == stateId);
            var rows = await q.OrderBy(r => r.RegionName)
                .Select(r => new CmpLookupDto { Id = r.Id, Name = r.RegionName, Code = r.RegionCode, Extra = r.StateId.ToString() })
                .ToListAsync();
            return Ok(rows);
        }

        [HttpGet("lookups/headquarters")]
        public async Task<IActionResult> LookupHeadquarters([FromQuery] int? regionId)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var q = _db.Headquarters.AsNoTracking().Where(h => h.IsActive);
            if (regionId is not null) q = q.Where(h => h.RegionId == regionId);
            var rows = await q.OrderBy(h => h.HeadquarterName)
                .Select(h => new CmpLookupDto { Id = h.Id, Name = h.HeadquarterName, Extra = h.RegionId.ToString() })
                .ToListAsync();
            return Ok(rows);
        }

        /// <summary>Active dealers that have a dealer code (new registrations get one on final approval). </summary>
        [HttpGet("lookups/dealers")]
        public async Task<IActionResult> LookupDealers(
            [FromQuery] int? stateId, [FromQuery] int? regionId, [FromQuery] int? hqId, [FromQuery] string? q)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var query = _db.DealerRegistrations.AsNoTracking()
                .Where(d => d.Status == DealerStatus.Active
                            && ((d.DealerCode != null && d.DealerCode != "") || (d.GreenStarCode != null && d.GreenStarCode != "")));
            if (stateId is > 0) query = query.Where(d => d.StateId == stateId);
            if (regionId is > 0) query = query.Where(d => d.Region == regionId);
            if (hqId is > 0) query = query.Where(d => d.HQ == hqId);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLower();
                query = query.Where(d => d.FirmName.ToLower().Contains(term)
                    || (d.DealerCode != null && d.DealerCode.ToLower().Contains(term))
                    || (d.GreenStarCode != null && d.GreenStarCode.ToLower().Contains(term)));
            }
            var rows = await query.OrderBy(d => d.FirmName)
                .Select(d => new CmpDealerLookupDto
                {
                    Id = d.Id,
                    Name = d.FirmName,
                    Code = d.DealerCode,
                    GreenStarCode = d.GreenStarCode
                }).ToListAsync();
            return Ok(rows);
        }

        // ---------------------------------------------------------------- me

        private static readonly PagePermission[] CompliancePages =
        {
            PagePermission.ComplianceDashboard, PagePermission.ComplianceDocumentTypes,
            PagePermission.ComplianceConfiguration, PagePermission.ComplianceCertificates,
            PagePermission.ComplianceApprovals, PagePermission.ComplianceReports
        };

        [HttpGet("me")]
        public async Task<IActionResult> Me()
        {
            var caller = await _access.CallerAsync(User);
            var pages = new Dictionary<string, CmpPageAccessDto>();
            foreach (var p in CompliancePages)
            {
                pages[p.ToString()] = new CmpPageAccessDto
                {
                    View = await Has(p, "View"),
                    Entry = await Has(p, "Entry"),
                    Update = await Has(p, "Update"),
                    Delete = await Has(p, "Delete")
                };
            }
            return Ok(new CmpMeDto
            {
                IsAdmin = caller.IsAdmin,
                IsWatcher = caller.IsWatcher,
                Stages = caller.Stages.ToList(),
                CanEntry = pages[nameof(PagePermission.ComplianceCertificates)].Entry,
                Pages = pages
            });
        }
    }
}
