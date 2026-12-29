namespace SPIC.Core.DTOs
{
    /// <summary>What the dealer Profile page shows, sent to the API to be rendered as a PDF.</summary>
    public class ProfilePdfDto
    {
        public string DealerName { get; set; } = string.Empty;
        public List<string> HeaderLines { get; set; } = new();
        public List<string> Brands { get; set; } = new();
        public List<ProfilePdfSection> Sections { get; set; } = new();
    }

    /// <summary>A titled block: label/value fields, a table, or both.</summary>
    public class ProfilePdfSection
    {
        public string Title { get; set; } = string.Empty;
        public List<ProfilePdfField> Fields { get; set; } = new();
        public List<string> Headers { get; set; } = new();
        public List<List<string>> Rows { get; set; } = new();
    }

    public class ProfilePdfField
    {
        public string Label { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }
}
