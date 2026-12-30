using System;
using System.Linq;
using SPIC.Core.Entities;

namespace SPIC.MauiBlazorApp.Shared.Services
{
    /// <summary>
    /// "Does this user's navigation menu lead to this route?" - the Help Desk's menu question.
    /// <see cref="RouteAccess"/> answers only "may the URL be opened", which is wider (several pages
    /// are open to every signed-in user while their menu entry follows the designation).
    /// Answers come from the menu's own rules: <see cref="ShellNavigation.IsAccessible"/> and
    /// <see cref="LoginState.CanSeeMenu(string)"/>; only the NavMenu entries that have no
    /// ShellNavigation destination are mapped here.
    /// </summary>
    public static class HelpMenuAccess
    {
        /// <summary>True / false: the menu owning <paramref name="route"/> is shown / hidden.
        /// Null: no menu owns the route (detail and sub pages).</summary>
        public static bool? Shows(LoginState login, string route)
        {
            var path = "/" + route.Split('?', '#')[0].Trim('/');
            var first = ShellNavigation.FirstSegment(path);

            switch (first.ToLowerInvariant())
            {
                // NavMenu entries (or child pages of one) without a ShellNavigation destination.
                case "salestrackinglist":
                    return login.CanSeeMenu(PagePermission.SalesTracking);
                case "dealersalesupload":
                case "auditoverview":
                case "salesplan":
                case "planreview":
                case "periodendreview":
                case "salesauditdetails":
                case "salestracking":
                    return login.CanSeeMenu(PagePermission.SalesAudit);
                case "extensionrequestdetails":
                    return login.CanSeeMenu(PagePermission.ExtensionRequests);
                case "statebudgetmanagement":
                    return login.CanSeeMenu(PagePermission.BudgetAllocations);
                case "csr-2list":
                    return login.CanSeeMenu(PagePermission.CSR2);
                // The shell's CSR-1 Create rule is role-only; NavMenu also needs the page.
                case "create-csr-1management":
                    return login.CanSeeMenu(PagePermission.CSR1Create);
                // NavMenu also shows Publicity Review to RMD (view-only tracking).
                case "publicityreview":
                    return login.CanViewPublicityReview && (login.UserRole == AppRole.RMD || login.CanSeeMenu(PagePermission.PublicityReview));
                // NavMenu hides these two from JMDO. The Soil Sample task on Tasks Allocation still
                // opens the collect, payment and consignment pages under /SampleCollection, so only
                // the list itself has no way in.
                case "samplecollection" when login.UserRole == AppRole.JMDO:
                    return !path.Equals("/SampleCollection", StringComparison.OrdinalIgnoreCase)
                           && login.CanSeeMenu(PagePermission.TasksAllocation);
                case "consignmenthistory" when login.UserRole == AppRole.JMDO:
                    return false;
                // A farmer's "Community near me" menu leads into the same community.
                case "community" when login.UserRole == AppRole.Farmer:
                    return true;
            }

            // The menu destination with this URL, or the closest one above it (/Lab/Consignments/{id}).
            var byHref = ShellNavigation.Candidates
                .Where(c => path.Equals(c.Href, StringComparison.OrdinalIgnoreCase)
                            || path.StartsWith(c.Href + "/", StringComparison.OrdinalIgnoreCase))
                .GroupBy(c => c.Href.Length)
                .OrderByDescending(g => g.Key)
                .FirstOrDefault();
            if (byHref is not null) return byHref.Any(c => ShellNavigation.IsAccessible(login, c));

            // Otherwise the page permission the route guard uses for it.
            var key = ShellNavigation.ResolvePermissionKey(first);
            var owners = ShellNavigation.Candidates
                .Where(c => c.PermissionKey.Equals(key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (owners.Count > 0) return owners.Any(c => ShellNavigation.IsAccessible(login, c));

            return Enum.TryParse<PagePermission>(key, ignoreCase: true, out var page) ? login.CanSeeMenu(page) : null;
        }
    }
}
