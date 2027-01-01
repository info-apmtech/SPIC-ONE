using System;
using System.Linq;

namespace SPIC.Core.Entities
{
    /// <summary>The fixed values of DealerCreditLimitSales.SdwaProductGroup.</summary>
    public static class SdwaProductGroups
    {
        public static readonly string[] All = { "Urea", "DAP", "MOP", "NPK", "Others", "SSP", "Specialty Product" };

        /// <summary>Groups whose quantities make up the welfare scheme summary total.</summary>
        public static readonly string[] SummaryQuantity = { "Urea", "DAP", "NPK", "SSP", "MOP" };

        /// <summary>The group whose gross amount is the welfare scheme summary turnover.</summary>
        public const string SpecialtyProduct = "Specialty Product";

        /// <summary>The listed spelling of <paramref name="value"/>, or null when it is not one of the values.</summary>
        public static string? Match(string? value)
        {
            var key = Key(value);
            return All.FirstOrDefault(x => Key(x) == key);
        }

        // Spaces, case and the "Speciality" spelling do not matter in an uploaded file.
        private static string Key(string? value) => (value ?? string.Empty)
            .Replace(" ", "")
            .ToUpperInvariant()
            .Replace("SPECIALITY", "SPECIALTY");
    }
}
