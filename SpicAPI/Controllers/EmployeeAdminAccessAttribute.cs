using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SPIC.Core.Entities;
using Spic.Infrastructure.Data;

namespace SpicAPI.Controllers
{
	/// <summary>
	/// The server side of the Employee Management screens' buttons (LoginState.Can on
	/// <see cref="PagePermission.EmployeeRegistration"/>).
	/// Allowed: Admin / SuperAdmin, or a user whose active Designation grants the action on that page.
	/// With no action named, any grant on the page is enough (reads).
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
	internal sealed class EmployeeAdminAccessAttribute : Attribute, IAsyncAuthorizationFilter
	{
		private readonly string? _action;

		public EmployeeAdminAccessAttribute() { }

		public EmployeeAdminAccessAttribute(string action) => _action = action;

		public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
		{
			if (!await IsAllowedAsync(context.HttpContext, _action))
				context.Result = Denied();
		}

		public static async Task<bool> IsAllowedAsync(HttpContext http, string? action)
		{
			var user = http.User;
			if (user.IsInRole(nameof(AppRole.Admin)) || user.IsInRole(nameof(AppRole.SuperAdmin)))
				return true;

			var db = http.RequestServices.GetRequiredService<AppDbContext>();
			var designation = await GuestHouseReceptionistScope.GetDesignationAsync(db, user);

			return action == null
				? designation != null && RoleAccessPermissions.HasPage(designation.RoleAccess, PagePermission.EmployeeRegistration)
				: GuestHouseReceptionistScope.HasAction(designation, PagePermission.EmployeeRegistration, action);
		}

		public static ObjectResult Denied() =>
			new(new { message = "You do not have permission to perform this action on employees." })
			{
				StatusCode = StatusCodes.Status403Forbidden
			};
	}

	/// <summary>
	/// For api/Employeelogin. Reads are a name / role lookup used by several staff screens (dealer
	/// review included), so any signed-in user except a Dealer may read. Writes need the matching
	/// Employee Registration action.
	/// </summary>
	[AttributeUsage(AttributeTargets.Class)]
	internal sealed class EmployeeloginAccessAttribute : Attribute, IAsyncAuthorizationFilter
	{
		public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
		{
			var method = context.HttpContext.Request.Method;
			var allowed = HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
				? !context.HttpContext.User.IsInRole(nameof(AppRole.Dealer))
				: await EmployeeAdminAccessAttribute.IsAllowedAsync(context.HttpContext,
					HttpMethods.IsPost(method) ? "Entry"
					: HttpMethods.IsDelete(method) ? "Delete"
					: "Update");

			if (!allowed)
				context.Result = EmployeeAdminAccessAttribute.Denied();
		}
	}
}
