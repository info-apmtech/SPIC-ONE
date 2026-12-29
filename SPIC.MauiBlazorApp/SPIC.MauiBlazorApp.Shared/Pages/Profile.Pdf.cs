using Microsoft.AspNetCore.Components;
using SPIC.Core.DTOs;
using SPIC.MauiBlazorApp.Shared.Services;

namespace SPIC.MauiBlazorApp.Shared.Pages
{
    // Dealer "Download PDF": the same data the tabs show, rendered by api/Export/profile-pdf.
    public partial class Profile
    {
        [Inject] private FileDownloadService Downloads { get; set; } = default!;

        private bool _isDownloadingPdf;

        private IEnumerable<string> DealerBrands
        {
            get
            {
                if (_registration?.InSpic == true) yield return "SPIC Authorized Dealer";
                if (_registration?.InGreenStar == true) yield return "Greenstar Authorized Dealer";
            }
        }

        private async Task DownloadProfilePdfAsync()
        {
            if (_isDownloadingPdf) return;
            _isDownloadingPdf = true;
            try
            {
                if (_hasDealer && !_welfareApps.Any())
                    await LoadWelfareData();

                var code = _headerInfo?.DealerCode;
                var fileName = string.IsNullOrWhiteSpace(code)
                    ? "Dealer_Profile.pdf"
                    : $"Dealer_Profile_{string.Concat(code.Split(Path.GetInvalidFileNameChars()))}.pdf";

                await Downloads.PostAsync("api/Export/profile-pdf", BuildProfilePdf(), fileName);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Profile PDF download failed: {ex}");
                Toast.Error("The PDF could not be downloaded. Please try again.");
            }
            finally
            {
                _isDownloadingPdf = false;
            }
        }

