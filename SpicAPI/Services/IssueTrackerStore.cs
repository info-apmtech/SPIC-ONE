using Spic.Infrastructure.Data;
using SPIC.Core.Entities;
using SPIC.Core.IssueTracker;

namespace SpicAPI.Services
{
    /// <summary>
    /// Saves an issue and its screenshots for both doors (public and signed-in). Screenshots live under
    /// ContentRoot/PrivateUploads/IssueTracker/{issueId}: NOT under Uploads, which generic file routes serve to
    /// any signed-in user. In Azure PrivateUploads is already a mounted share.
    /// </summary>
    public class IssueTrackerStore
    {
        private readonly AppDbContext _db;
        private readonly IWebHostEnvironment _env;

        public IssueTrackerStore(AppDbContext db, IWebHostEnvironment env)
        {
            _db = db;
            _env = env;
        }

        public sealed record Image(IFormFile File, string Extension, string ContentType);

        /// <summary>Checks count, size and the real file type of every screenshot.</summary>
        public static async Task<(List<Image> Images, string? Error)> ReadImagesAsync(IReadOnlyList<IFormFile>? files)
        {
            var images = new List<Image>();
            if (files is null) return (images, null);
            if (files.Count > IssueRules.MaxImages)
                return (images, $"You can attach up to {IssueRules.MaxImages} images.");

            var head = new byte[12];
            foreach (var file in files)
            {
                if (file.Length == 0 || file.Length > IssueRules.MaxImageBytes)
                    return (images, $"Each image must be {IssueRules.MaxImageBytes / (1024 * 1024)} MB or smaller.");
                await using var stream = file.OpenReadStream();
                var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false);
                if (IssueRules.ImageType(head.AsSpan(0, read)) is not { } type)
                    return (images, "Screenshots must be PNG, JPEG or WebP images.");
                images.Add(new Image(file, type.Extension, type.ContentType));
            }
            return (images, null);
        }

        private string Folder(int issueId) =>
            Path.Combine(_env.ContentRootPath, "PrivateUploads", "IssueTracker", issueId.ToString());

        public string PathOf(IssueAttachment attachment) =>
            Path.Combine(Folder(attachment.IssueTicketId), Path.GetFileName(attachment.StoredName));

        /// <summary>
        /// Inserts the issue, then writes its screenshots. The caller owns the transaction, so a failed file
        /// write leaves neither a row nor (best effort) a file behind.
        /// </summary>
        public async Task AddAsync(IssueTicket issue, List<Image> images)
        {
            issue.Status = IssueStatus.Open;
            issue.CreatedAtUtc = issue.UpdatedAtUtc = DateTime.UtcNow;
            _db.IssueTickets.Add(issue);
            await _db.SaveChangesAsync();
            if (images.Count == 0) return;

            var folder = Folder(issue.Id);
            try
            {
                Directory.CreateDirectory(folder);
                foreach (var image in images)
                {
                    var stored = Guid.NewGuid().ToString("N") + image.Extension;
                    await using (var target = File.Create(Path.Combine(folder, stored)))
                        await image.File.CopyToAsync(target);

                    var name = Path.GetFileName(image.File.FileName ?? "");
                    if (string.IsNullOrWhiteSpace(name)) name = "screenshot" + image.Extension;
                    issue.Attachments.Add(new IssueAttachment
                    {
                        FileName = name.Length > 200 ? name[^200..] : name,
                        StoredName = stored,
                        ContentType = image.ContentType,
                        Size = image.File.Length
                    });
                }
                await _db.SaveChangesAsync();
            }
            catch
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
                throw;
            }
        }
    }
}
