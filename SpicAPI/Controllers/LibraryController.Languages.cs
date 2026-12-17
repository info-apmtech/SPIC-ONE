using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.DTOs;
using SPIC.Core.Entities;
using System.Text.RegularExpressions;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// Brochure languages (V47): the language master (LibraryLanguages) and one PDF per brochure per
    /// language (LibraryContentDocuments).
    ///
    /// Compatibility with the single-PDF flow:
    ///   * LibraryContent.DocumentPath / DocumentName / DocumentSize always mirror the brochure's
    ///     default version, so screens and installed app versions that only know one PDF keep working.
    ///   * A brochure that only has DocumentPath (created before V47) is returned as one legacy version
    ///     in the default language. The first write through these endpoints turns it into a real row,
    ///     so the old PDF is never lost.
    ///   * The old POST {id}/document endpoint replaces the default version's file (see StoreFileAsync).
    /// </summary>
    public partial class LibraryController
    {
        private const int MaxLanguageNameLength = 60;
        private static readonly Regex LanguageCodePattern = new("^[a-z0-9-]{2,10}$", RegexOptions.Compiled);

        // =====================================================================
        //  Language master
        // =====================================================================

        // GET /api/Library/languages?includeInactive=
        [HttpGet("languages")]
        public async Task<IActionResult> GetLanguages([FromQuery] bool includeInactive = false)
        {
            if (includeInactive && !await CanManageAsync()) includeInactive = false;

            var rows = await _db.LibraryLanguages
                .AsNoTracking()
                .Where(l => includeInactive || l.IsActive)
                .OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
                .ToListAsync();

            return Ok(rows.Select(MapLanguage).ToList());
        }

        // POST /api/Library/languages
        [HttpPost("languages")]
        public async Task<IActionResult> CreateLanguage([FromBody] LibraryLanguageCreateDto? payload)
        {
            if (!await CanManageAsync()) return Forbidden("You are not authorized to add Digital Library languages.");
            if (payload is null) return BadRequest(new { Success = false, Message = "Language details are required." });

            var name = string.Join(' ', (payload.Name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (name.Length == 0) return BadRequest(new { Success = false, Message = "Language name is required." });
            if (name.Length > MaxLanguageNameLength)
                return BadRequest(new { Success = false, Message = $"Language name must be {MaxLanguageNameLength} characters or less." });

            var code = (payload.Code ?? "").Trim().ToLowerInvariant();
            if (!LanguageCodePattern.IsMatch(code))
                return BadRequest(new { Success = false, Message = "Language code must be 2 to 10 letters, digits or \"-\" (for example \"or\")." });

            var nameLower = name.ToLower();
            var clash = await _db.LibraryLanguages
                .AsNoTracking()
                .Where(l => l.Code == code || l.Name.ToLower() == nameLower)
                .Select(l => new { l.Name, l.Code })
                .FirstOrDefaultAsync();
            if (clash is not null)
            {
                return Conflict(new
                {
                    Success = false,
                    Message = clash.Code == code
                        ? $"The code \"{code}\" is already used by {clash.Name}."
                        : $"A language named \"{clash.Name}\" already exists."
                });
            }

            var now = DateTime.Now;
            var entity = new LibraryLanguage
            {
                Code = code,
                Name = name,
                SortOrder = (await _db.LibraryLanguages.MaxAsync(l => (int?)l.SortOrder) ?? 0) + 1,
                IsActive = true,
                IsDefault = false,
                CreatedBy = CurrentUserName,
                CreatedAt = now,
                UpdatedBy = CurrentUserName,
                UpdatedAt = now
            };
            _db.LibraryLanguages.Add(entity);

            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                // Two managers adding the same code at the same moment: the unique index wins.
                _logger.LogWarning(ex, "Library language insert failed for {Code}", code);
                return Conflict(new { Success = false, Message = $"The code \"{code}\" already exists." });
            }

            return Ok(MapLanguage(entity));
        }

        // =====================================================================
        //  Brochure versions
        // =====================================================================

        // POST /api/Library/{id}/documents/{languageId}   (multipart "file"; adds or replaces that language)
        [HttpPost("{id:int}/documents/{languageId:int}")]
        [RequestSizeLimit(MaxDocumentBytes + (1024 * 1024))]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxDocumentBytes + (1024 * 1024))]
        public async Task<IActionResult> UploadDocumentVersion(int id, int languageId, IFormFile? file)
        {
            if (!await CanManageAsync()) return Forbidden();

            if (file == null || file.Length == 0)
                return BadRequest(new { Success = false, Message = "No file uploaded." });

            var (content, error) = await LoadBrochureAsync(id);
            if (content is null) return error!;

            var language = await _db.LibraryLanguages.AsNoTracking().FirstOrDefaultAsync(l => l.Id == languageId && l.IsActive);
            if (language is null)
                return BadRequest(new { Success = false, Message = "Choose a language from the list." });

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!DocumentExtensions.Contains(ext))
                return BadRequest(new { Success = false, Message = "Only PDF files are allowed." });
            if (file.Length > MaxDocumentBytes)
                return BadRequest(new { Success = false, Message = $"File must be {MaxDocumentBytes / (1024 * 1024)} MB or less." });

            var rows = await LoadVersionRowsAsync(id);

            // A pre-V47 brochure: its single PDF becomes the default-language row first, unless this
            // upload is for that same language, in which case it simply replaces the old PDF.
            var defaultLanguageId = await DefaultLanguageIdAsync();
            string? replacedLegacyPath = null;
            if (rows.Count == 0 && !string.IsNullOrWhiteSpace(content.DocumentPath))
            {
                if (languageId == defaultLanguageId) replacedLegacyPath = content.DocumentPath;
                else rows.Add(MaterializeLegacy(content, defaultLanguageId));
            }

            var folder = Path.Combine(_env.ContentRootPath, "Uploads", "Library", id.ToString());
            Directory.CreateDirectory(folder);
            var storedName = $"doc_{language.Code}_{DateTime.Now:yyyyMMddHHmmssfff}{ext}";
            await using (var stream = new FileStream(Path.Combine(folder, storedName), FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }
            var relativePath = $"Library/{id}/{storedName}";

            var now = DateTime.Now;
            var existing = rows.FirstOrDefault(r => r.LanguageId == languageId);
            string? replacedPath = replacedLegacyPath;
            if (existing is not null)
            {
                replacedPath = existing.FilePath;
                existing.FilePath = relativePath;
                existing.FileName = StoredFileName(file.FileName);
                existing.FileSize = file.Length;
                existing.UpdatedBy = CurrentUserName;
                existing.UpdatedAt = now;
            }
            else
            {
                var row = new LibraryContentDocument
                {
                    ContentId = id,
                    LanguageId = languageId,
                    FilePath = relativePath,
                    FileName = StoredFileName(file.FileName),
                    FileSize = file.Length,
                    IsDefault = !rows.Any(),
                    CreatedBy = CurrentUserName,
                    CreatedAt = now,
                    UpdatedBy = CurrentUserName,
                    UpdatedAt = now
                };
                _db.LibraryContentDocuments.Add(row);
                rows.Add(row);
            }

            SyncDocumentMirror(content, rows);
            try
            {
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException ex)
            {
                // Someone else saved a version of this brochure at the same moment (unique ContentId +
                // LanguageId): keep their change, drop this upload's file and ask for a reload.
                _logger.LogWarning(ex, "Brochure version save failed for content {Id}, language {LanguageId}", id, languageId);
                DeletePrevious(relativePath, "");
                return Conflict(new { Success = false, Message = "Someone else changed this brochure's PDFs at the same time. Reload the page and try again." });
            }

            if (replacedPath is not null && !rows.Any(r => string.Equals(r.FilePath, replacedPath, StringComparison.OrdinalIgnoreCase)))
                DeletePrevious(replacedPath, relativePath);

            return Ok(await BuildVersionsAsync(content));
        }

        // PATCH /api/Library/{id}/documents/{languageId}/default
        [HttpPatch("{id:int}/documents/{languageId:int}/default")]
        public async Task<IActionResult> SetDefaultDocument(int id, int languageId)
        {
            if (!await CanManageAsync()) return Forbidden();

            var (content, error) = await LoadBrochureAsync(id);
            if (content is null) return error!;

            var rows = await LoadVersionRowsWithLegacyAsync(content);
            var target = rows.FirstOrDefault(r => r.LanguageId == languageId);
            if (target is null)
                return NotFound(new { Success = false, Message = "That language version is not uploaded." });

            foreach (var row in rows)
            {
                var isDefault = row == target;
                if (row.IsDefault == isDefault) continue;
                row.IsDefault = isDefault;
                row.UpdatedBy = CurrentUserName;
                row.UpdatedAt = DateTime.Now;
            }

            SyncDocumentMirror(content, rows);
            await _db.SaveChangesAsync();
            return Ok(await BuildVersionsAsync(content));
        }

        // DELETE /api/Library/{id}/documents/{languageId}
        [HttpDelete("{id:int}/documents/{languageId:int}")]
        public async Task<IActionResult> DeleteDocumentVersion(int id, int languageId)
        {
            if (!await CanManageAsync()) return Forbidden();

            var (content, error) = await LoadBrochureAsync(id);
            if (content is null) return error!;

            var rows = await LoadVersionRowsWithLegacyAsync(content);
            var target = rows.FirstOrDefault(r => r.LanguageId == languageId);
            if (target is null)
                return NotFound(new { Success = false, Message = "That language version is not uploaded." });

            if (target.IsDefault && rows.Count > 1)
                return Conflict(new { Success = false, Message = "This is the default version. Make another language the default first, then remove it." });

            rows.Remove(target);
            if (_db.Entry(target).State == EntityState.Added) _db.Entry(target).State = EntityState.Detached;
            else _db.LibraryContentDocuments.Remove(target);

            SyncDocumentMirror(content, rows);
            await _db.SaveChangesAsync();

            if (!rows.Any(r => string.Equals(r.FilePath, target.FilePath, StringComparison.OrdinalIgnoreCase)))
                DeletePrevious(target.FilePath, "");

            return Ok(await BuildVersionsAsync(content));
        }

        // =====================================================================
        //  Helpers
        // =====================================================================

        private async Task<(LibraryContent? Content, IActionResult? Error)> LoadBrochureAsync(int id)
        {
            var content = await _db.LibraryContents.FirstOrDefaultAsync(c => c.Id == id && !c.IsDeleted);
            if (content is null)
                return (null, NotFound(new { Success = false, Message = "Library content not found." }));
            if (content.Kind != LibraryContentKind.Brochure)
                return (null, BadRequest(new { Success = false, Message = "Language versions are only for brochures." }));
            return (content, null);
        }

        private Task<List<LibraryContentDocument>> LoadVersionRowsAsync(int contentId) =>
            _db.LibraryContentDocuments.Where(d => d.ContentId == contentId).ToListAsync();

        /// <summary>The version rows, with a pre-V47 single PDF turned into the default-language row.</summary>
        private async Task<List<LibraryContentDocument>> LoadVersionRowsWithLegacyAsync(LibraryContent content)
        {
            var rows = await LoadVersionRowsAsync(content.Id);
            if (rows.Count == 0 && !string.IsNullOrWhiteSpace(content.DocumentPath))
                rows.Add(MaterializeLegacy(content, await DefaultLanguageIdAsync()));
            return rows;
        }

        private LibraryContentDocument MaterializeLegacy(LibraryContent content, int defaultLanguageId)
        {
            var now = DateTime.Now;
            var row = new LibraryContentDocument
            {
                ContentId = content.Id,
                LanguageId = defaultLanguageId,
                FilePath = content.DocumentPath!,
                FileName = StoredFileName(string.IsNullOrWhiteSpace(content.DocumentName) ? Path.GetFileName(content.DocumentPath!) : content.DocumentName!),
                FileSize = content.DocumentSize ?? 0,
                IsDefault = true,
                CreatedBy = CurrentUserName,
                CreatedAt = now,
                UpdatedBy = CurrentUserName,
                UpdatedAt = now
            };
            _db.LibraryContentDocuments.Add(row);
            return row;
        }

        private async Task<int> DefaultLanguageIdAsync() =>
            await _db.LibraryLanguages.AsNoTracking()
                .OrderByDescending(l => l.IsDefault).ThenBy(l => l.SortOrder)
                .Select(l => l.Id)
                .FirstOrDefaultAsync();

        /// <summary>Copies the default version into the single-PDF fields (cleared when there is none).</summary>
        private void SyncDocumentMirror(LibraryContent content, List<LibraryContentDocument> rows)
        {
            var def = rows.FirstOrDefault(r => r.IsDefault);
            if (def is null && rows.Count > 0)
            {
                def = rows[0];
                def.IsDefault = true;
            }

            content.DocumentPath = def?.FilePath;
            content.DocumentName = def?.FileName;
            content.DocumentSize = def?.FileSize;
            content.UpdatedBy = CurrentUserName;
            content.UpdatedAt = DateTime.Now;
        }

        /// <summary>Default version first, then language order; a pre-V47 single PDF as one legacy version.</summary>
        private async Task<List<LibraryDocumentVersionDto>> BuildVersionsAsync(LibraryContent content)
        {
            var rows = await _db.LibraryContentDocuments
                .AsNoTracking()
                .Where(d => d.ContentId == content.Id)
                .Include(d => d.Language)
                .ToListAsync();

            if (rows.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(content.DocumentPath)) return new List<LibraryDocumentVersionDto>();

                var lang = await _db.LibraryLanguages.AsNoTracking()
                    .OrderByDescending(l => l.IsDefault).ThenBy(l => l.SortOrder)
                    .FirstOrDefaultAsync();
                return new List<LibraryDocumentVersionDto>
                {
                    new()
                    {
                        Id = 0,
                        LanguageId = lang?.Id ?? 0,
                        LanguageCode = lang?.Code ?? "en",
                        LanguageName = lang?.Name ?? "English",
                        Path = content.DocumentPath!,
                        FileName = string.IsNullOrWhiteSpace(content.DocumentName) ? Path.GetFileName(content.DocumentPath!) : content.DocumentName!,
                        Size = content.DocumentSize ?? 0,
                        IsDefault = true,
                        IsLegacy = true
                    }
                };
            }

            return rows
                .OrderByDescending(r => r.IsDefault)
                .ThenBy(r => r.Language?.SortOrder ?? int.MaxValue)
                .ThenBy(r => r.Language?.Name)
                .Select(r => new LibraryDocumentVersionDto
                {
                    Id = r.Id,
                    LanguageId = r.LanguageId,
                    LanguageCode = r.Language?.Code ?? "",
                    LanguageName = r.Language?.Name ?? "",
                    Path = r.FilePath,
                    FileName = r.FileName,
                    Size = r.FileSize,
                    IsDefault = r.IsDefault,
                    IsLegacy = false
                })
                .ToList();
        }

        /// <summary>The old single-PDF upload on a brochure with versions: the default version takes the new file.</summary>
        private async Task SyncDefaultRowFromLegacyUploadAsync(LibraryContent content)
        {
            if (content.Kind != LibraryContentKind.Brochure || string.IsNullOrWhiteSpace(content.DocumentPath)) return;

            var rows = await LoadVersionRowsAsync(content.Id);
            if (rows.Count == 0) return; // still a single-PDF brochure: nothing to keep in step

            var def = rows.FirstOrDefault(r => r.IsDefault) ?? rows[0];
            def.IsDefault = true;
            def.FilePath = content.DocumentPath!;
            def.FileName = content.DocumentName ?? Path.GetFileName(content.DocumentPath!);
            def.FileSize = content.DocumentSize ?? 0;
            def.UpdatedBy = CurrentUserName;
            def.UpdatedAt = DateTime.Now;
        }

        /// <summary>The original file name, cut to the 260-character column while keeping the extension.</summary>
        private static string StoredFileName(string? name)
        {
            var clean = Path.GetFileName(name ?? "");
            if (clean.Length == 0) clean = "brochure.pdf";
            if (clean.Length <= 260) return clean;
            var ext = Path.GetExtension(clean);
            if (ext.Length > 10) ext = "";
            return clean[..(260 - ext.Length)] + ext;
        }

        private static LibraryLanguageDto MapLanguage(LibraryLanguage l) => new()
        {
            Id = l.Id,
            Code = l.Code,
            Name = l.Name,
            SortOrder = l.SortOrder,
            IsActive = l.IsActive,
            IsDefault = l.IsDefault
        };
    }
}