        private ProfilePdfDto BuildProfilePdf()
        {
            var pdf = new ProfilePdfDto
            {
                DealerName = _headerInfo?.DealerName ?? "Dealer",
                Brands = DealerBrands.ToList()
            };

            if (!string.IsNullOrWhiteSpace(_headerInfo?.DealerCode)) pdf.HeaderLines.Add($"Dealer Code: {_headerInfo.DealerCode}");
            if (!string.IsNullOrWhiteSpace(_fmsId)) pdf.HeaderLines.Add($"FMS ID: {_fmsId}");
            pdf.HeaderLines.Add($"Profile Completion: {_headerInfo?.ProfileCompletion ?? 0}%");

            if (!_hasDealer) return pdf;

            pdf.Sections.Add(new ProfilePdfSection
            {
                Title = "Dealer Information",
                Fields =
                {
                    Field("State", _headerInfo?.State),
                    Field("Region", _headerInfo?.Region),
                    Field("District", _headerInfo?.District),
                    Field("HQ", _headerInfo?.HQ),
                    Field("Taluk", _registration?.Taluk),
                    Field("Firm Name", _registration?.FirmName),
                    Field("Address", _headerInfo?.Address),
                    Field("Pincode", _registration?.PinCode),
                    Field("Official Contact", _registration?.OfficialContactNumber),
                    Field("WhatsApp Number", _registration?.WhatsAppNumber),
                    Field("Alternative Number", _registration?.AlternativeNumber),
                    Field("Email", DealerDisplayEmail),
                    Field("Entity Type", _headerInfo?.EntityType),
                    Field("FMS ID", _fmsId),
                    Field("Brands", string.Join(", ", new[]
                    {
                        _registration?.InSpic == true ? "SPIC" : null,
                        _registration?.InGreenStar == true ? "Greenstar" : null
                    }.Where(b => b != null)))
                }
            });

            pdf.Sections.Add(Table("Proprietorship",
                new[] { "Name", "Father / Mother", "Gender", "Date of Birth", "Age", "Marital Status", "Qualification", "Phone", "Email", "Address" },
                _owners.Select(o => Row(o.Name, o.FatherName, o.Gender.ToString(), o.DOB.ToString("dd MMM yyyy"), GetAge(o.DOB).ToString(),
                    o.MaritalStatus.ToString(), o.EducationalQualification, o.PhoneNumber, o.Email, BuildOwnerAddress(o)))));

            var ownerNames = _owners.ToDictionary(o => o.Id, o => o.Name);
            pdf.Sections.Add(Table("Nominees",
                new[] { "Partner / Proprietor", "Nominee", "Relationship", "Date of Birth", "Age", "Marital Status", "Education" },
                _familyMembers.OrderBy(f => f.OwnershipPartnerId).Select(f => Row(
                    ownerNames.GetValueOrDefault(f.OwnershipPartnerId), f.FamilyMemberName, GetRelationshipName(f.RelationshipId),
                    f.DateOfBirth.ToString("dd MMM yyyy"), f.Age.ToString(), f.MaritalStatus?.ToString(), f.EducationalQualification))));

            pdf.Sections.Add(Table("Trade Experience",
                new[] { "Principal", "Experience (Years)", "Quantity (MT)", "Turnover (Rs.)" },
                _experiences.Select(e => Row(GetCompanyName(e.CompanyId), e.NoOfYears.ToString(),
                    FormatCurrency(e.Quantity), FormatCurrency(e.TurnOver)))));

            var turnoverHeaders = new List<string> { "Product" };
            turnoverHeaders.AddRange(Enumerable.Range(0, _turnoverFYIds.Count).Select(i => $"{GetTurnoverFYName(i)} (MT)"));
            turnoverHeaders.Add("Growth");
            foreach (var (title, urea) in new[] { ("Turnover - SPIC", true), ("Turnover - Green Star", false) })
            {
                var rows = _turnoverRows.Where(r => IsUreaProductName(r.ProductName) == urea).ToList();
                var cells = rows.Select(r => Row(new[] { r.ProductName }
                    .Concat(Enumerable.Range(0, _turnoverFYIds.Count).Select(i => QtyOrDash(r.Qty?[i])))
                    .Append(GrowthForRow(r)).ToArray())).ToList();
                if (rows.Count > 0)
                    cells.Add(Row(new[] { "Grand Total" }
                        .Concat(Enumerable.Range(0, _turnoverFYIds.Count).Select(i => QtyOrDash(TotalForIndex(i, rows))))
                        .Append(GrowthForTotal(rows)).ToArray()));
                pdf.Sections.Add(Table(title, turnoverHeaders, cells));
            }

            var movable = _registration?.AssetValue ?? 0;
            var immovable = _landAssets.Sum(l => l.PropertyValue) + _buildingAssets.Sum(b => b.PropertyValue);
            pdf.Sections.Add(new ProfilePdfSection
            {
                Title = "Assets",
                Fields =
                {
                    Field("Movable Assets (Rs.)", FormatCurrency(movable)),
                    Field($"Immovable Assets (Rs.) - Land {_landAssets.Count}, Buildings {_buildingAssets.Count}", FormatCurrency(immovable)),
                    Field("Total Assets (Rs.)", FormatCurrency(movable + immovable))
                }
            });

            pdf.Sections.Add(Table("Welfare Schemes",
                new[] { "Scheme", "Application No.", "Beneficiary", "Applied", "Status" },
                _welfareApps.Select(a => Row(a.SchemeName, a.ApplicationNumber, a.BeneficiaryName,
                    a.ApplicationDate.ToString("dd MMM yyyy"), WelfareStatus(a.Status).Label))));

            return pdf;
        }

        private static ProfilePdfField Field(string label, string? value) =>
            new() { Label = label, Value = string.IsNullOrWhiteSpace(value) ? "-" : value };

        private static List<string> Row(params string?[] cells) =>
            cells.Select(c => string.IsNullOrWhiteSpace(c) || c == "—" ? "-" : c).ToList();

        private static ProfilePdfSection Table(string title, IEnumerable<string> headers, IEnumerable<List<string>> rows)
        {
            var section = new ProfilePdfSection { Title = title, Rows = rows.ToList() };
            if (section.Rows.Count > 0) section.Headers = headers.ToList();
            else section.Fields.Add(new ProfilePdfField { Value = "No information available." });
            return section;
        }
    }
}
