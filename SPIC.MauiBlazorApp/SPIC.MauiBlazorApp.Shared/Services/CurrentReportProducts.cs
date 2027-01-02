using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SPIC.MauiBlazorApp.Shared.Services
{
    // The products currently offered in the Subsidy Management report filters, one entry each.
    // The Product master name is shown; the IFMS name only when the Product master has none.
    // A product found in neither is not shown. No data is changed.
    // To offer another product, add its name to Listed.
    public static class CurrentReportProducts
    {
        // In the order they appear in the dropdown.
        private static readonly string[] Listed =
        {
            "urea", "impurea", "dap",
            "102626", "2020013", "1620013", "151515", "171717",
            "sspp", "sspg", "mop",
            "impdap", "imp102626", "imp2020013", "imp1620013", "impammsulphate"
        };

        // One choice stands for every record of that product, so its value holds all their keys.
        public static List<T> OnePerProduct<T>(
            IEnumerable<T> source,
            Func<T, string> getKey,
            Action<T, string> setKey,
            Func<T, string> getName,
            Action<T, string> setName)
        {
            var byProduct = source.ToLookup(item => Key(getName(item)));
            var result = new List<T>();

            foreach (var product in Listed)
            {
                var matches = byProduct[product]
                    .OrderBy(item => getKey(item).StartsWith("I:", StringComparison.OrdinalIgnoreCase)) // Product master first
                    .ThenBy(item => Spelling(getName(item)) != product)                               // then the plain name
                    .ThenBy(item => getName(item), StringComparer.Ordinal)
                    .ToList();
                if (matches.Count == 0) continue;

                var shown = matches[0];
                setName(shown, getName(shown).Replace(" (IFMS)", string.Empty));
                setKey(shown, string.Join("|", matches.Select(getKey)));
                result.Add(shown);
            }

            return result;
        }

        // Turns the selected dropdown values back into the individual product keys.
        public static List<string> Expand(IEnumerable<string> selected)
        {
            return selected.SelectMany(value => value.Split('|')).ToList();
        }

        private static string Spelling(string name)
        {
            var spelling = Regex.Replace((name ?? string.Empty).ToLowerInvariant(), @"\(\s*(ifms|\d+\s*kg)\s*\)", string.Empty);
            return Regex.Replace(spelling.Replace("imported", "imp"), @"[\s\-]", string.Empty);
        }

        // The Product and IFMS masters spell the same product differently.
        private static string Key(string name)
        {
            var key = Spelling(name);
            switch (key)
            {
                case "neemcoatedurea": return "urea";
                case "impneemcoatedurea": return "impurea";
                case "ssppowder":
                case "ssppowdered": return "sspp";
                case "sspgranules":
                case "sspgranular": return "sspg";
                case "imp20200": return "imp2020013";
                case "impammoniumsulphate": return "impammsulphate";
                default: return key;
            }
        }
    }
}
