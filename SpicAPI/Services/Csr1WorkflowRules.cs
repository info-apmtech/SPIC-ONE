using Humanizer;
using System;
using System.Collections.Generic;
using System.Linq;
using static Org.BouncyCastle.Crypto.Engines.SM2Engine;

namespace SpicAPI.Services
{
    public static class Csr1WorkflowRules
    {
        public static DateTime AllowedProgramMonth(DateTime date) =>
            new DateTime(date.Year, date.Month, 1).AddMonths(date.Day <= 26 ? 1 : 2);
        public static bool IsThreeLevelApplication(DateTime date) => date.Day > 26;
        // HQ: MDO / RMDO apply. State: SMDO applies.
        // AppRole names are MDO, RMD (RMDO) and SMD (SMDO); the long names are kept as aliases.
        public static bool CanApply(string role) =>
            role.Equals("MDO", StringComparison.OrdinalIgnoreCase) ||
            role.Equals("RMD", StringComparison.OrdinalIgnoreCase) ||
            role.Equals("RMDO", StringComparison.OrdinalIgnoreCase) ||
            role.Equals("SMD", StringComparison.OrdinalIgnoreCase) ||
            role.Equals("SMDO", StringComparison.OrdinalIgnoreCase);
        // Approval stages after validation, in order.
        // State: SMM -> MDAdmin -> MDHOD.  HQ: RM -> SMM -> MDAdmin -> MDHOD.
        public static (string From, string Role, string Label, string To)[] Chain(string scope) =>
            string.Equals(scope, "State", StringComparison.OrdinalIgnoreCase)
                ? new[]
                {
                    ("Validated", "SMM", "1st Approval", "Level1Approved"),
                    ("Level1Approved", "MDAdmin", "2nd Approval", "Level2Approved"),
                    ("Level2Approved", "MDHOD", "Final Approval", "Approved")
                }
                : new[]
                {
                    ("Validated", "RM", "1st Approval", "Level1Approved"),
                    ("Level1Approved", "SMM", "2nd Approval", "Level2Approved"),
                    ("Level2Approved", "MDAdmin", "3rd Approval", "Level3Approved"),
                    ("Level3Approved", "MDHOD", "Final Approval", "Approved")
                };

        // 1-based approval level that moves a record to the given status.
        public static int LevelOf(string nextStatus, string scope) =>
            Array.FindIndex(Chain(scope), x => x.To == nextStatus) + 1;

        public static string? NextStatus(bool three, string current, string role, string scope)
        {
            if (!three) return null;
            bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            // RMM is an alias of RM; CSMD-HOD is an alias of MDHOD.
            var actor = Eq(role, "RMM") ? "RM" : Eq(role, "CSMD-HOD") ? "MDHOD" : role;
            foreach (var stage in Chain(scope))
                if (Eq(current, stage.From))
                    return Eq(actor, stage.Role) ? stage.To : null;
            return null;
        }
    }
}
