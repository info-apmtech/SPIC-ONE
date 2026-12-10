using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Spic.Infrastructure.Data;
using SPIC.Core.Compliance;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using SpicAPI.Services.Compliance;

namespace SpicAPI.Controllers.Compliance
{
    /// <summary>
    /// Compliance approvals: per-stage queues, pending counts, approve and reject. The caller must hold the stage
    /// (Admin holds all); a State approver acts only inside the state limit. 403 = not your stage or state,
    /// 404 = not visible, 400 = the certificate is no longer at that stage (also a repeated approve).
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/Compliance/approvals")]
    public class ComplianceApprovalsController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly ComplianceAccess _access;
        private readonly ComplianceCertificateService _svc;

        public ComplianceApprovalsController(AppDbContext db, ComplianceAccess access, ComplianceCertificateService svc)
        {
            _db = db;
            _access = access;
            _svc = svc;
        }

        private static readonly object NotFoundBody = new { message = "Certificate not found." };

        /// <summary>Certificates of the caller's State-stage scope (everything for Admin or other stages).</summary>
        private IQueryable<ComplianceCertificate> InStageScope(ComplianceCaller c, ComplianceStage stage)
        {
            var q = _db.ComplianceCertificates.AsQueryable();
            if (stage != ComplianceStage.State || c.IsAdmin || c.StateApproverLimit.Count == 0) return q;
            var limit = c.StateApproverLimit.ToList();
            return q.Where(x => x.StateId == null || limit.Contains(x.StateId.Value));
        }

        [HttpGet]
        public async Task<IActionResult> Queue([FromQuery] ComplianceStage? stage, [FromQuery] string? bucket,
            [FromQuery] int? page = 1, [FromQuery] int? pageSize = 10)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            if (stage is null || !Enum.IsDefined(stage.Value)) return BadRequest(new { message = "Choose a stage: 1 State, 2 Central, 3 Government." });
            var caller = await _access.CallerAsync(User);
            if (!caller.Stages.Contains(stage.Value)) return Forbid();

