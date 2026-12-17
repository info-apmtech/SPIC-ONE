# Brochure sub-category and per-language PDFs (short design)

Approved in chat 2026-12-17.

## Intent
Farmers and dealers should read a product brochure in their own language. The admin uploads one PDF
per language on the brochure form; the languages are a master list that admins can extend.

## Goals
- Brochure form: Brochure Subcategory (filtered by category, "+ Add new", "Manage subcategories").
- Brochure form: "Brochure PDFs by Language" card (choose language, upload PDF, list of versions with
  Replace / Remove / Make default, "X of N languages uploaded", warning when no default version).
- Languages in their own table `LibraryLanguages`, seeded: English (default), Hindi, Tamil, Telugu,
  Malayalam, Kannada, Marathi, Bengali. "+ Add language" (name + code) from the form.
- Brochure page: language buttons for the versions that exist; opens on the device's Help language
  when that version exists, otherwise the default version.

## Non-goals / anti-goals
- Do not break the existing single-PDF flow: `LibraryContent.DocumentPath/Name/Size` stay and always
  mirror the brochure's default version, so installed apps and old brochures keep working.
- No change to existing rows: a brochure with only `DocumentPath` is shown as its English (default)
  version (virtual, until someone uploads through the new card).
- No language management page (add only; deactivate later if needed).

## Approaches
1. **Separate tables (picked)**: `LibraryLanguages` master + `LibraryContentDocuments` (one row per
   brochure per language). Clean queries, unique (ContentId, LanguageId), easy to extend.
2. JSON column on `LibraryContent` like the layout fields: no migration of a table, but the user asked
   for a separate language table and JSON makes "which language is uploaded" hard to query.
3. Reuse `DocumentPath` with a language suffix in the file name: no schema, but fragile and unqueryable.

## Rules
- Writes (languages, versions) need the same rule as content writes (`CanManageAsync`).
- Reads follow the content: published for everyone, drafts for managers.
- First uploaded version becomes the default; the default cannot be removed while others exist.
- Removing the last version clears the mirror fields.
- Upload limits as today: PDF, 25 MB.
- Migration is additive; dry-run on local `spicone_dev` before prod (user runs prod deploys).
