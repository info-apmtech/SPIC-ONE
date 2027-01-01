using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;

namespace SpicAPI.Controllers
{
    public partial class CSR1Controller
    {
        // Admin correction of a CSR-1 program date, in any status.
        [Authorize(Roles = "Admin,SuperAdmin")]
        [HttpPut("{id:int}/program-date")]
        public async Task<IActionResult> UpdateProgramDate(int id, [FromQuery] DateTime date)
        {
            if (date.Year < 2000) return BadRequest(new { message = "Enter a valid program date." });

            var csr1 = await _db.Set<CSR1>().FirstOrDefaultAsync(x => x.Id == id && x.IsActive);
            if (csr1 == null) return NotFound(new { message = $"CSR-1 #{id} not found." });

            csr1.CSR1Date = DateTime.SpecifyKind(date.Date, csr1.CSR1Date.Kind);
            // Review and approval require the date to stay within the allocated month/year.
            if (csr1.ProgramMonth.HasValue) csr1.ProgramMonth = date.Month;
            if (csr1.ProgramYear.HasValue) csr1.ProgramYear = date.Year;
            csr1.UpdatedBy = CurrentUserId;
            csr1.UpdatedAt = DateTime.Now;

            await _db.SaveChangesAsync();
            return Ok(new { message = "Program date updated." });
        }
    }
}
