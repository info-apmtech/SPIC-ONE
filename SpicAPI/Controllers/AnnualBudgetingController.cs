using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using SPIC.Core.Interfaces;
using Spic.Infrastructure.Data;

namespace SpicAPI.Controllers
{
    [Route("api/[controller]")]
    public class AnnualBudgetingController(
        IGenericRepository<AnnualBudgeting> repo,
        AppDbContext db)
        : GenericCrudController<AnnualBudgeting>(repo)
    {
        [Authorize]
        [HttpGet("all-with-names")]
        public async Task<IActionResult> GetAllWithNames()
        {
            var budgets = await repo
                .GetAllWithInactive()
                .AsNoTracking()
                .OrderByDescending(x => x.Id)
                .ToListAsync();

            var userIds = budgets
                .SelectMany(x => new[]
                {
                    x.CreatedBy,
                    x.UpdatedBy
                })
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList();

            var users = await db.Users
                .AsNoTracking()
                .Where(x => userIds.Contains(x.Id))
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.UserName
                })
                .ToListAsync();

            var userLookup = users.ToDictionary(x => x.Id);

            foreach (var budget in budgets)
            {
                var createdByUser =
                    !string.IsNullOrWhiteSpace(budget.CreatedBy)
                    && userLookup.TryGetValue(
                        budget.CreatedBy, out var creator)
                    ? creator
                    : null;

                var updatedByUser =
                    !string.IsNullOrWhiteSpace(budget.UpdatedBy)
                    && userLookup.TryGetValue(
                        budget.UpdatedBy, out var updater)
                    ? updater
                    : null;

                budget.CreatedByName =
                    createdByUser?.Name
                    ?? createdByUser?.UserName
                    ?? budget.CreatedBy;

                budget.UpdatedByName =
                    updatedByUser?.Name
                    ?? updatedByUser?.UserName
                    ?? budget.UpdatedBy;
            }

            return Ok(budgets);
        }
    }
}