using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SPIC.Core.DTOs;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// Server-side rendering of the generic data-table PDF export. Used to run inside
    /// the client (SpicDataTable.razor) with QuestPDF, but QuestPDF ships native
    /// libraries that Google Play rejects (16 KB page-size rule), so the PDF is built
    /// here and the app only downloads it.
    /// </summary>
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class ExportController : ControllerBase
    {
        private const int MaxRows = 20_000;
        private const int MaxColumns = 60;

        public sealed class TablePdfRequest
        {
            public string? Title { get; set; }
            public List<string> Headers { get; set; } = new();
            public List<List<string?>> Rows { get; set; } = new();
        }

        [HttpPost("profile-pdf")]
        [Produces("application/pdf")]
        public IActionResult ProfilePdf([FromBody] ProfilePdfDto request)
        {
            if (request.Sections.Sum(s => s.Rows.Count) > MaxRows
                || request.Sections.Any(s => s.Headers.Count > MaxColumns))
            {
                return BadRequest(new { message = "The profile is too large to export." });
            }

            QuestPDF.Settings.License = LicenseType.Community;

            var pdf = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4.Landscape());
                    page.Margin(1, Unit.Centimetre);
                    page.DefaultTextStyle(x => x.FontSize(9));

                    page.Header().PaddingBottom(8).BorderBottom(1).BorderColor(Colors.Grey.Lighten1).Column(col =>
                    {
                        col.Item().Text(request.DealerName).Bold().FontSize(16).FontColor("#1B5E20");
                        col.Item().Text(string.Join("   |   ", request.HeaderLines));
                        if (request.Brands.Count > 0)
                        {
                            col.Item().PaddingBottom(4).Text(string.Join("   |   ", request.Brands)).SemiBold();
                        }
                    });

                    page.Content().PaddingTop(8).Column(col =>
                    {
                        col.Spacing(12);
                        foreach (var section in request.Sections)
                        {
                            col.Item().Element(e => ProfileSection(e, section));
                        }
                    });

                    page.Footer().Row(row =>
                    {
                        row.RelativeItem().Text($"Generated on {DateTime.Now:dd MMM yyyy HH:mm}").FontSize(8);
                        row.AutoItem().Text(text =>
                        {
                            text.Span("Page ").FontSize(8);
                            text.CurrentPageNumber().FontSize(8);
                            text.Span(" of ").FontSize(8);
                            text.TotalPages().FontSize(8);
                        });
                    });
                });
            }).GeneratePdf();

            return File(pdf, "application/pdf", $"Dealer_Profile_{DateTime.Now:yyyyMMdd}.pdf");
        }

        private static void ProfileSection(IContainer container, ProfilePdfSection section)
        {
            container.Column(col =>
            {
                col.Spacing(4);
                col.Item().Text(section.Title).Bold().FontSize(11).FontColor("#1B5E20");

                // Fields are laid out three to a row.
                foreach (var line in section.Fields.Chunk(3))
                {
                    col.Item().Row(row =>
                    {
                        row.Spacing(12);
                        for (var i = 0; i < 3; i++)
                        {
                            var cell = row.RelativeItem();
                            if (i >= line.Length) continue;
                            var field = line[i];
                            cell.Column(c =>
                            {
                                c.Item().Text(field.Label).FontSize(8).FontColor(Colors.Grey.Darken1);
                                c.Item().Text(field.Value);
                            });
                        }
                    });
                }

                var columnCount = section.Headers.Count;
                if (columnCount == 0) return;

                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(cols =>
                    {
                        for (var i = 0; i < columnCount; i++) cols.RelativeColumn();
                    });

                    table.Header(header =>
                    {
                        foreach (var h in section.Headers)
                        {
                            header.Cell().Background(Colors.Grey.Lighten3).BorderBottom(1).Padding(3).Text(h).Bold().FontSize(8);
                        }
                    });

                    foreach (var row in section.Rows)
                    {
                        for (var c = 0; c < columnCount; c++)
                        {
                            table.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(3)
                                .Text(c < row.Count ? row[c] : string.Empty).FontSize(8);
                        }
                    }
                });
            });
        }

        [HttpPost("table-pdf")]
        [Produces("application/pdf")]
        public IActionResult TablePdf([FromBody] TablePdfRequest request)
        {
            if (request.Headers.Count == 0 || request.Headers.Count > MaxColumns)
            {
                return BadRequest(new { message = $"Between 1 and {MaxColumns} columns are required." });
            }

            if (request.Rows.Count > MaxRows)
            {
                return BadRequest(new { message = $"At most {MaxRows} rows can be exported to PDF." });
            }

            var title = string.IsNullOrWhiteSpace(request.Title) ? "Export" : request.Title.Trim();
            var columnCount = request.Headers.Count;

            QuestPDF.Settings.License = LicenseType.Community;

            var pdf = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4.Landscape());
                    page.Margin(1, Unit.Centimetre);
                    page.DefaultTextStyle(x => x.FontSize(9));

                    page.Header().Row(row =>
                    {
                        row.RelativeItem().Text(title).SemiBold().FontSize(16);
                        row.ConstantItem(140).AlignRight().Text(DateTime.Now.ToString("dd MMM yyyy HH:mm")).FontSize(8).FontColor(Colors.Grey.Darken1);
                    });

                    page.Content().PaddingTop(8).Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            for (var i = 0; i < columnCount; i++) cols.RelativeColumn();
                        });

                        table.Header(header =>
                        {
                            foreach (var h in request.Headers)
                            {
                                header.Cell().Background(Colors.Grey.Lighten3).BorderBottom(1)
                                    .Padding(4).Text(h ?? string.Empty).Bold();
                            }
                        });

                        foreach (var row in request.Rows)
                        {
                            for (var c = 0; c < columnCount; c++)
                            {
                                var value = c < row.Count ? row[c] : null;
                                table.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2)
                                    .PaddingVertical(3).PaddingHorizontal(4).Text(value ?? string.Empty);
                            }
                        }
                    });

                    page.Footer().AlignCenter().Text(text =>
                    {
                        text.Span("Page ");
                        text.CurrentPageNumber();
                        text.Span(" of ");
                        text.TotalPages();
                    });
                });
            }).GeneratePdf();

            var fileName = string.Join("_", title.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            return File(pdf, "application/pdf", $"{fileName}_{DateTime.Now:yyyyMMdd}.pdf");
        }
    }
}
