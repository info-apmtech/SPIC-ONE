using System;
using System.Collections.Generic;
using System.Text;

namespace SPIC.MauiBlazorApp.Shared.Services
{
    public class ExportColumn<T>
    {
        public string Header { get; set; } = "";
        public Func<T, string> ValueSelector { get; set; } = _ => "";

        /// <summary>
        /// When true the column is still exported (CSV/Excel/PDF/Print) but is left out of the
        /// auto-generated phone card in <c>SpicDataTable</c>. Defaults to false, so existing
        /// callers are unaffected. Columns whose Header is "S:No" are always skipped in cards
        /// because the card shows its own row number.
        /// </summary>
        public bool HideInCard { get; set; }

        /// <summary>
        /// Optional: for a money/number column, the raw numeric value behind <see cref="ValueSelector"/>'s
        /// formatted display text. When set, <c>SpicDataTable.ExportExcel</c> writes this column as a true
        /// numeric cell (with <see cref="NumberFormat"/> applied) instead of a text cell - so, e.g., a
        /// rupee amount stays numeric/sortable/summable in Excel rather than becoming a text string.
        /// Copy/CSV/PDF/Print are unaffected and keep using <see cref="ValueSelector"/>'s text. Null
        /// (the default) preserves the exact existing text-cell behaviour for every other caller.
        /// </summary>
        public Func<T, decimal?>? NumericSelector { get; set; }

        /// <summary>Excel number format applied when <see cref="NumericSelector"/> is set (e.g. an
        /// INR format). Ignored otherwise. Defaults to a plain thousands-separated 2-decimal format.</summary>
        public string NumberFormat { get; set; } = "#,##0.00";
    }
}
