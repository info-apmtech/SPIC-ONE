using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SPIC.Core.IssueTracker;
using Spic.Infrastructure.Data;
using SpicAPI.Services;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// The signed-in Issue Tracker (docs/issue-tracker.md). No captcha or code here. Who may use it and who
    /// handles issues is IssueRules: a raiser sees only their own issues, SuperAdmin sees all and changes status.
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class IssueTrackerController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly UserManager<UserInfo> _users;
        private readonly IssueTrackerStore _store;

        public IssueTrackerController(AppDbContext db, UserManager<UserInfo> users, IssueTrackerStore store)
        {
            _db = db;
            _users = users;
            _store = store;
        }

        private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

        private AppRole? Role =>
            Enum.TryParse<AppRole>(User.FindFirstValue(ClaimTypes.Role), true, out var role) ? role : null;

        private bool CanManage => IssueRules.CanManage(Role);

        private async Task<bool> CanUseAsync()
        {
            if (string.IsNullOrWhiteSpace(UserId)) return false;
            var roleAccess = await _db.Users.AsNoTracking()
                .Where(u => u.Id == UserId && u.Designation != null && u.Designation.IsActive)
                .Select(u => u.Designation!.RoleAccess)
                .FirstOrDefaultAsync();
            return IssueRules.CanRaise(Role, roleAccess);
        }

        /// <summary>The caller's own issues, or every issue for the handler.</summary>
        private IQueryable<IssueTicket> Visible()
        {
            var issues = _db.IssueTickets.AsNoTracking();
            if (CanManage) return issues;
            var userId = UserId;
            return issues.Where(i => i.ReporterUserId == userId);
        }

        [HttpGet("reporter")]
        public async Task<IActionResult> Reporter()
        {
            if (!await CanUseAsync()) return Forbid();
            var reporter = await ReporterAsync();
            return reporter is null ? Unauthorized() : Ok(reporter);
        }

        [HttpGet]
        public async Task<IActionResult> List()
        {
            if (!await CanUseAsync()) return Forbid();
            var items = await Visible()
                .OrderByDescending(i => i.CreatedAtUtc)
                .Select(i => new IssueListItemDto
                {
                    Id = i.Id,
                    Module = i.Module,
                    Description = i.Description,
                    Status = i.Status,
                    Source = i.Source,
                    ReporterName = i.ReporterName,
                    CreatedAtUtc = i.CreatedAtUtc,
                    AttachmentCount = i.Attachments.Count
                })
                .ToListAsync();
            foreach (var item in items) item.ReferenceNo = IssueRules.ReferenceNo(item.Id);
            return Ok(new IssueListDto { CanManage = CanManage, Items = items });
        }

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            if (!await CanUseAsync()) return Forbid();
            var issue = await Visible()
                .Include(i => i.Attachments)
                .Include(i => i.History)
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == id);
            return issue is null ? NotFound(Error("This issue was not found.")) : Ok(Detail(issue));
        }

        [HttpGet("{id:int}/attachments/{attachmentId:int}")]
        public async Task<IActionResult> Attachment(int id, int attachmentId)
        {
            if (!await CanUseAsync()) return Forbid();
            if (!await Visible().AnyAsync(i => i.Id == id)) return NotFound();
            var attachment = await _db.IssueAttachments.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == attachmentId && a.IssueTicketId == id);
            if (attachment is null) return NotFound();
            var path = _store.PathOf(attachment);
            if (!System.IO.File.Exists(path)) return NotFound();
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return PhysicalFile(path, attachment.ContentType);
        }

        [HttpPost]
        [RequestSizeLimit(IssueRules.MaxRequestBytes)]
        public async Task<IActionResult> Create([FromForm] string? module, [FromForm] string? description,
            [FromForm] List<IFormFile>? files)
        {
            if (!await CanUseAsync()) return Forbid();
            if (IssueRules.FieldsError(module, description) is { } fieldError)
                return BadRequest(Error(fieldError));
            var (images, imageError) = await IssueTrackerStore.ReadImagesAsync(files);
            if (imageError is not null)
                return BadRequest(Error(imageError));

            // The reporter always comes from the account, never from the request.
            var reporter = await ReporterAsync();
            if (reporter is null) return Unauthorized();

            var issue = new IssueTicket
            {
                Source = IssueSource.Internal,
                ReporterUserId = UserId,
                ReporterName = reporter.Name,
                ReporterPhone = reporter.Phone,
                ReporterEmail = reporter.Email,
                Module = module!.Trim(),
                Description = description!.Trim().ReplaceLineEndings("\n")
            };
            await using var tx = await _db.Database.BeginTransactionAsync();
            await _store.AddAsync(issue, images);
            await tx.CommitAsync();
            return Ok(new IssueCreatedDto { Id = issue.Id, ReferenceNo = IssueRules.ReferenceNo(issue.Id) });
        }

        [HttpPost("{id:int}/status")]
        public async Task<IActionResult> UpdateStatus(int id, [FromBody] IssueStatusUpdateDto dto)
        {
            if (!CanManage) return Forbid();
            if (!Enum.IsDefined(dto.Status)) return BadRequest(Error("Unknown status."));
            var remark = dto.Remark?.Trim();
            if (string.IsNullOrEmpty(remark)) remark = null;
            if (remark?.Length > IssueRules.MaxRemarkLength)
                return BadRequest(Error($"The remark can be at most {IssueRules.MaxRemarkLength} characters."));

            var issue = await _db.IssueTickets.Include(i => i.Attachments).Include(i => i.History).AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == id);
            if (issue is null) return NotFound(Error("This issue was not found."));
            if (issue.Status == dto.Status && remark is null)
                return BadRequest(Error("Choose a different status or add a remark."));

            var now = DateTime.UtcNow;
            var me = await _users.FindByIdAsync(UserId);
            issue.History.Add(new IssueHistory
            {
                FromStatus = issue.Status,
                ToStatus = dto.Status,
                Remark = remark,
                ByUserId = UserId,
                ByName = me?.Name ?? me?.UserName ?? "SuperAdmin",
                AtUtc = now
            });
            if (issue.Status != dto.Status)
                issue.CompletedAtUtc = dto.Status == IssueStatus.Completed ? now : null;
            issue.Status = dto.Status;
            issue.UpdatedAtUtc = now;
            await _db.SaveChangesAsync();
            return Ok(Detail(issue));
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>Name, mobile and email from the account; an employee record fills what the account lacks.</summary>
        private async Task<IssueReporterDto?> ReporterAsync()
        {
            var user = await _users.FindByIdAsync(UserId);
            if (user is null) return null;

            var login = (await _db.Employeelogins.AsNoTracking().ResolveAsync(user.Id, user.UserName)).Row;
            var employee = login is null ? null : await _db.EmployeeInformation.AsNoTracking()
                .Where(e => e.Id == login.EmployeeInformationID)
                .Select(e => new { e.Name, e.OfficialPhoneNumber, e.PersonalPhoneNumber, e.Email })
                .FirstOrDefaultAsync();

            static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
            static string Cut(string value, int max) => value.Length > max ? value[..max] : value;

            var phone = First(user.PhoneNumber, employee?.OfficialPhoneNumber, employee?.PersonalPhoneNumber);
            var email = First(user.Email, employee?.Email);
            return new IssueReporterDto
            {
                Name = Cut(First(user.Name, employee?.Name, user.UserName) ?? "User", IssueRules.MaxNameLength),
                Phone = phone is null ? null : Cut(phone, 20),
                Email = email is null ? null : Cut(email, 256)
            };
        }

        private IssueDetailDto Detail(IssueTicket issue) => new()
        {
            CanManage = CanManage,
            ReporterPhone = issue.ReporterPhone,
            ReporterEmail = issue.ReporterEmail,
            Issue = new IssueListItemDto
            {
                Id = issue.Id,
                ReferenceNo = IssueRules.ReferenceNo(issue.Id),
                Module = issue.Module,
                Description = issue.Description,
                Status = issue.Status,
                Source = issue.Source,
                ReporterName = issue.ReporterName,
                CreatedAtUtc = issue.CreatedAtUtc,
                AttachmentCount = issue.Attachments.Count
            },
            Attachments = issue.Attachments.OrderBy(a => a.Id)
                .Select(a => new IssueAttachmentDto { Id = a.Id, FileName = a.FileName, ContentType = a.ContentType, Size = a.Size })
                .ToList(),
            History = issue.History.OrderByDescending(h => h.AtUtc)
                .Select(h => new IssueHistoryDto
                {
                    FromStatus = h.FromStatus,
                    ToStatus = h.ToStatus,
                    Remark = h.Remark,
                    ByName = h.ByName,
                    AtUtc = h.AtUtc
                })
                .ToList()
        };

        private static IssueErrorDto Error(string message) => new() { Message = message };
    }
}