            var s = stage.Value;
            var uid = caller.UserId;
            var q = InStageScope(caller, s);
            switch ((bucket ?? "pending").Trim().ToLowerInvariant())
            {
                case "pending":
                    var pendingStatus = ComplianceWorkflow.StatusFor(s);
                    q = q.Where(x => x.Status == pendingStatus);
                    break;
                case "approved":
                    q = q.Where(x => x.History.Any(h => h.Action == ComplianceHistoryAction.Approved && h.Stage == s && h.ByUserId == uid));
                    break;
                case "rejected":
                    q = q.Where(x => x.History.Any(h => h.Action == ComplianceHistoryAction.Rejected && h.Stage == s && h.ByUserId == uid));
                    break;
                default:
                    return BadRequest(new { message = "Bucket must be pending, approved or rejected." });
            }
            return Ok(await _svc.PageAsync(q, page, pageSize));
        }

        [HttpGet("counts")]
        public async Task<IActionResult> Counts()
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            var caller = await _access.CallerAsync(User);

            async Task<int> CountAsync(ComplianceStage s)
            {
                if (!caller.Stages.Contains(s)) return 0;
                var status = ComplianceWorkflow.StatusFor(s);
                return await InStageScope(caller, s).CountAsync(x => x.Status == status);
            }

            return Ok(new CmpApprovalCountsDto
            {
                State = await CountAsync(ComplianceStage.State),
                Central = await CountAsync(ComplianceStage.Central),
                Government = await CountAsync(ComplianceStage.Government)
            });
        }

        /// <summary>
        /// Shared checks before approve / reject. Returns an error result, or null when the caller may act on
        /// <paramref name="stage"/> for this certificate (status is re-checked under a row lock afterwards).
        /// </summary>
        private async Task<IActionResult?> GuardAsync(int id, ComplianceStage stage, ComplianceCaller caller)
        {
            if (!caller.Stages.Contains(stage)) return Forbid();
            var cert = await _db.ComplianceCertificates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (cert is null) return NotFound(NotFoundBody);
            var canEntry = await _access.HasPageAsync(User, PagePermission.ComplianceCertificates, "Entry");
            if (!_access.CanSee(caller, cert, canEntry)) return NotFound(NotFoundBody);
            if (stage == ComplianceStage.State && !caller.IsAdmin
                && !ComplianceWorkflow.StateInScope(cert.StateId, caller.StateApproverLimit))
                return Forbid();
            return null;
        }

        private static string? NotAtStage(ComplianceCertificate cert, ComplianceStage stage) =>
            ComplianceWorkflow.StageOf(cert.Status) == stage
                ? null
                : $"This certificate is no longer pending at the {stage} stage.";

        [HttpPost("{id:int}/approve")]
        public async Task<IActionResult> Approve(int id, [FromBody] CmpApproveDto dto)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            if (dto is null || !Enum.IsDefined(dto.Stage)) return BadRequest(new { message = "Choose a valid stage." });
            var comments = string.IsNullOrWhiteSpace(dto.Comments) ? null : dto.Comments.Trim();
            var checkList = string.IsNullOrWhiteSpace(dto.CheckList) ? null : dto.CheckList.Trim();
            var feeReceipt = string.IsNullOrWhiteSpace(dto.FeeReceiptNo) ? null : dto.FeeReceiptNo.Trim();
            if (comments is { Length: > 2000 }) return BadRequest(new { message = "Comments must be 2000 characters or fewer." });
            if (checkList is { Length: > 2000 }) return BadRequest(new { message = "Check list must be 2000 characters or fewer." });
            if (feeReceipt is { Length: > 100 }) return BadRequest(new { message = "Fee receipt no must be 100 characters or fewer." });

            var caller = await _access.CallerAsync(User);
            var denied = await GuardAsync(id, dto.Stage, caller);
            if (denied is not null) return denied;

            ComplianceCertificate cert;
            ComplianceStage? next;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var locked = await _svc.LockAsync(id);
                if (locked is null) return NotFound(NotFoundBody);
                cert = locked;
                var error = NotAtStage(cert, dto.Stage);
                if (error is not null) return BadRequest(new { message = error });

                var now = DateTime.Now;
                switch (dto.Stage)
                {
                    case ComplianceStage.State:
                        cert.StateComments = comments;
                        cert.StateApprovedByUserId = caller.UserId;
                        cert.StateApprovedByName = caller.Name;
                        cert.StateApprovedAt = now;
                        break;
                    case ComplianceStage.Central:
                        cert.CentralComments = comments;
                        cert.CentralApprovedByUserId = caller.UserId;
                        cert.CentralApprovedByName = caller.Name;
                        cert.CentralApprovedAt = now;
                        break;
                    default:
                        cert.GovernmentComments = comments;
                        cert.CheckList = checkList;
                        cert.FeeReceiptNo = feeReceipt;
                        cert.GovernmentApprovedByUserId = caller.UserId;
                        cert.GovernmentApprovedByName = caller.Name;
                        cert.GovernmentApprovedAt = now;
                        break;
                }

                next = ComplianceWorkflow.NextStage(dto.Stage, cert.ReqState, cert.ReqCentral, cert.ReqGovernment);
                cert.Status = ComplianceWorkflow.StatusFor(next);
                cert.UpdatedBy = caller.UserId;
                cert.UpdatedAt = now;
                _svc.AddHistory(cert, caller, ComplianceHistoryAction.Approved, dto.Stage, comments);
                if (next is null)
                {
                    _svc.AddHistory(cert, caller, ComplianceHistoryAction.Completed, dto.Stage);
                    // A renewal replaces the version that was current, in this same transaction.
                    if (cert.IsRenewal) await _svc.MakeCurrentAsync(cert);
                }
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }

            if (next is null)
                await _svc.NotifyAsync(cert, ComplianceNotificationType.Completed, dto.Stage, caller.Name);
            else
            {
                await _svc.NotifyAsync(cert, ComplianceNotificationType.StageApproved, dto.Stage, caller.Name);
                await _svc.NotifyAsync(cert, ComplianceNotificationType.ApprovalNeeded, next, caller.Name);
            }
            return await DetailAsync(id, caller);
        }

        [HttpPost("{id:int}/reject")]
        public async Task<IActionResult> Reject(int id, [FromBody] CmpRejectDto dto)
        {
            if (!await _access.HasAnyComplianceAccessAsync(User)) return Forbid();
            if (dto is null || !Enum.IsDefined(dto.Stage)) return BadRequest(new { message = "Choose a valid stage." });
            var comments = dto.Comments?.Trim();
            if (string.IsNullOrEmpty(comments)) return BadRequest(new { message = "Comments are required to reject." });
            if (comments.Length > 2000) return BadRequest(new { message = "Comments must be 2000 characters or fewer." });

            var caller = await _access.CallerAsync(User);
            var denied = await GuardAsync(id, dto.Stage, caller);
            if (denied is not null) return denied;

            ComplianceCertificate cert;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                var locked = await _svc.LockAsync(id);
                if (locked is null) return NotFound(NotFoundBody);
                cert = locked;
                var error = NotAtStage(cert, dto.Stage);
                if (error is not null) return BadRequest(new { message = error });

                switch (dto.Stage)
                {
                    case ComplianceStage.State: cert.StateComments = comments; break;
                    case ComplianceStage.Central: cert.CentralComments = comments; break;
                    default: cert.GovernmentComments = comments; break;
                }
                cert.Status = ComplianceStatus.Rejected;
                cert.RejectedStage = dto.Stage;
                cert.RejectionReason = comments;
                cert.UpdatedBy = caller.UserId;
                cert.UpdatedAt = DateTime.Now;
                _svc.AddHistory(cert, caller, ComplianceHistoryAction.Rejected, dto.Stage, comments);
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }

            await _svc.NotifyAsync(cert, ComplianceNotificationType.Rejected, dto.Stage, caller.Name);
            return await DetailAsync(id, caller);
        }

        private async Task<IActionResult> DetailAsync(int id, ComplianceCaller caller)
        {
            var canEntry = await _access.HasPageAsync(User, PagePermission.ComplianceCertificates, "Entry");
            var cert = await _svc.LoadFullAsync(id);
            if (cert is null) return NotFound(NotFoundBody);
            // After acting, an approver still sees it (it passed or was rejected at their stage).
            return Ok(await _svc.ToDetailAsync(cert, caller, canEntry));
        }
    }
}
