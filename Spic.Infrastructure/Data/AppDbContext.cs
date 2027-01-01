using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading.Tasks;
using static SPIC.Core.Entities.EmployeeRegistration;


namespace Spic.Infrastructure.Data
{
    public class AppDbContext : IdentityDbContext<UserInfo>
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
        {
        }
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            builder.Entity<UserInfo>().ToTable("AppUsers");
            builder.Entity<IdentityRole>().ToTable("AppRoles"); // optional, rename roles too
            builder.Entity<IdentityUserRole<string>>().ToTable("AppUserRoles");
            builder.Entity<IdentityUserClaim<string>>().ToTable("AppUserClaims");
            builder.Entity<IdentityUserLogin<string>>().ToTable("AppUserLogins");
            builder.Entity<IdentityRoleClaim<string>>().ToTable("AppRoleClaims");
            builder.Entity<IdentityUserToken<string>>().ToTable("AppUserTokens");

            // restrict delete on Designation
            builder.Entity<UserInfo>()
                .HasOne(u => u.Designation)
                .WithMany()
                .HasForeignKey(u => u.DesignationId)
                .OnDelete(DeleteBehavior.Restrict);

            // Every upload and report reads WholesalerStocks one sale period at a time.
            builder.Entity<WholesalerStock>()
                .HasIndex(x => new { x.PeriodTo, x.PeriodFrom });

            // Seed LyingWithMaster
            var staticDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            builder.Entity<LyingWithMaster>().HasData(
                new LyingWithMaster { Id = 1, Name = "Retailer", IsActive = true, CreatedAt = staticDate, UpdatedAt = staticDate, UpdatedBy = "System" },
                new LyingWithMaster { Id = 2, Name = "Wholesaler", IsActive = true, CreatedAt = staticDate, UpdatedAt = staticDate, UpdatedBy = "System" },
                new LyingWithMaster { Id = 3, Name = "Rake Point", IsActive = true, CreatedAt = staticDate, UpdatedAt = staticDate, UpdatedBy = "System" },
                new LyingWithMaster { Id = 4, Name = "Warehouse", IsActive = true, CreatedAt = staticDate, UpdatedAt = staticDate, UpdatedBy = "System" }
            );

            // Guest House physical room allocation. The no-double-allocation overlap rule
            // (same physical RoomNumber cannot be shared by two active stays) is enforced by
            // a PostgreSQL EXCLUDE constraint on (GuestHouseRoomId, RoomNumber, date range)
            // that must be created with the required migration + btree_gist extension.
            // EF cannot express EXCLUDE constraints, so at runtime the invariant is also
            // re-verified inside a serializable transaction before allocation rows are saved.
            builder.Entity<GuestHouseRoomAllocation>(entity =>
            {
                entity.HasKey(a => a.Id);

                entity.HasOne(a => a.GuestHouseBooking)
                    .WithMany(b => b.RoomAllocations)
                    .HasForeignKey(a => a.GuestHouseBookingId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(a => a.GuestHouseRoom)
                    .WithMany(r => r.Allocations)
                    .HasForeignKey(a => a.GuestHouseRoomId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(a => a.GuestHouse)
                    .WithMany()
                    .HasForeignKey(a => a.GuestHouseId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.Property(a => a.RoomNumber).IsRequired().HasMaxLength(50);
                entity.HasIndex(a => a.GuestHouseBookingId);
                entity.HasIndex(a => new { a.GuestHouseRoomId, a.RoomNumber });
            });

            // Once-only Guest House WhatsApp notifications. The unique index is the atomic claim that
            // stops a duplicate callback / concurrent request from sending the same message twice.
            builder.Entity<GuestHouseWhatsAppNotification>(entity =>
            {
                entity.HasKey(n => n.Id);
                entity.HasOne(n => n.GuestHouseBooking)
                    .WithMany()
                    .HasForeignKey(n => n.GuestHouseBookingId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.Property(n => n.TemplateName).HasMaxLength(100);
                entity.Property(n => n.Recipient).HasMaxLength(40);
                entity.Property(n => n.MessageId).HasMaxLength(200);
                entity.Property(n => n.ErrorMessage).HasMaxLength(1000);
                entity.HasIndex(n => new { n.GuestHouseBookingId, n.NotificationType }).IsUnique();
                // SDWA Welfare Scheme notifications share this table (WelfareApplicationId set, GuestHouseBookingId NULL).
                // NULLs are distinct in the unique index above, so Welfare rows never collide with Guest House rows, and the
                // Guest House once-per-booking key is untouched. The Welfare key is one message per application, type,
                // submission/rejection cycle and recipient number.
                entity.HasOne(n => n.WelfareApplication)
                    .WithMany()
                    .HasForeignKey(n => n.WelfareApplicationId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.Property(n => n.RecipientUserId).HasMaxLength(450);
                entity.HasIndex(n => new { n.WelfareApplicationId, n.NotificationType, n.CycleNo, n.Recipient })
                    .IsUnique()
                    .HasFilter("\"WelfareApplicationId\" IS NOT NULL");
                entity.ToTable(t => t.HasCheckConstraint(
                    "CK_GuestHouseWhatsAppNotifications_ExactlyOneModule",
                    "(\"GuestHouseBookingId\" IS NOT NULL AND \"WelfareApplicationId\" IS NULL) OR (\"GuestHouseBookingId\" IS NULL AND \"WelfareApplicationId\" IS NOT NULL)"));
            });

            builder.Entity<GuestHouseWhatsAppConsent>(entity =>
            {
                entity.HasIndex(e => e.GuestHouseBookingId).IsUnique();
                entity.Property(e => e.ConsentSource).HasMaxLength(64);
                entity.HasOne(e => e.GuestHouseBooking)
                    .WithOne()
                    .HasForeignKey<GuestHouseWhatsAppConsent>(e => e.GuestHouseBookingId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<GuestHouseRoomType>(entity =>
            {
                entity.HasKey(rt => rt.Id);
                entity.Property(rt => rt.Name).IsRequired().HasMaxLength(150);
                entity.HasIndex(rt => rt.Name);
            });
            builder.Entity<GuestHouseRoomTypeImage>(entity =>
            {
                entity.ToTable("GuestHouseRoomTypeImages");
                entity.HasKey(i => i.Id);
                entity.HasOne(i => i.RoomType)
                    .WithMany(rt => rt.Images)
                    .HasForeignKey(i => i.GuestHouseRoomTypeId)
                    .OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<GuestHouseRoom>(entity =>
            {
                entity.HasOne(r => r.RoomTypeMaster)
                    .WithMany(rt => rt.Rooms)
                    .HasForeignKey(r => r.RoomTypeId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // ---------------------------------------------------------------- Digital Library
            builder.Entity<LibraryContent>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.Kind, x.Status });
                entity.HasIndex(x => x.PublishedAt);
            });

            builder.Entity<LibraryConversation>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.UserId, x.UpdatedAt });
                entity.HasMany(x => x.Messages)
                    .WithOne(m => m.Conversation)
                    .HasForeignKey(m => m.ConversationId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<LibraryMessage>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.ConversationId);
            });

            // Category master (V5r). Unique per Kind ignoring case: the stored generated column
            // NormalizedName = lower(Name) carries the unique index (the API also checks in code).
          
            builder.Entity<LibraryCategory>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Name).IsRequired().HasMaxLength(150);
                entity.Property<string>("NormalizedName")
                    .HasMaxLength(150)
                    .HasComputedColumnSql("lower(\"Name\")", stored: true);
                // Main category: prevent duplicate category names.
                entity.HasIndex("Kind", "NormalizedName")
                    .IsUnique()
                    .HasFilter("\"ParentCategoryId\" IS NULL");
                // Sub-category: prevent duplicates within the same parent.
                entity.HasIndex("Kind", "ParentCategoryId", "NormalizedName")
                    .IsUnique()
                    .HasFilter("\"ParentCategoryId\" IS NOT NULL");
                entity.HasIndex(x => x.ParentCategoryId);
                entity.HasOne(x => x.ParentCategory)
                    .WithMany()
                    .HasForeignKey(x => x.ParentCategoryId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // Brochure languages (V47): language master + one PDF per brochure per language.
            builder.Entity<LibraryLanguage>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Code).IsRequired().HasMaxLength(10);
                entity.Property(x => x.Name).IsRequired().HasMaxLength(60);
                entity.HasIndex(x => x.Code).IsUnique();

                var seededAt = new DateTime(2026, 12, 17);
                entity.HasData(
                    new LibraryLanguage { Id = 1, Code = "en", Name = "English", SortOrder = 1, IsActive = true, IsDefault = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 2, Code = "hi", Name = "Hindi", SortOrder = 2, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 3, Code = "ta", Name = "Tamil", SortOrder = 3, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 4, Code = "te", Name = "Telugu", SortOrder = 4, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 5, Code = "ml", Name = "Malayalam", SortOrder = 5, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 6, Code = "kn", Name = "Kannada", SortOrder = 6, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 7, Code = "mr", Name = "Marathi", SortOrder = 7, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt },
                    new LibraryLanguage { Id = 8, Code = "bn", Name = "Bengali", SortOrder = 8, IsActive = true, CreatedBy = "system", CreatedAt = seededAt, UpdatedBy = "system", UpdatedAt = seededAt });
            });

            builder.Entity<LibraryContentDocument>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.Property(x => x.FilePath).IsRequired().HasMaxLength(500);
                entity.Property(x => x.FileName).IsRequired().HasMaxLength(260);
                entity.HasIndex(x => new { x.ContentId, x.LanguageId }).IsUnique();
                entity.HasIndex(x => x.LanguageId);
                entity.HasOne(x => x.Content)
                    .WithMany()
                    .HasForeignKey(x => x.ContentId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.Language)
                    .WithMany()
                    .HasForeignKey(x => x.LanguageId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // ---------------------------------------------------------------- SAS sample collection
            builder.Entity<SasFarmer>(entity =>
            {
                entity.HasKey(x => x.Id);
                // Mobile must be unique among active farmers - the controller already rejects a
                // duplicate on create/update, but that check alone can't stop two concurrent
                // requests from both passing it before either commits. The filtered index is the
                // actual guarantee; soft-deleted rows (IsDeleted) are excluded so a freed number
                // can be reused by a new farmer.
                entity.HasIndex(x => x.Mobile).IsUnique().HasFilter("\"IsDeleted\" = false");
                entity.HasIndex(x => x.Name);
                entity.HasIndex(x => x.UserId);
            });

            builder.Entity<SampleCollection>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.Code).IsUnique();
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.CollectedByUserId);
                entity.HasIndex(x => x.CollectionDate);
                entity.Property(x => x.TotalAmount).HasColumnType("numeric(12,2)");
                entity.HasOne(x => x.Consignment)
                    .WithMany(c => c.Collections)
                    .HasForeignKey(x => x.ConsignmentId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasMany(x => x.Items)
                    .WithOne(i => i.Collection)
                    .HasForeignKey(i => i.CollectionId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Payments)
                    .WithOne(p => p.Collection)
                    .HasForeignKey(p => p.CollectionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            // ---------------------------------------------------------- JMDO task allocation
            builder.Entity<JmdoTaskAllocation>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.SubmittedByUserId);
                entity.HasIndex(x => x.AllocationDate);
                entity.HasIndex(x => x.Status);
                // MDO/RM review queues and team reports (AllocationRequestReview, MdoReports) always
                // scope by the submitter's HQ - was an unindexed full scan.
                entity.HasIndex(x => x.HeadquarterId);
                entity.HasMany(x => x.Dealers)
                    .WithOne(d => d.Allocation)
                    .HasForeignKey(d => d.AllocationId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Programs)
                    .WithOne(p => p.Allocation)
                    .HasForeignKey(p => p.AllocationId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.UnavailableDays)
                    .WithOne(u => u.Allocation)
                    .HasForeignKey(u => u.AllocationId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<JmdoTaskAllocationUnavailableDay>(entity =>
            {
                entity.HasIndex(x => new { x.AllocationId, x.Day }).IsUnique();
                entity.HasOne(x => x.UnavailabilityReason)
                    .WithMany()
                    .HasForeignKey(x => x.UnavailabilityReasonId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            builder.Entity<JmdoTaskAllocationDealer>(entity =>
            {
                // DealerInsightService/TaskDetail resolve against this column directly - was
                // unindexed. Real FK (unlike the legacy SubDealerId snapshot field) because this one
                // is meant to reference a live DealerRegistration row; SetNull rather than Cascade so
                // deleting a dealer master never deletes historical allocation/visit records.
                entity.HasIndex(x => x.DealerRegistrationId);
                entity.HasOne<DealerRegistration>()
                    .WithMany()
                    .HasForeignKey(x => x.DealerRegistrationId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            builder.Entity<JmdoDealerVisitPostponeRequest>(entity =>
            {
                entity.HasOne(x => x.DealerRow)
                    .WithMany()
                    .HasForeignKey(x => x.DealerRowId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(x => x.RequestedByUserId);
                // Belt-and-suspenders against two near-simultaneous requests for the same dealer
                // row - the app-level check in the create endpoint is the primary guard, this is
                // the race-proof backstop.
                entity.HasIndex(x => x.DealerRowId)
                    .HasFilter("\"Status\" = 0")
                    .IsUnique();
            });

            // JMDO Attendance and Tracking: one attendance row per (UserId, Date); a session is a
            // continuous GPS tracking window within a day's attendance; a point is one GPS fix
            // within a session. Tracking sessions/points are not written yet (next step), but the
            // relationships are configured now so the model is complete.
            builder.Entity<JMDOAttendance>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.UserId, x.Date }).IsUnique();
                entity.HasMany(x => x.TrackingSessions)
                    .WithOne(s => s.Attendance)
                    .HasForeignKey(s => s.AttendanceId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<JMDOTrackingSession>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.AttendanceId);
                entity.HasIndex(x => x.UserId);
                // DB-level backstop: only one Active session per user, no matter how many requests
                // race to create one (JmdoTaskAllocationController.GetOrCreateTaskTrackingSessionAsync
                // and JMDOTrackingController.Start both catch the unique-violation and re-query).
                entity.HasIndex(x => x.UserId)
                    .HasFilter("\"Status\" = 0")
                    .IsUnique();
                entity.HasMany(x => x.Points)
                    .WithOne(p => p.TrackingSession)
                    .HasForeignKey(p => p.TrackingSessionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<JMDOTrackingPoint>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.TrackingSessionId);
            });

            // One row = "this task instance currently depends on this tracking session" - see
            // JmdoTaskTrackingLink's own doc comment. (AllocationId, TaskKey) disambiguates
            // recurring weekly task keys (spcm/soilsample/posliquidation) from each other.
            builder.Entity<JmdoTaskTrackingLink>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.AllocationId, x.TaskKey }).IsUnique();
                entity.HasIndex(x => x.TrackingSessionId);
                entity.HasOne(x => x.TrackingSession)
                    .WithMany()
                    .HasForeignKey(x => x.TrackingSessionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<JmdoTaskAllocationProgram>(entity =>
            {
                entity.Property(x => x.Budget).HasColumnType("numeric(12,2)");
            });

            // MDO -> JMDO yearly targets. The unique index keeps a save an update, never a duplicate
            // row for the same (JMDO, financial year).
            builder.Entity<JmdoYearlyTarget>(entity =>
            {
                entity.ToTable("JmdoYearlyTargets");
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.EmployeeLoginId, x.FinancialYearStart }).IsUnique();
            });

            builder.Entity<SampleItem>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.CollectionId);
                entity.HasIndex(x => x.FarmerId);
                entity.Property(x => x.Amount).HasColumnType("numeric(12,2)");
                entity.HasOne(x => x.Farmer)
                    .WithMany()
                    .HasForeignKey(x => x.FarmerId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Results)
                    .WithOne(r => r.SampleItem)
                    .HasForeignKey(r => r.SampleItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<SamplePayment>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.CollectionId);
                entity.HasIndex(x => x.Status);
                entity.Property(x => x.Amount).HasColumnType("numeric(12,2)");
            });

            builder.Entity<SampleConsignment>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.Code).IsUnique();
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.DispatchedAt);
                entity.Property(x => x.PackageWeightKg).HasColumnType("numeric(8,2)");
                entity.HasMany(x => x.Photos)
                    .WithOne(p => p.Consignment)
                    .HasForeignKey(p => p.ConsignmentId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ConsignmentPhoto>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.ConsignmentId);
            });

            builder.Entity<SasStatusEvent>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.CollectionId);
                entity.HasIndex(x => x.ConsignmentId);
            });

            // Help Desk translation review (docs/superpowers/specs/2026-11-16-help-desk-design.md §6.9)
            builder.Entity<HelpReviewItem>(entity =>
            {
                entity.HasIndex(x => new { x.Module, x.SectionId, x.Language });
                entity.HasIndex(x => x.Language);
                entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            });

            // Help centre "Was this guide helpful?" (docs/superpowers/specs/2026-11-16-help-centre-redesign-design.md §6.7)
            builder.Entity<HelpFeedback>(entity =>
            {
                entity.HasIndex(x => new { x.UserId, x.Module, x.SectionId, x.Day }).IsUnique();
                entity.HasIndex(x => x.Day);
            });

            // Publicity Material Tracking (docs/publicity-tracking-plan.md)
            builder.Entity<PublicityRequest>(entity =>
            {
                entity.HasIndex(x => x.IndentNo).IsUnique();
                entity.HasIndex(x => x.HeadquarterId);
                entity.HasIndex(x => x.CreatedByUserId);
                entity.HasIndex(x => x.Status);
                entity.HasOne(x => x.MaterialType).WithMany().HasForeignKey(x => x.MaterialTypeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Items).WithOne(i => i.Request).HasForeignKey(i => i.RequestId).OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Dispatches).WithOne(d => d.Request).HasForeignKey(d => d.RequestId).OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Events).WithOne(e => e.Request).HasForeignKey(e => e.RequestId).OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Locations).WithOne(l => l.Request).HasForeignKey(l => l.RequestId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<PublicityRequestItem>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.RequestId);
                entity.HasIndex(x => x.ProductId);
            });
            // Region/HQ "All" dropdown ticket (2026-12-16 redesign): every authorized Headquarter a
            // multi-location request was raised for - one row per (RequestId, HeadquarterId), never a
            // duplicate of the same HQ for the same request.
            builder.Entity<PublicityRequestLocation>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.RequestId, x.HeadquarterId }).IsUnique();
                entity.HasIndex(x => x.HeadquarterId);
            });
            builder.Entity<PublicityDispatch>(entity =>
            {
                entity.HasIndex(x => x.DispatchNo).IsUnique();
                entity.HasIndex(x => x.SourceRequestId);
                entity.HasIndex(x => x.SourceHqId);
                entity.HasOne(x => x.DeliveryAddress).WithMany().HasForeignKey(x => x.DeliveryAddressId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Acknowledgement).WithOne(a => a.Dispatch)
                    .HasForeignKey<PublicityAcknowledgement>(a => a.DispatchId).OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Items).WithOne(i => i.Dispatch).HasForeignKey(i => i.DispatchId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<PublicityDispatchItem>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.DispatchId);
                entity.HasIndex(x => x.RequestItemId);
            });
            builder.Entity<PublicityAcknowledgement>(entity => entity.HasIndex(x => x.DispatchId).IsUnique());
            builder.Entity<PublicityFile>(entity =>
            {
                entity.HasIndex(x => x.RequestId);
                entity.HasIndex(x => x.RequestItemId);
            });
            builder.Entity<PublicityEvent>(entity => entity.HasIndex(x => x.RequestId));
            // One current finalization per Region - re-finalizing (ApproveRegion/ConfirmZeroRegion)
            // overwrites it rather than appending, see PublicityRegionFinalization's own doc comment.
            builder.Entity<PublicityRegionFinalization>(entity => entity.HasIndex(x => new { x.StateId, x.RegionId }).IsUnique());
            builder.Entity<PublicityNotification>(entity =>
            {
                entity.HasIndex(x => x.TargetUserId);
                entity.HasIndex(x => new { x.TargetRole, x.TargetHqId });
            });
            builder.Entity<PublicityDeliveryAddress>(entity => entity.HasIndex(x => x.IsActive));

            // Pannai Seithi (docs/pannai-seithi-audit.md) - new tables only.
            builder.Entity<PannaiPlan>(entity =>
            {
                entity.Property(x => x.Price).HasPrecision(12, 2);
                entity.HasIndex(x => new { x.FyStartYear, x.Years }).IsUnique();
            });
            builder.Entity<PannaiReceiptStock>(entity =>
            {
                entity.HasIndex(x => x.StockNo).IsUnique();
                entity.HasIndex(x => new { x.ReceiptCode, x.ReceiptFrom });
                entity.HasOne(x => x.Plan).WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<PannaiAllocation>(entity =>
            {
                entity.HasIndex(x => x.AllocationNo).IsUnique();
                entity.HasIndex(x => x.ParentId);
                entity.HasIndex(x => x.ToUserId);
                entity.HasIndex(x => new { x.Level, x.StateId, x.RegionId });
                entity.HasOne(x => x.Stock).WithMany().HasForeignKey(x => x.StockId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<PannaiRegionProposal>(entity =>
            {
                entity.HasIndex(x => x.StateAllocationId).IsUnique();
                entity.HasOne(x => x.StateAllocation).WithMany().HasForeignKey(x => x.StateAllocationId).OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.ProposalId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<PannaiRegionProposalLine>(entity => entity.HasIndex(x => new { x.ProposalId, x.RegionId }).IsUnique());
            builder.Entity<PannaiSubmission>(entity =>
            {
                entity.HasIndex(x => x.SubmissionNo).IsUnique();
                entity.HasIndex(x => x.AllocationId);
                entity.HasIndex(x => new { x.RegionId, x.Status });
                entity.Property(x => x.CollectionAmount).HasPrecision(12, 2);
                entity.HasOne(x => x.Allocation).WithMany().HasForeignKey(x => x.AllocationId).OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Files).WithOne().HasForeignKey(f => f.SubmissionId).OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<PannaiFile>(entity =>
            {
                entity.HasIndex(x => x.SubmissionId);
                entity.HasIndex(x => new { x.AllocationId, x.ReceiptNo });
                entity.HasOne(x => x.Allocation).WithMany().HasForeignKey(x => x.AllocationId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<PannaiRegistrationCounter>(entity => entity.HasKey(x => new { x.FyStartYear, x.RegionId }));
            builder.Entity<PannaiSubscriber>(entity => entity.HasIndex(x => x.Mobile));
            builder.Entity<PannaiSubscription>(entity =>
            {
                entity.HasIndex(x => x.RegistrationNo).IsUnique();
                // A given submission can never register the same physical receipt twice - a real DB
                // constraint, not just the application-level check in Review's Verify branch.
                entity.HasIndex(x => new { x.SubmissionId, x.ReceiptNo }).IsUnique();
                entity.HasIndex(x => x.SubscriberId);
                entity.HasIndex(x => new { x.RegionId, x.EntryStatus });
                entity.HasOne(x => x.Submission).WithMany().HasForeignKey(x => x.SubmissionId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Plan).WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Subscriber).WithMany().HasForeignKey(x => x.SubscriberId).OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<PannaiReceiptException>(entity =>
            {
                entity.HasIndex(x => x.SubmissionId);
                // At most one OPEN (not Cancelled) exception per receipt number per submission; a
                // cancelled one does not block a fresh exception being raised later for the same number.
                entity.HasIndex(x => new { x.SubmissionId, x.ReceiptNo })
                    .IsUnique()
                    .HasFilter("\"Status\" <> 5");
                entity.HasOne(x => x.Submission).WithMany().HasForeignKey(x => x.SubmissionId).OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Attempts).WithOne(a => a.Exception).HasForeignKey(a => a.ExceptionId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<PannaiReceiptResendAttempt>(entity =>
            {
                entity.HasIndex(x => new { x.ExceptionId, x.AttemptNo }).IsUnique();
                entity.HasIndex(x => x.ResendGroupId);
                entity.HasOne(x => x.ProofFile).WithMany().HasForeignKey(x => x.ProofFileId).OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<PannaiIssue>(entity => entity.HasIndex(x => x.IssueMonth).IsUnique());
            builder.Entity<PannaiDispatchBatch>(entity =>
            {
                entity.HasIndex(x => new { x.IssueId, x.RegionId }).IsUnique();
                entity.HasOne(x => x.Issue).WithMany().HasForeignKey(x => x.IssueId).OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<PannaiDispatchExclusion>(entity => entity.HasIndex(x => new { x.BatchId, x.SubscriptionId }).IsUnique());
            builder.Entity<PannaiDispatchLabel>(entity =>
            {
                entity.HasIndex(x => new { x.IssueId, x.SubscriptionId }).IsUnique();
                entity.HasIndex(x => x.BatchId);
                entity.HasOne(x => x.Subscription).WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
            });

            // Issue Tracker (docs/issue-tracker.md).
            builder.Entity<IssueTicket>(entity =>
            {
                entity.Property(x => x.Module).HasMaxLength(100);
                entity.Property(x => x.Description).HasMaxLength(2000);
                entity.Property(x => x.ReporterName).HasMaxLength(100);
                entity.Property(x => x.ReporterPhone).HasMaxLength(20);
                entity.Property(x => x.ReporterEmail).HasMaxLength(256);
                entity.Property(x => x.ReporterUserId).HasMaxLength(450);
                entity.HasIndex(x => new { x.Status, x.CreatedAtUtc });
                entity.HasIndex(x => new { x.ReporterUserId, x.CreatedAtUtc });
                entity.HasMany(x => x.Attachments).WithOne().HasForeignKey(x => x.IssueTicketId).OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.History).WithOne().HasForeignKey(x => x.IssueTicketId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<IssueAttachment>(entity =>
            {
                entity.Property(x => x.FileName).HasMaxLength(200);
                entity.Property(x => x.StoredName).HasMaxLength(64);
                entity.Property(x => x.ContentType).HasMaxLength(50);
            });
            builder.Entity<IssueHistory>(entity =>
            {
                entity.Property(x => x.Remark).HasMaxLength(1000);
                entity.Property(x => x.ByUserId).HasMaxLength(450);
                entity.Property(x => x.ByName).HasMaxLength(256);
            });
            builder.Entity<IssueOtpChallenge>(entity =>
            {
                entity.Property(x => x.Phone).HasMaxLength(10);
                entity.Property(x => x.CodeHash).HasMaxLength(64);
                entity.Property(x => x.RequestIp).HasMaxLength(64);
                entity.HasIndex(x => new { x.Phone, x.CreatedAtUtc });
                entity.HasIndex(x => new { x.RequestIp, x.CreatedAtUtc });
                entity.HasIndex(x => x.CreatedAtUtc);
            });
            builder.Entity<IssueCaptchaUse>(entity =>
            {
                entity.HasKey(x => x.Nonce);
                entity.Property(x => x.Nonce).HasMaxLength(32);
                entity.HasIndex(x => x.ExpiresAtUtc);
            });

            // Farmer Portal (docs/farmer-portal.md): OTP challenges and the farmer's own profile.
            builder.Entity<FarmerOtpChallenge>(entity =>
            {
                entity.Property(x => x.Phone).HasMaxLength(10);
                entity.Property(x => x.CodeHash).HasMaxLength(64);
                entity.Property(x => x.RequestIp).HasMaxLength(64);
                entity.HasIndex(x => new { x.Phone, x.CreatedAtUtc });
                entity.HasIndex(x => new { x.RequestIp, x.CreatedAtUtc });
                entity.HasIndex(x => x.CreatedAtUtc);
            });
            builder.Entity<FarmerProfile>(entity =>
            {
                entity.HasIndex(x => x.UserId).IsUnique();
                entity.HasIndex(x => x.DistrictId);
                entity.Property(x => x.UserId).HasMaxLength(450);
                entity.Property(x => x.Name).HasMaxLength(100);
                entity.Property(x => x.Email).HasMaxLength(256);
                entity.Property(x => x.Phone).HasMaxLength(10);
                entity.Property(x => x.Village).HasMaxLength(100);
                entity.Property(x => x.Taluk).HasMaxLength(100);
                entity.Property(x => x.PinCode).HasMaxLength(6);
                entity.Property(x => x.PrimaryCrops).HasMaxLength(700);
                entity.Property(x => x.LandAcres).HasColumnType("numeric(10,2)");
                entity.Property(x => x.IrrigationType).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.PreferredLanguage).HasMaxLength(5);
                entity.Property(x => x.PrivacyVersion).HasMaxLength(20);
            });
            // Farmer portal Task 2: call-back requests (farmer -> one of their SPIC staff).
            builder.Entity<FarmerContactRequest>(entity =>
            {
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.Property(x => x.StaffUserId).HasMaxLength(450);
                entity.Property(x => x.StaffRole).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.Topic).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.Message).HasMaxLength(500);
                entity.Property(x => x.PreferredTime).HasMaxLength(40);
                entity.Property(x => x.StaffNote).HasMaxLength(500);
                entity.HasIndex(x => new { x.FarmerUserId, x.CreatedAtUtc });
                entity.HasIndex(x => new { x.StaffUserId, x.Status, x.CreatedAtUtc });
            });
            // Farmer portal Task 4: fertilizer recommendation (seed: FertilizerAdviceSeed, sources on every row).
            builder.Entity<FertilizerCropNorm>(entity =>
            {
                entity.Property(x => x.Crop).HasMaxLength(60);
                entity.Property(x => x.Variant).HasMaxLength(120);
                entity.Property(x => x.SoilType).HasMaxLength(40);
                entity.Property(x => x.N).HasColumnType("numeric(10,2)");
                entity.Property(x => x.P2O5).HasColumnType("numeric(10,2)");
                entity.Property(x => x.K2O).HasColumnType("numeric(10,2)");
                entity.Property(x => x.Spacing).HasMaxLength(40);
                entity.Property(x => x.Notes).HasMaxLength(1000);
                entity.Property(x => x.Source).HasMaxLength(300);
                entity.Property(x => x.SourceUrl).HasMaxLength(500);
                entity.HasIndex(x => new { x.Crop, x.SortOrder });
                entity.HasMany(x => x.Splits).WithOne(x => x.Norm!).HasForeignKey(x => x.NormId).OnDelete(DeleteBehavior.Cascade);
                entity.HasData(FertilizerAdviceSeed.Norms);
            });
            builder.Entity<FertilizerNormSplit>(entity =>
            {
                entity.Property(x => x.Stage).HasMaxLength(80);
                entity.Property(x => x.N).HasColumnType("numeric(10,2)");
                entity.Property(x => x.P2O5).HasColumnType("numeric(10,2)");
                entity.Property(x => x.K2O).HasColumnType("numeric(10,2)");
                entity.HasIndex(x => new { x.NormId, x.Seq }).IsUnique();
                entity.HasData(FertilizerAdviceSeed.Splits);
            });
            builder.Entity<CropSoilTip>(entity =>
            {
                entity.Property(x => x.Crop).HasMaxLength(60);
                entity.Property(x => x.SoilType).HasMaxLength(40);
                entity.Property(x => x.Category).HasMaxLength(20);
                entity.Property(x => x.Text).HasMaxLength(600);
                entity.Property(x => x.Source).HasMaxLength(300);
                entity.Property(x => x.SourceUrl).HasMaxLength(500);
                entity.Property(x => x.PhMin).HasColumnType("numeric(4,1)");
                entity.Property(x => x.PhMax).HasColumnType("numeric(4,1)");
                entity.HasIndex(x => new { x.Crop, x.SoilType });
                entity.HasData(FertilizerAdviceSeed.Tips);
            });
            builder.Entity<FertilizerRecommendationRun>(entity =>
            {
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.Property(x => x.Crop).HasMaxLength(60);
                entity.Property(x => x.Variant).HasMaxLength(120);
                entity.Property(x => x.SoilType).HasMaxLength(40);
                entity.Property(x => x.AreaAcres).HasColumnType("numeric(10,2)");
                entity.Property(x => x.SoilN).HasColumnType("numeric(10,2)");
                entity.Property(x => x.SoilP).HasColumnType("numeric(10,2)");
                entity.Property(x => x.SoilK).HasColumnType("numeric(10,2)");
                entity.Property(x => x.SoilPh).HasColumnType("numeric(4,1)");
                entity.Property(x => x.NStatus).HasMaxLength(10);
                entity.Property(x => x.PStatus).HasMaxLength(10);
                entity.Property(x => x.KStatus).HasMaxLength(10);
                entity.Property(x => x.PhBand).HasMaxLength(20);
                entity.Property(x => x.NeedNKgPerAcre).HasColumnType("numeric(10,2)");
                entity.Property(x => x.NeedPKgPerAcre).HasColumnType("numeric(10,2)");
                entity.Property(x => x.NeedKKgPerAcre).HasColumnType("numeric(10,2)");
                entity.Property(x => x.Summary).HasMaxLength(500);
                entity.HasIndex(x => new { x.FarmerUserId, x.CreatedAtUtc });
            });

            // Farmer portal Task 5: SPIC AI for farmers (docs/farmer-portal.md). Own tables, UTC times.
            builder.Entity<FarmerChatConversation>(entity =>
            {
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.Property(x => x.Title).HasMaxLength(80);
                entity.HasIndex(x => new { x.FarmerUserId, x.UpdatedAtUtc });
                entity.HasMany(x => x.Messages)
                    .WithOne(m => m.Conversation)
                    .HasForeignKey(m => m.ConversationId)
                    .OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<FarmerChatMessage>(entity =>
            {
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.Property(x => x.Role).HasMaxLength(16);
                entity.Property(x => x.Provider).HasMaxLength(20);
                entity.Property(x => x.Language).HasMaxLength(8);
                entity.HasIndex(x => new { x.ConversationId, x.Id });
                // The daily cap: questions of one farmer since IST midnight.
                entity.HasIndex(x => new { x.FarmerUserId, x.Role, x.CreatedAtUtc });
            });
            // Task 5 fix round 1: the shared daily AI budget across all farmers.
            builder.Entity<FarmerAiUsage>(entity =>
            {
                entity.Property(x => x.Kind).HasMaxLength(20);
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.HasIndex(x => new { x.CreatedAtUtc, x.Kind });
            });
            // Farmer portal Task 6: the leaf-photo check (docs/farmer-portal.md). UTC times, soft delete.
            builder.Entity<LeafDiagnosis>(entity =>
            {
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.Property(x => x.Crop).HasMaxLength(40);
                entity.Property(x => x.LeafAgeHint).HasMaxLength(10);
                entity.Property(x => x.ImagePath).HasMaxLength(200);
                entity.Property(x => x.Provider).HasMaxLength(10);
                entity.Property(x => x.BasicReason).HasMaxLength(20);
                entity.Property(x => x.Condition).HasMaxLength(30);
                entity.Property(x => x.TopNutrient).HasMaxLength(4);
                // History and the daily cap: one farmer's checks since IST midnight.
                entity.HasIndex(x => new { x.FarmerUserId, x.CreatedAtUtc });
            });
            builder.Entity<NutrientCorrective>(entity =>
            {
                entity.Property(x => x.Nutrient).HasMaxLength(4);
                entity.Property(x => x.Crop).HasMaxLength(40);
                entity.Property(x => x.Product).HasMaxLength(120);
                entity.Property(x => x.Method).HasMaxLength(10);
                entity.Property(x => x.Dose).HasMaxLength(200);
                entity.Property(x => x.Note).HasMaxLength(400);
                entity.Property(x => x.Source).HasMaxLength(300);
                entity.Property(x => x.SourceUrl).HasMaxLength(500);
                entity.HasIndex(x => new { x.Nutrient, x.Crop });
                entity.HasData(NutrientCorrectiveSeed.Rows);
            });
            // Farmer portal Task 7: the harvest yield forecast (seed: CropYieldNormSeed, sources on every row).
            builder.Entity<CropYieldNorm>(entity =>
            {
                entity.Property(x => x.Crop).HasMaxLength(40);
                entity.Property(x => x.IrrigationClass).HasMaxLength(10);
                entity.Property(x => x.TypicalTPerHa).HasColumnType("numeric(8,2)");
                entity.Property(x => x.LowTPerHa).HasColumnType("numeric(8,2)");
                entity.Property(x => x.HighTPerHa).HasColumnType("numeric(8,2)");
                entity.Property(x => x.StateAverageTPerHa).HasColumnType("numeric(8,2)");
                entity.Property(x => x.YieldResponseFactor).HasColumnType("numeric(4,2)");
                entity.Property(x => x.Product).HasMaxLength(40);
                entity.Property(x => x.Unit).HasMaxLength(4);
                entity.Property(x => x.Notes).HasMaxLength(500);
                entity.Property(x => x.Source).HasMaxLength(500);
                entity.Property(x => x.SourceUrl).HasMaxLength(500);
                entity.HasIndex(x => new { x.Crop, x.IrrigationClass }).IsUnique();
                entity.HasData(CropYieldNormSeed.Rows);
            });
            builder.Entity<YieldPrediction>(entity =>
            {
                entity.Property(x => x.FarmerUserId).HasMaxLength(450);
                entity.Property(x => x.Crop).HasMaxLength(40);
                entity.Property(x => x.Method).HasMaxLength(20);
                entity.Property(x => x.IrrigationClass).HasMaxLength(10);
                entity.Property(x => x.AreaAcres).HasColumnType("numeric(10,2)");
                entity.Property(x => x.Ndvi).HasColumnType("numeric(4,2)");
                entity.Property(x => x.NdviSource).HasMaxLength(10);
                entity.Property(x => x.ExpectedT).HasColumnType("numeric(10,2)");
                entity.Property(x => x.LowT).HasColumnType("numeric(10,2)");
                entity.Property(x => x.HighT).HasColumnType("numeric(10,2)");
                entity.Property(x => x.ConfidenceLabel).HasMaxLength(30);
                // History: one farmer's forecasts, newest first.
                entity.HasIndex(x => new { x.FarmerUserId, x.CreatedAtUtc });
            });

            builder.Entity<SampleLabResult>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.SampleItemId);
            });

            builder.Entity<SasSampleCharge>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.SampleType, x.Category }).IsUnique();
                entity.Property(x => x.AmountPerSample).HasColumnType("numeric(12,2)");
                entity.HasData(
                    new SasSampleCharge { Id = 1, SampleType = SampleType.Soil, Category = SamplePaidCategory.Farmer, AmountPerSample = 100m, NoOfTests = 1, IsActive = true },
                    new SasSampleCharge { Id = 2, SampleType = SampleType.Water, Category = SamplePaidCategory.Farmer, AmountPerSample = 100m, NoOfTests = 1, IsActive = true },
                    new SasSampleCharge { Id = 3, SampleType = SampleType.SoilAndWater, Category = SamplePaidCategory.Farmer, AmountPerSample = 150m, NoOfTests = 2, IsActive = true },
                    new SasSampleCharge { Id = 4, SampleType = SampleType.Soil, Category = SamplePaidCategory.Ngo, AmountPerSample = 150m, NoOfTests = 1, IsActive = true },
                    new SasSampleCharge { Id = 5, SampleType = SampleType.Water, Category = SamplePaidCategory.Ngo, AmountPerSample = 150m, NoOfTests = 1, IsActive = true },
                    new SasSampleCharge { Id = 6, SampleType = SampleType.SoilAndWater, Category = SamplePaidCategory.Ngo, AmountPerSample = 200m, NoOfTests = 2, IsActive = true });
            });

            builder.Entity<SasCourier>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasData(
                    new SasCourier { Id = 1, Name = "Professional Courier", TrackingUrlTemplate = "https://www.tpcindia.com/Tracking2014.aspx?id={0}", IsActive = true },
                    new SasCourier { Id = 2, Name = "Blue Dart Express", TrackingUrlTemplate = "https://www.bluedart.com/tracking?awb={0}", IsActive = true },
                    new SasCourier { Id = 3, Name = "DTDC", TrackingUrlTemplate = "https://www.dtdc.in/tracking.asp?awb={0}", IsActive = true },
                    new SasCourier { Id = 4, Name = "India Post", TrackingUrlTemplate = "https://www.indiapost.gov.in/_layouts/15/DOP.Portal.Tracking/TrackConsignment.aspx", IsActive = true });
            });

            // ---- Lab portal (version 2) ----
            builder.Entity<SampleBatch>(entity =>
            {
                entity.HasIndex(x => x.Code).IsUnique();
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.AssignedToUserId);
                entity.HasIndex(x => x.BatchDate);
                entity.HasMany(x => x.Consignments)
                    .WithOne(c => c.Batch)
                    .HasForeignKey(c => c.BatchId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasMany(x => x.Documents)
                    .WithOne(d => d.Batch)
                    .HasForeignKey(d => d.BatchId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Activities)
                    .WithOne(a => a.Batch)
                    .HasForeignKey(a => a.BatchId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Reports)
                    .WithOne(r => r.Batch)
                    .HasForeignKey(r => r.BatchId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasIndex(x => x.ReportCode).IsUnique();
            });

            builder.Entity<LabParameter>(entity =>
            {
                entity.HasIndex(x => x.Code).IsUnique();
                entity.HasIndex(x => new { x.AppliesTo, x.SortOrder });
                entity.Property(x => x.RangeMin).HasColumnType("numeric(12,4)");
                entity.Property(x => x.RangeMax).HasColumnType("numeric(12,4)");
                entity.Property(x => x.ModerateFrom).HasColumnType("numeric(12,4)");
                entity.HasData(
                    new LabParameter { Id = 1, Code = "S-PH", Name = "pH", Unit = "-", NormalRange = "6.5 - 7.5", RangeMin = 6.5m, RangeMax = 7.5m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Soil, SortOrder = 1, IsActive = true, LowLabel = "Acidic", NormalLabel = "Neutral", HighLabel = "Alkaline", LowHint = "Apply lime to correct soil acidity", NormalHint = "Suitable for crop growth", HighHint = "Apply gypsum to reduce alkalinity", RecommendationGroup = "General" },
                    new LabParameter { Id = 2, Code = "S-EC", Name = "EC", Unit = "dS/m", NormalRange = "0 - 1.0", RangeMin = 0m, RangeMax = 1.0m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Soil, SortOrder = 2, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "Saline", LowHint = "No salinity issue", NormalHint = "No salinity issue", HighHint = "Improve drainage and leach salts", RecommendationGroup = "General" },
                    new LabParameter { Id = 3, Code = "S-OC", Name = "Organic Carbon", Unit = "%", NormalRange = "0.5 - 0.75", RangeMin = 0.5m, RangeMax = 0.75m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Soil, SortOrder = 3, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Add organic manure / compost", NormalHint = "Maintain organic matter", HighHint = "Organic matter is high; no addition needed", RecommendationGroup = "Organic" },
                    new LabParameter { Id = 4, Code = "S-N", Name = "Nitrogen", Unit = "kg/ha", NormalRange = "280 - 560", RangeMin = 280m, RangeMax = 560m, ModerateFrom = null, ReportingLimit = "1", AppliesTo = SampleType.Soil, SortOrder = 4, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply nitrogen fertilizer", NormalHint = "Maintain standard nitrogen dosage", HighHint = "Reduce nitrogen-based fertilizer", RecommendationGroup = "Fertilizer" },
                    new LabParameter { Id = 5, Code = "S-P", Name = "Phosphorus", Unit = "kg/ha", NormalRange = "22 - 56", RangeMin = 22m, RangeMax = 56m, ModerateFrom = null, ReportingLimit = "1", AppliesTo = SampleType.Soil, SortOrder = 5, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply phosphorus fertilizer", NormalHint = "Maintain standard phosphorus dosage", HighHint = "Reduce phosphorus-based fertilizer", RecommendationGroup = "Fertilizer" },
                    new LabParameter { Id = 6, Code = "S-K", Name = "Potassium", Unit = "kg/ha", NormalRange = "110 - 280", RangeMin = 110m, RangeMax = 280m, ModerateFrom = null, ReportingLimit = "1", AppliesTo = SampleType.Soil, SortOrder = 6, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply potassium fertilizer", NormalHint = "Maintain standard potassium dosage", HighHint = "Reduce potassium-based fertilizer", RecommendationGroup = "Fertilizer" },
                    new LabParameter { Id = 7, Code = "S-ZN", Name = "Zinc", Unit = "ppm", NormalRange = "0.6 - 1.2", RangeMin = 0.6m, RangeMax = 1.2m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Soil, SortOrder = 7, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply zinc micronutrient", NormalHint = "Zinc is adequate", HighHint = "Avoid further zinc application", RecommendationGroup = "Micronutrient" },
                    new LabParameter { Id = 8, Code = "S-FE", Name = "Iron", Unit = "ppm", NormalRange = "4.5 - 9.0", RangeMin = 4.5m, RangeMax = 9.0m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Soil, SortOrder = 8, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply iron micronutrient (ferrous sulphate)", NormalHint = "Iron is adequate", HighHint = "Avoid further iron application", RecommendationGroup = "Micronutrient" },
                    new LabParameter { Id = 9, Code = "S-MN", Name = "Manganese", Unit = "ppm", NormalRange = "2.0 - 4.0", RangeMin = 2.0m, RangeMax = 4.0m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Soil, SortOrder = 9, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply manganese micronutrient", NormalHint = "Manganese is adequate", HighHint = "Avoid further manganese application", RecommendationGroup = "Micronutrient" },
                    new LabParameter { Id = 10, Code = "S-CU", Name = "Copper", Unit = "ppm", NormalRange = "0.2 - 0.5", RangeMin = 0.2m, RangeMax = 0.5m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Soil, SortOrder = 10, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply copper micronutrient", NormalHint = "Copper is adequate", HighHint = "Avoid further copper application", RecommendationGroup = "Micronutrient" },
                    new LabParameter { Id = 11, Code = "S-B", Name = "Boron", Unit = "ppm", NormalRange = "0.5 - 1.0", RangeMin = 0.5m, RangeMax = 1.0m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Soil, SortOrder = 11, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply borax", NormalHint = "Boron is adequate", HighHint = "Avoid further boron application", RecommendationGroup = "Micronutrient" },
                    new LabParameter { Id = 12, Code = "S-S", Name = "Sulphur", Unit = "ppm", NormalRange = "10 - 20", RangeMin = 10m, RangeMax = 20m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Soil, SortOrder = 12, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Apply sulphur (gypsum)", NormalHint = "Sulphur is adequate", HighHint = "Avoid further sulphur application", RecommendationGroup = "Fertilizer" },
                    new LabParameter { Id = 13, Code = "W-PH", Name = "pH", Unit = "-", NormalRange = "6.5 - 8.5", RangeMin = 6.5m, RangeMax = 8.5m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 1, IsActive = true, LowLabel = "Acidic", NormalLabel = "Neutral", HighLabel = "Alkaline", LowHint = "Water is acidic; neutralise before use", NormalHint = "Suitable for irrigation", HighHint = "Water is alkaline; treat before use", RecommendationGroup = "General" },
                    new LabParameter { Id = 14, Code = "W-EC", Name = "EC", Unit = "dS/m", NormalRange = "0 - 0.75", RangeMin = 0m, RangeMax = 0.75m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Water, SortOrder = 2, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "Saline", LowHint = "No salinity issue", NormalHint = "No salinity issue", HighHint = "Saline water; blend with fresh water", RecommendationGroup = "General" },
                    new LabParameter { Id = 15, Code = "W-TDS", Name = "Total Dissolved Solids", Unit = "mg/L", NormalRange = "0 - 500", RangeMin = 0m, RangeMax = 500m, ModerateFrom = null, ReportingLimit = "1", AppliesTo = SampleType.Water, SortOrder = 3, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "High dissolved solids; use with caution", RecommendationGroup = "General" },
                    new LabParameter { Id = 16, Code = "W-CL", Name = "Chloride", Unit = "meq/L", NormalRange = "0 - 4", RangeMin = 0m, RangeMax = 4m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 4, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "Chloride is high; avoid on sensitive crops", RecommendationGroup = "General" },
                    new LabParameter { Id = 17, Code = "W-SO4", Name = "Sulphate", Unit = "meq/L", NormalRange = "0 - 4", RangeMin = 0m, RangeMax = 4m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 5, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "Sulphate is high", RecommendationGroup = "General" },
                    new LabParameter { Id = 18, Code = "W-CO3", Name = "Carbonate", Unit = "meq/L", NormalRange = "0 - 0.5", RangeMin = 0m, RangeMax = 0.5m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Water, SortOrder = 6, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "Carbonate is high; apply gypsum", RecommendationGroup = "General" },
                    new LabParameter { Id = 19, Code = "W-HCO3", Name = "Bicarbonate", Unit = "meq/L", NormalRange = "0 - 2.5", RangeMin = 0m, RangeMax = 2.5m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 7, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "Bicarbonate is high; apply gypsum", RecommendationGroup = "General" },
                    new LabParameter { Id = 20, Code = "W-NA", Name = "Sodium", Unit = "meq/L", NormalRange = "0 - 3", RangeMin = 0m, RangeMax = 3m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 8, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "Sodium is high; risk of sodicity", RecommendationGroup = "General" },
                    new LabParameter { Id = 21, Code = "W-CA", Name = "Calcium", Unit = "meq/L", NormalRange = "1 - 5", RangeMin = 1m, RangeMax = 5m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 9, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Calcium is low", NormalHint = "Calcium is adequate", HighHint = "Calcium is high", RecommendationGroup = "General" },
                    new LabParameter { Id = 22, Code = "W-MG", Name = "Magnesium", Unit = "meq/L", NormalRange = "0.5 - 3", RangeMin = 0.5m, RangeMax = 3m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 10, IsActive = true, LowLabel = "Low", NormalLabel = "Medium", HighLabel = "High", LowHint = "Magnesium is low", NormalHint = "Magnesium is adequate", HighHint = "Magnesium is high", RecommendationGroup = "General" },
                    new LabParameter { Id = 23, Code = "W-SAR", Name = "Sodium Adsorption Ratio", Unit = "-", NormalRange = "0 - 10", RangeMin = 0m, RangeMax = 10m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 11, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No sodicity hazard", NormalHint = "No sodicity hazard", HighHint = "Sodicity hazard; apply gypsum", RecommendationGroup = "General" },
                    new LabParameter { Id = 24, Code = "W-RSC", Name = "Residual Sodium Carbonate", Unit = "meq/L", NormalRange = "0 - 1.25", RangeMin = 0m, RangeMax = 1.25m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Water, SortOrder = 12, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "Safe for irrigation", NormalHint = "Safe for irrigation", HighHint = "Unsuitable without gypsum treatment", RecommendationGroup = "General" },
                    new LabParameter { Id = 25, Code = "W-NO3", Name = "Nitrate", Unit = "mg/L", NormalRange = "0 - 10", RangeMin = 0m, RangeMax = 10m, ModerateFrom = null, ReportingLimit = "0.1", AppliesTo = SampleType.Water, SortOrder = 13, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No issue", NormalHint = "No issue", HighHint = "Nitrate is high", RecommendationGroup = "General" },
                    new LabParameter { Id = 26, Code = "W-MB", Name = "Total Coliforms", Unit = "CFU/100mL", NormalRange = "0 - 1", RangeMin = 0m, RangeMax = 1m, ModerateFrom = null, ReportingLimit = "1", AppliesTo = SampleType.Water, SortOrder = 14, IsActive = true, LowLabel = "Safe", NormalLabel = "Safe", HighLabel = "High", LowHint = "No contamination", NormalHint = "No contamination", HighHint = "Microbial contamination; disinfect before use", RecommendationGroup = "General" },
                    new LabParameter { Id = 27, Code = "S-TEX", Name = "Texture", Unit = null, NormalRange = null, RangeMin = null, RangeMax = null, ModerateFrom = null, ReportingLimit = null, AppliesTo = SampleType.Soil, SortOrder = 0, IsActive = true, LowLabel = "-", NormalLabel = "-", HighLabel = "-", LowHint = null, NormalHint = null, HighHint = null, RecommendationGroup = "General", ValueType = LabParameterValueType.Text, Options = "Sandy|Loamy Sand|Sandy Loam|Loam|Silt Loam|Clay Loam|Sandy Clay|Silty Clay|Clay|Sandy Clay Silt" },
                    new LabParameter { Id = 28, Code = "S-OM", Name = "Organic Matter", Unit = "%", NormalRange = "0.87 - 1.29", RangeMin = 0.87m, RangeMax = 1.29m, ModerateFrom = null, ReportingLimit = "0.01", AppliesTo = SampleType.Soil, SortOrder = 3, IsActive = true, LowLabel = "Low", NormalLabel = "Moderate", HighLabel = "High", LowHint = "Add organic manure / compost", NormalHint = "Maintain organic matter", HighHint = "Organic matter is high; no addition needed", RecommendationGroup = "Organic", DerivedFromCode = "S-OC", DerivedFactor = 1.724m });
            });

            builder.Entity<LabDocument>(entity =>
            {
                entity.HasIndex(x => x.BatchId);
                entity.HasIndex(x => x.Kind);
            });

            builder.Entity<LabActivity>(entity =>
            {
                entity.HasIndex(x => new { x.BatchId, x.At });
                entity.HasIndex(x => x.Kind);
            });

            builder.Entity<LabReport>(entity =>
            {
                entity.HasIndex(x => x.Code).IsUnique();
                entity.HasIndex(x => x.GeneratedAt);
                entity.HasIndex(x => x.FinancialYearStart);
                entity.HasIndex(x => new { x.SampleItemId, x.SampleType }).IsUnique();
                entity.HasOne(x => x.SampleItem)
                    .WithMany()
                    .HasForeignKey(x => x.SampleItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<LabCropRecommendation>(entity =>
            {
                entity.HasIndex(x => new { x.Crop, x.Stage, x.SortOrder });
                entity.Property(x => x.KgPerAcre).HasColumnType("numeric(10,2)");
                entity.HasData(
                    new LabCropRecommendation { Id = 1, Crop = "Banana", Stage = LabCropStage.Basal, Product = "SPIC Jyoti", KgPerAcre = 300m, SortOrder = 1, IsActive = true, Nutrient = "Organic" },
                    new LabCropRecommendation { Id = 2, Crop = "Banana", Stage = LabCropStage.Basal, Product = "SPIC Gypsum", KgPerAcre = 200m, SortOrder = 2, IsActive = true, Nutrient = "Gypsum" },
                    new LabCropRecommendation { Id = 3, Crop = "Banana", Stage = LabCropStage.Basal, Product = "SPIC Sangamam", KgPerAcre = 100m, SortOrder = 3, IsActive = true, Nutrient = "Organic" },
                    new LabCropRecommendation { Id = 4, Crop = "Banana", Stage = LabCropStage.Basal, Product = "SPIC DAP", KgPerAcre = 0m, SortOrder = 4, IsActive = true, Nutrient = "N,P" },
                    new LabCropRecommendation { Id = 5, Crop = "Banana", Stage = LabCropStage.Basal, Product = "SPIC Urea", KgPerAcre = 0m, SortOrder = 5, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 6, Crop = "Banana", Stage = LabCropStage.Basal, Product = "Potash", KgPerAcre = 0m, SortOrder = 6, IsActive = true, Nutrient = "K" },
                    new LabCropRecommendation { Id = 7, Crop = "Banana", Stage = LabCropStage.Basal, Product = "SPIC Zinc Sulphate", KgPerAcre = 12m, SortOrder = 7, IsActive = true, Nutrient = "Zn" },
                    new LabCropRecommendation { Id = 8, Crop = "Banana", Stage = LabCropStage.Basal, Product = "Ferrous Sulphate", KgPerAcre = 0m, SortOrder = 8, IsActive = true, Nutrient = "Fe" },
                    new LabCropRecommendation { Id = 9, Crop = "Banana", Stage = LabCropStage.Basal, Product = "Manganese Sulphate", KgPerAcre = 0m, SortOrder = 9, IsActive = true, Nutrient = "Mn" },
                    new LabCropRecommendation { Id = 10, Crop = "Banana", Stage = LabCropStage.Basal, Product = "Copper Sulphate", KgPerAcre = 5m, SortOrder = 10, IsActive = true, Nutrient = "Cu" },
                    new LabCropRecommendation { Id = 11, Crop = "Banana", Stage = LabCropStage.TopDressing1, DayNumber = 90, Product = "SPIC DAP", KgPerAcre = 82.5m, SortOrder = 1, IsActive = true, Nutrient = "N,P" },
                    new LabCropRecommendation { Id = 12, Crop = "Banana", Stage = LabCropStage.TopDressing1, DayNumber = 90, Product = "SPIC Urea", KgPerAcre = 0m, SortOrder = 2, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 13, Crop = "Banana", Stage = LabCropStage.TopDressing1, DayNumber = 90, Product = "Potash", KgPerAcre = 150m, SortOrder = 3, IsActive = true, Nutrient = "K" },
                    new LabCropRecommendation { Id = 14, Crop = "Banana", Stage = LabCropStage.TopDressing2, DayNumber = 150, Product = "SPIC Urea", KgPerAcre = 125m, SortOrder = 1, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 15, Crop = "Banana", Stage = LabCropStage.TopDressing2, DayNumber = 150, Product = "Potash", KgPerAcre = 112.5m, SortOrder = 2, IsActive = true, Nutrient = "K" },
                    new LabCropRecommendation { Id = 16, Crop = "Banana", Stage = LabCropStage.TopDressing3, DayNumber = 210, Product = "SPIC Urea", KgPerAcre = 125m, SortOrder = 1, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 17, Crop = "Banana", Stage = LabCropStage.TopDressing3, DayNumber = 210, Product = "Potash", KgPerAcre = 112.5m, SortOrder = 2, IsActive = true, Nutrient = "K" },
                    // V5q: the General set (a copy of the Banana example) is printed for any crop without rows of its own.
                    new LabCropRecommendation { Id = 18, Crop = "General", Stage = LabCropStage.Basal, Product = "SPIC Jyoti", KgPerAcre = 300m, SortOrder = 1, IsActive = true, Nutrient = "Organic" },
                    new LabCropRecommendation { Id = 19, Crop = "General", Stage = LabCropStage.Basal, Product = "SPIC Gypsum", KgPerAcre = 200m, SortOrder = 2, IsActive = true, Nutrient = "Gypsum" },
                    new LabCropRecommendation { Id = 20, Crop = "General", Stage = LabCropStage.Basal, Product = "SPIC Sangamam", KgPerAcre = 100m, SortOrder = 3, IsActive = true, Nutrient = "Organic" },
                    new LabCropRecommendation { Id = 21, Crop = "General", Stage = LabCropStage.Basal, Product = "SPIC DAP", KgPerAcre = 0m, SortOrder = 4, IsActive = true, Nutrient = "N,P" },
                    new LabCropRecommendation { Id = 22, Crop = "General", Stage = LabCropStage.Basal, Product = "SPIC Urea", KgPerAcre = 0m, SortOrder = 5, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 23, Crop = "General", Stage = LabCropStage.Basal, Product = "Potash", KgPerAcre = 0m, SortOrder = 6, IsActive = true, Nutrient = "K" },
                    new LabCropRecommendation { Id = 24, Crop = "General", Stage = LabCropStage.Basal, Product = "SPIC Zinc Sulphate", KgPerAcre = 12m, SortOrder = 7, IsActive = true, Nutrient = "Zn" },
                    new LabCropRecommendation { Id = 25, Crop = "General", Stage = LabCropStage.Basal, Product = "Ferrous Sulphate", KgPerAcre = 0m, SortOrder = 8, IsActive = true, Nutrient = "Fe" },
                    new LabCropRecommendation { Id = 26, Crop = "General", Stage = LabCropStage.Basal, Product = "Manganese Sulphate", KgPerAcre = 0m, SortOrder = 9, IsActive = true, Nutrient = "Mn" },
                    new LabCropRecommendation { Id = 27, Crop = "General", Stage = LabCropStage.Basal, Product = "Copper Sulphate", KgPerAcre = 5m, SortOrder = 10, IsActive = true, Nutrient = "Cu" },
                    new LabCropRecommendation { Id = 28, Crop = "General", Stage = LabCropStage.TopDressing1, DayNumber = 90, Product = "SPIC DAP", KgPerAcre = 82.5m, SortOrder = 1, IsActive = true, Nutrient = "N,P" },
                    new LabCropRecommendation { Id = 29, Crop = "General", Stage = LabCropStage.TopDressing1, DayNumber = 90, Product = "SPIC Urea", KgPerAcre = 0m, SortOrder = 2, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 30, Crop = "General", Stage = LabCropStage.TopDressing1, DayNumber = 90, Product = "Potash", KgPerAcre = 150m, SortOrder = 3, IsActive = true, Nutrient = "K" },
                    new LabCropRecommendation { Id = 31, Crop = "General", Stage = LabCropStage.TopDressing2, DayNumber = 150, Product = "SPIC Urea", KgPerAcre = 125m, SortOrder = 1, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 32, Crop = "General", Stage = LabCropStage.TopDressing2, DayNumber = 150, Product = "Potash", KgPerAcre = 112.5m, SortOrder = 2, IsActive = true, Nutrient = "K" },
                    new LabCropRecommendation { Id = 33, Crop = "General", Stage = LabCropStage.TopDressing3, DayNumber = 210, Product = "SPIC Urea", KgPerAcre = 125m, SortOrder = 1, IsActive = true, Nutrient = "N" },
                    new LabCropRecommendation { Id = 34, Crop = "General", Stage = LabCropStage.TopDressing3, DayNumber = 210, Product = "Potash", KgPerAcre = 112.5m, SortOrder = 2, IsActive = true, Nutrient = "K" });
            });

            builder.Entity<LabTranslation>(entity =>
            {
                entity.HasIndex(x => new { x.Key, x.Lang }).IsUnique();
            });

            builder.Entity<SampleItem>().HasIndex(x => x.AnalysisStatus);
            builder.Entity<SampleConsignment>().HasIndex(x => x.BatchId);
            builder.Entity<SampleLabResult>().HasIndex(x => x.LabParameterId);
            builder.Entity<SamplePayment>().HasIndex(x => x.Code).IsUnique();
            builder.Entity<SamplePayment>().HasIndex(x => x.FinanceStatus);
            builder.Entity<SamplePayment>().Property(x => x.VerifiedAmount).HasColumnType("numeric(12,2)");
            builder.Entity<SamplePayment>().Property(x => x.FinanceVerifiedAmount).HasColumnType("numeric(12,2)");

            // ---------------------------------------------------------------- Knowledge Community
            builder.Entity<CommunityPost>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.CreatedAt);
                entity.HasIndex(x => x.LastActivityAt);
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.AuthorUserId);
                entity.HasIndex(x => x.Product);
                entity.HasMany(x => x.Replies)
                    .WithOne(r => r.Post)
                    .HasForeignKey(r => r.PostId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.Attachments)
                    .WithOne(a => a.Post)
                    .HasForeignKey(a => a.PostId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<CommunityPostReply>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.PostId, x.CreatedAt });
                entity.HasIndex(x => x.ParentReplyId);
            });

            builder.Entity<CommunityPostAttachment>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => x.PostId);
                entity.HasIndex(x => x.ReplyId);
            });

            builder.Entity<CommunityReaction>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.UserId, x.TargetType, x.TargetId, x.Kind }).IsUnique();
                entity.HasIndex(x => new { x.TargetType, x.TargetId, x.Kind });
            });

            builder.Entity<CommunityProductMember>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.UserId, x.ProductName }).IsUnique();
            });

            // ---------------------------------------------------------------- Metrics & error telemetry
            // docs/metrics-telemetry-plan.md: written only by Services/Telemetry, purged by retention.
            builder.Entity<AppRequestLog>(entity =>
            {
                entity.HasIndex(x => x.At);
                entity.HasIndex(x => new { x.UserId, x.At });
                // Developer page "slowest requests": walk by duration, filter by date.
                entity.HasIndex(x => x.DurationMs);
            });

            builder.Entity<AppPageView>(entity =>
            {
                entity.HasIndex(x => x.At);
                entity.HasIndex(x => new { x.UserId, x.At });
            });

            builder.Entity<AppErrorLog>(entity =>
            {
                entity.HasIndex(x => x.At);
                entity.HasIndex(x => new { x.Fingerprint, x.At });
                entity.HasIndex(x => x.TraceId);
            });

            builder.Entity<AppUsageDaily>(entity =>
            {
                entity.HasIndex(x => new { x.Day, x.App, x.Role }).IsUnique();
            });

            builder.Entity<AppRouteDaily>(entity =>
            {
                entity.HasIndex(x => new { x.Day, x.App, x.Kind, x.Route }).IsUnique();
            });

            // V45_MetricsAnalytics (2026-12-13): usage-summary and developer-analysis rollups.
            builder.Entity<AppEndpointStatusDaily>(entity =>
            {
                entity.HasIndex(x => new { x.Day, x.App, x.Route, x.StatusCode }).IsUnique();
            });

            builder.Entity<AppUserDaily>(entity =>
            {
                entity.HasIndex(x => new { x.Day, x.App, x.UserId }).IsUnique();
                entity.HasIndex(x => new { x.UserId, x.Day });
            });

            builder.Entity<AppUserRouteDaily>(entity =>
            {
                entity.HasIndex(x => new { x.Day, x.App, x.UserId, x.Route }).IsUnique();
                entity.HasIndex(x => new { x.UserId, x.Day });
            });

            // The IFMS automation keeps its own tables in its own database; see
            // IfmsDbContext. They are deliberately not reachable from here.

            // MD Portal - State Budget Management: one row per (State, FY), so a save
            // always upserts rather than creating a duplicate allocation.
            builder.Entity<StateBudgetAllocation>(entity =>
            {
                entity.HasIndex(x => new
                {
                    x.StateId,
                    x.StateBudgetSummaryId
                }).IsUnique();

                entity.HasOne(x => x.State)
                    .WithMany()
                    .HasForeignKey(x => x.StateId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.Property(x => x.Status)
                    .HasDefaultValue("Draft");

                entity.HasIndex(x => x.StateBudgetSummaryId);

                entity.HasOne(x => x.StateBudgetSummary)
                    .WithMany(s => s.StateBudgetAllocations)
                    .HasForeignKey(x => x.StateBudgetSummaryId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // MD Portal - Region-wise share of a StateBudgetAllocation. RegionId alone
            // determines the State (Region.StateId), so RegionId+FY is the unique key.
            builder.Entity<RegionBudgetAllocation>(entity =>
            {
                entity.HasIndex(x => new
                {
                    x.RegionId,
                    x.RegionBudgetSummaryId
                }).IsUnique();

                entity.HasOne(x => x.State)
                    .WithMany()
                    .HasForeignKey(x => x.StateId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(x => x.Region)
                    .WithMany()
                    .HasForeignKey(x => x.RegionId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.Property(x => x.Status)
                    .HasDefaultValue("Draft");

                entity.HasIndex(x => x.RegionBudgetSummaryId);

                entity.HasOne(x => x.RegionBudgetSummary)
                    .WithMany(s => s.RegionBudgetAllocations)
                    .HasForeignKey(x => x.RegionBudgetSummaryId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // MD Portal - Headquarters-wise share of a RegionBudgetAllocation. HeadquarterId
            // alone determines the Region (Headquarter.RegionId), so HeadquarterId+FY is the
            // unique key - same pattern as RegionBudgetAllocation one level up.
            builder.Entity<HeadquarterBudgetAllocation>(entity =>
            {
                entity.HasIndex(x => new
                {
                    x.HeadquarterId,
                    x.HeadquarterBudgetSummaryId
                }).IsUnique();

                entity.HasOne(x => x.Region)
                    .WithMany()
                    .HasForeignKey(x => x.RegionId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(x => x.Headquarter)
                    .WithMany()
                    .HasForeignKey(x => x.HeadquarterId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.Property(x => x.Status)
                    .HasDefaultValue("Draft");

                entity.HasIndex(x => x.HeadquarterBudgetSummaryId);

                entity.HasOne(x => x.HeadquarterBudgetSummary)
                    .WithMany(s => s.HeadquarterBudgetAllocations)
                    .HasForeignKey(x => x.HeadquarterBudgetSummaryId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            // MD Portal - approval/history audit trail for the three allocation levels above.
            // Each history row is an immutable snapshot written by the Submit/Validate/Approve
            // workflow actions; the allocation tables themselves remain the only current/live data.
            builder.Entity<StateBudgetAllocationHistory>(entity =>
            {
                entity.HasOne(x => x.StateBudgetAllocation)
                    .WithMany()
                    .HasForeignKey(x => x.StateBudgetAllocationId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => x.StateBudgetAllocationId);
                entity.HasIndex(x => x.StateId);
            });
            builder.Entity<RegionBudgetAllocationHistory>(entity =>
            {
                entity.HasOne(x => x.RegionBudgetAllocation)
                    .WithMany()
                    .HasForeignKey(x => x.RegionBudgetAllocationId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => x.RegionBudgetAllocationId);
                entity.HasIndex(x => x.RegionId);
            });

            builder.Entity<HeadquarterBudgetAllocationHistory>(entity =>
            {
                entity.HasOne(x => x.HeadquarterBudgetAllocation)
                    .WithMany()
                    .HasForeignKey(x => x.HeadquarterBudgetAllocationId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => x.HeadquarterBudgetAllocationId);
                entity.HasIndex(x => x.HeadquarterId);
            });

            // MD Portal - 3-level budget allocation SUMMARY (Total Budget / Allocated / Remaining,
            // all three manually entered - see StateBudgetSummary/RegionBudgetSummary/
            // HeadquarterBudgetSummary doc comments). Separate from the *BudgetAllocation detail
            // tables above, which keep working unchanged for the individual State/Region/HQ rows.
            builder.Entity<StateBudgetSummary>(entity =>
            {
                entity.HasIndex(x => x.FY).IsUnique();
                entity.Property(x => x.Status).HasDefaultValue("Draft");
            });

            builder.Entity<RegionBudgetSummary>(entity =>
            {
                entity.HasIndex(x => new { x.StateId, x.FY }).IsUnique();
                entity.HasOne(x => x.State)
                    .WithMany()
                    .HasForeignKey(x => x.StateId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.Property(x => x.Status).HasDefaultValue("Draft");
            });

            builder.Entity<HeadquarterBudgetSummary>(entity =>
            {
                entity.HasIndex(x => new { x.RegionId, x.FY }).IsUnique();
                entity.HasOne(x => x.Region)
                    .WithMany()
                    .HasForeignKey(x => x.RegionId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.Property(x => x.Status).HasDefaultValue("Draft");
            });

            builder.Entity<StateBudgetSummaryHistory>(entity =>
            {
                entity.HasOne(x => x.StateBudgetSummary)
                    .WithMany()
                    .HasForeignKey(x => x.StateBudgetSummaryId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => x.StateBudgetSummaryId);
            });

            builder.Entity<RegionBudgetSummaryHistory>(entity =>
            {
                entity.HasOne(x => x.RegionBudgetSummary)
                    .WithMany()
                    .HasForeignKey(x => x.RegionBudgetSummaryId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => x.RegionBudgetSummaryId);
                entity.HasIndex(x => x.StateId);
            });

            builder.Entity<HeadquarterBudgetSummaryHistory>(entity =>
            {
                entity.HasOne(x => x.HeadquarterBudgetSummary)
                    .WithMany()
                    .HasForeignKey(x => x.HeadquarterBudgetSummaryId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(x => x.HeadquarterBudgetSummaryId);
                entity.HasIndex(x => x.RegionId);
            });

            // Budget - state-wise applicability of a ProgramMaster: one row per (Program, State).
            builder.Entity<ProgramStateMapping>(entity =>
            {
                entity.HasIndex(x => new { x.ProgramId, x.StateId }).IsUnique();
                entity.HasIndex(x => x.StateId);
                entity.HasOne(x => x.Program)
                    .WithMany()
                    .HasForeignKey(x => x.ProgramId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.State)
                    .WithMany()
                    .HasForeignKey(x => x.StateId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<AnnualBudgeting>(entity =>
            {
                entity.HasOne<FinancialYear>()
                    .WithMany()
                    .HasForeignKey(x => x.FinancialYearId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasIndex(x => x.FinancialYearId)
                    .IsUnique();
            });

            builder.Entity<RMDHQMapping>(entity =>
            {
                entity.HasKey(x => x.Id);
                entity.HasIndex(x => new { x.EmployeeId, x.StateId, x.RegionId }).IsUnique();
                entity.Property(x => x.HeadquartersIds).IsRequired().HasMaxLength(4000);
                entity.Property(x => x.CreatedAt).IsRequired();
            });

            builder.Entity<CSR2>(e =>
            {
                // Exactly one CSR-2 report per CSR-1. Remove this index if multiple reports/events are permitted.
                e.HasIndex(x => x.CSR1Id).IsUnique();
                e.HasOne(x => x.CSR1).WithMany().HasForeignKey(x => x.CSR1Id).OnDelete(DeleteBehavior.Restrict);
                e.HasMany(x => x.Participants).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(x => x.Employees).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(x => x.Media).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(x => x.Expenses).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(x => x.Products1).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(x => x.Products2).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
                e.HasMany(x => x.Products3).WithOne(x => x.CSR2).HasForeignKey(x => x.CSR2Id).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<CSR2Employee>().HasIndex(x => new { x.CSR2Id, x.EmployeeInformationId }).IsUnique();
            builder.Entity<CSR2Expense>(e =>
            {
                e.HasIndex(x => new
                {
                    x.CSR2Id,
                    x.ExpenseInformationId
                });

                e.HasOne(x => x.ExpenseInformation)
                    .WithMany()
                    .HasForeignKey(x => x.ExpenseInformationId)
                    .OnDelete(DeleteBehavior.Restrict);

                e.HasMany(x => x.Proofs)
                    .WithOne(x => x.CSR2Expense)
                    .HasForeignKey(x => x.CSR2ExpenseId)
                    .OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<CSR2Media>().HasIndex(x => new { x.CSR2Id, x.MediaType });

            builder.Entity<CropType>(entity =>
            {
                entity.Property(x => x.Name).HasMaxLength(200).IsRequired();
                entity.Property(x => x.UpdatedBy).HasMaxLength(100).IsRequired();
                entity.HasOne<Crop>()
                    .WithMany()
                    .HasForeignKey(x => x.CropId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasIndex(x => new { x.CropId, x.Name });
            });

            builder.Entity<DemoDocumentation>()
    .HasIndex(x => x.CSR2Id).IsUnique();
            builder.Entity<DemoDocumentation>()
                .HasOne(x => x.CSR2)
                .WithMany()
                .HasForeignKey(x => x.CSR2Id)
                .OnDelete(DeleteBehavior.Restrict);

            builder.Entity<CropStage>(entity =>
            {
                entity.HasOne<Crop>()
                      .WithMany()
                      .HasForeignKey(x => x.CropId)
                      .OnDelete(DeleteBehavior.Restrict);
                entity.HasIndex(x => new { x.CropId, x.Name });
            });

            builder.Entity<DemoTreatment>().HasIndex(x => new { x.DemoDocumentationId, x.TreatmentNumber }).IsUnique();
            builder.Entity<DemoTreatment>().HasOne(x => x.DemoDocumentation).WithMany().HasForeignKey(x => x.DemoDocumentationId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<DemoTreatment>().HasOne(x => x.CropStage).WithMany().HasForeignKey(x => x.CropStageId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<DemoTreatment>().HasOne(x => x.Product).WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<DemoTreatmentObservation>().HasOne(x => x.DemoTreatment).WithMany(x => x.Observations).HasForeignKey(x => x.DemoTreatmentId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<DemoTreatmentPhoto>().HasOne(x => x.DemoTreatment).WithMany(x => x.Photos).HasForeignKey(x => x.DemoTreatmentId).OnDelete(DeleteBehavior.Cascade);

            builder.Entity<SalesAuditExtensionRequest>()
                .Property(x => x.Status)
                .HasConversion<int>()
                .HasDefaultValue(SalesAuditExtensionRequestStatus.Submitted);

            // Compliance module (V43). Only plain int columns point at existing tables (no FKs), so the
            // migration stays additive. Unique names ignore case via a stored lower(Name) column.
            builder.Entity<ComplianceDocumentType>(entity =>
            {
                entity.Property(x => x.Name).IsRequired().HasMaxLength(150);
                entity.Property<string>("NormalizedName")
                    .HasMaxLength(150)
                    .HasComputedColumnSql("lower(\"Name\")", stored: true);
                entity.HasIndex("NormalizedName").IsUnique();
                entity.HasMany(x => x.Fields)
                    .WithOne(f => f.DocumentType)
                    .HasForeignKey(f => f.DocumentTypeId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ComplianceDocumentTypeField>(entity =>
            {
                entity.Property(x => x.FieldKey).HasConversion<string>().HasMaxLength(30);
                entity.HasIndex(x => new { x.DocumentTypeId, x.FieldKey }).IsUnique();
            });

            builder.Entity<ComplianceSpecialty>(entity =>
            {
                entity.Property(x => x.Name).IsRequired().HasMaxLength(150);
                entity.Property<string>("NormalizedName")
                    .HasMaxLength(150)
                    .HasComputedColumnSql("lower(\"Name\")", stored: true);
                entity.HasIndex("NormalizedName").IsUnique();
            });

            builder.Entity<ComplianceSetting>(entity =>
            {
                entity.HasMany(x => x.LimitStates)
                    .WithOne(s => s.Setting)
                    .HasForeignKey(s => s.SettingId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ComplianceCertificate>(entity =>
            {
                entity.HasIndex(x => x.CertificateGroupId);
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.StateId);
                entity.HasIndex(x => x.DateOfExpiry);
                entity.HasIndex(x => x.CreatedByUserId);
                entity.HasOne(x => x.DocumentType)
                    .WithMany()
                    .HasForeignKey(x => x.DocumentTypeId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasMany(x => x.Files)
                    .WithOne(f => f.Certificate)
                    .HasForeignKey(f => f.CertificateId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasMany(x => x.History)
                    .WithOne(h => h.Certificate)
                    .HasForeignKey(h => h.CertificateId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            builder.Entity<ComplianceNotification>(entity =>
            {
                entity.HasIndex(x => new { x.TargetUserId, x.ReadAt });
            });

            builder.Entity<CmpDocumentTypeRole>().HasKey(x => new { x.DocumentTypeId, x.RoleId });
            builder.Entity<CmpDocumentTypeEmployee>().HasKey(x => new { x.DocumentTypeId, x.UserId });

            ConfigureNotifications(builder);
        }

        private static void ConfigureNotifications(ModelBuilder builder)
        {
            builder.Entity<NotificationMessage>(entity =>
            {
                entity.Property(x => x.Recipient).HasMaxLength(200).IsRequired();
                entity.Property(x => x.TargetUserId).HasMaxLength(450);
                entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
                entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
                entity.Property(x => x.SourceModule).HasMaxLength(50).IsRequired();
                entity.Property(x => x.SourceKey).HasMaxLength(200);
                entity.Property(x => x.ProviderMessageId).HasMaxLength(200);
                entity.Property(x => x.ErrorCode).HasMaxLength(50);
                entity.Property(x => x.ErrorMessage).HasMaxLength(1000);
                entity.HasIndex(x => new { x.SourceModule, x.SourceKey, x.Channel, x.Recipient })
                    .IsUnique()
                    .HasFilter("\"SourceKey\" IS NOT NULL");
                entity.HasIndex(x => new { x.Status, x.NextAttemptAt });
                entity.HasIndex(x => x.ProviderMessageId);
                entity.HasIndex(x => new { x.TargetUserId, x.CreatedAt });
                entity.HasIndex(x => x.CreatedAt);
                entity.HasMany(x => x.Attachments)
                    .WithOne()
                    .HasForeignKey(a => a.MessageId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<NotificationDevice>()
                    .WithMany()
                    .HasForeignKey(x => x.DeviceId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasOne<NotificationApiClient>()
                    .WithMany()
                    .HasForeignKey(x => x.ClientId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            builder.Entity<NotificationAttachment>(entity =>
            {
                entity.Property(x => x.FileName).HasMaxLength(255).IsRequired();
                entity.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            });

            builder.Entity<NotificationDevice>(entity =>
            {
                entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
                entity.Property(x => x.TokenHash).HasMaxLength(100).IsRequired();
                entity.Property(x => x.AppVersion).HasMaxLength(50);
                entity.Property(x => x.DeviceName).HasMaxLength(200);
                entity.Property(x => x.DeactivatedReason).HasMaxLength(200);
                entity.HasIndex(x => x.TokenHash).IsUnique();
                entity.HasIndex(x => new { x.UserId, x.IsActive });
            });

            builder.Entity<NotificationApiClient>(entity =>
            {
                entity.Property(x => x.Name).HasMaxLength(100).IsRequired();
                entity.Property(x => x.KeyHash).HasMaxLength(100).IsRequired();
                entity.Property(x => x.KeyPrefix).HasMaxLength(20).IsRequired();
                entity.Property(x => x.FixedAudienceRole).HasMaxLength(100);
                entity.Property(x => x.FixedAudiencePermission).HasMaxLength(100);
                entity.HasIndex(x => x.KeyHash).IsUnique();
            });

            builder.Entity<NotificationAdminAction>(entity =>
            {
                entity.Property(x => x.UserId).HasMaxLength(450).IsRequired();
                entity.Property(x => x.UserName).HasMaxLength(256).IsRequired();
                entity.Property(x => x.Action).HasMaxLength(50).IsRequired();
                entity.Property(x => x.TargetType).HasMaxLength(20).IsRequired();
                entity.Property(x => x.TargetId).HasMaxLength(100).IsRequired();
                entity.Property(x => x.Detail).HasMaxLength(1000);
                entity.HasIndex(x => new { x.TargetType, x.TargetId });
                entity.HasIndex(x => x.At);
            });
        }

        // User related
        public DbSet<Designation> Designations { get; set; }

        // Location
        public DbSet<Zone> Zones { get; set; }
        public DbSet<State> States { get; set; }
        public DbSet<District> Districts { get; set; }
        public DbSet<SubDistrict> SubDistricts { get; set; }
        public DbSet<Region> Regions { get; set; }
        public DbSet<Headquarter> Headquarters { get; set; }

        // Settings
        public DbSet<Crop> Crops { get; set; }
        public DbSet<Competitor> Competitors { get; set; }
        public DbSet<Sector> Sectors { get; set; }
        public DbSet<Unit> Units { get; set; }
        public DbSet<Category> Categories { get; set; }
        public DbSet<ProductGroup> ProductGroups { get; set; }
        public DbSet<Product> Products { get; set; }

        // Farm Operations (SAS Admin / Office ID) - livestock/orchard product catalog.
        // Deliberately separate from Product/ProductGroup above.
        public DbSet<FarmProduct> FarmProducts { get; set; }
        public DbSet<FarmProductRateRequest> FarmProductRateRequests { get; set; }
        public DbSet<FarmFifteenDayReport> FarmFifteenDayReports { get; set; }
        public DbSet<FarmFifteenDayInventoryItem> FarmFifteenDayInventoryItems { get; set; }
        public DbSet<FarmFifteenDayIncomeItem> FarmFifteenDayIncomeItems { get; set; }
        public DbSet<FarmFifteenDayExpenseItem> FarmFifteenDayExpenseItems { get; set; }
        public DbSet<Warehouse> Warehouses { get; set; }
        //public DbSet<CandFWarehouse> CandFWarehouses { get; set; }
        public DbSet<LyingWithMaster> LyingWithMasters { get; set; }

        public DbSet<SalesWholesaler> SalesWholesalers { get; set; }//  IFMS Wholesaler sales
        public DbSet<SalesAndReceipt> SalesAndReceipts { get; set; }//  IFMS sales and receipt
        public DbSet<SalesCompanySale> SalesCompanySales { get; set; }//  IFMS Company sales
        public DbSet<DptReport> DptReports { get; set; }//  IFMS DPT Report
        public DbSet<WholesalerStockAsOnToday> WholesalerStockAsOnTodays { get; set; }//  IFMS Wholesaler stock as on today
        public DbSet<WholesalerStock> WholesalerStocks { get; set; }//  IFMS Company Dealer Wise Report (wholesaler stock per sale period)
        public DbSet<RackPoint> RackPoints { get; set; }
        public DbSet<Port> Ports { get; set; }
        public DbSet<Bank> Banks { get; set; }
        public DbSet<FinancialYear> FinancialYears { get; set; }
        public DbSet<Relationship> Relationships { get; set; }
        public DbSet<DealerRegistration> DealerRegistrations { get; set; }
        public DbSet<Plant> Plants { get; set; }//  IFMS Plant Master
        public DbSet<DealerType> DealerTypes { get; set; }//  IFMS Dealer Type Master
        public DbSet<Status> Statuses { get; set; }//  IFMS Status Master
        public DbSet<IfmsDealer> IfmsDealers { get; set; }//  IFMS Dealer Master
        public DbSet<Company> Companies { get; set; }
        public DbSet<DealershipNature> DealershipNatures { get; set; }//  IFMS DealershipNatures 
        public DbSet<TxnType> TxnTypes { get; set; }//  IFMS TxnTypes
        public DbSet<AckThrough> AckThroughs { get; set; }//  IFMS AckThroughs
        public DbSet<StateGlobalStockReconciliation> StateGlobalStockReconciliations { get; set; }//  IFMS State Global Stock Reconciliation
        public DbSet<WarehouseDistrictGlobalStockReconciliation> WarehouseDistrictGlobalStockReconciliations { get; set; }//  IFMS Warehouse District Global Stock Reconciliation

        // Dealer Registration Sub-Entities
        public DbSet<DealerExperience> DealerExperiences { get; set; }
        public DbSet<AnnualSaleDataLastFYofDealerRegistration> AnnualSaleDataLastFY { get; set; }
        public DbSet<DealerWarehouseFacilities> DealerWarehouseFacilities { get; set; }
        public DbSet<DealerRailFacilities> DealerRailFacilities { get; set; }
        public DbSet<DealerPortFacilities> DealerPortFacilities { get; set; }
        public DbSet<DealerMarketDetail> DealerMarketDetails { get; set; }
        public DbSet<DealerCompaniesOperatingInArea> DealerCompaniesOperatingInAreas { get; set; }
        public DbSet<DealerOwnershipInfo> DealerOwnershipInfos { get; set; }
        public DbSet<PartnerFamilyDetails> PartnerFamilyDetails { get; set; }
        public DbSet<PartnerOccupation> PartnerOccupations { get; set; }
        public DbSet<SalesPlanningInDealerRegistration> SalesPlannings { get; set; }
        public DbSet<DealerAssetBank> DealerAssetBanks { get; set; }
        public DbSet<DealerAssetLand> DealerAssetLands { get; set; }
        public DbSet<DealerAssetBuilding> DealerAssetBuildings { get; set; }
        public DbSet<DealerLoanLiabilities> DealerLoanLiabilities { get; set; }
        public DbSet<DealerCreditLimitProposal> DealerCreditLimitProposals { get; set; }
        public DbSet<DealerCreditLimitSalesPerformance> DealerCreditLimitSalesPerformances { get; set; }
        public DbSet<CreditLimitHistory> CreditLimitHistories { get; set; }
        public DbSet<DealerRegistrationDocuments> DealerRegistrationDocuments { get; set; }
        public DbSet<DealerApprovalHistory> DealerApprovalHistories { get; set; }
        public DbSet<EmployeeInformation> EmployeeInformation { get; set; }
        public DbSet<Employeelogin> Employeelogins { get; set; }
        public DbSet<DealerCreditLimitSales> DealerCreditLimitSalesData { get; set; }
        public DbSet<IfmsProduct> IfmsProducts { get; set; }
        public DbSet<PVTMaster> PVTMasters { get; set; }
        public DbSet<RakePointMaster> RakePointMasters { get; set; }
        public DbSet<IfmsDepot> IfmsDepots { get; set; }
        public DbSet<SubDealerRegistration> SubDealerRegistrations { get; set; }
        public DbSet<LogisticsApprovalHistory> LogisticsHistory { get; set; }

        //// Sub Dealer & Employee Beneficiary Master
        public DbSet<SubDealerBeneficiary> SubDealerBeneficiaries { get; set; }
        public DbSet<EmployeeBeneficiary> EmployeeBeneficiaries { get; set; }

        //// SpecialAdmin multi-location assignments
        public DbSet<SpecialAdminLocations> SpecialAdminLocations { get; set; }

        //// Welfare Scheme
        public DbSet<WelfareApplication> WelfareApplications { get; set; }
        public DbSet<WelfareApplicationDocument> WelfareApplicationDocuments { get; set; }
        public DbSet<WelfareApplicationApproval> WelfareApplicationApprovals { get; set; }
        public DbSet<WelfareApplicationActionLog> WelfareApplicationActionLogs { get; set; }

        //// Guest House Master Data
        public DbSet<GuestHouse> GuestHouses { get; set; }
        public DbSet<GuestHouseRoomType> GuestHouseRoomTypes { get; set; }
        public DbSet<GuestHouseRoom> GuestHouseRooms { get; set; }
        public DbSet<GuestHouseImage> GuestHouseImages { get; set; }
        public DbSet<GuestHouseRoomTypeImage> GuestHouseRoomTypeImages { get; set; }
        //public DbSet<GuestHouseRoomImage> GuestHouseRoomImages { get; set; }
        //public DbSet<GuestHouseRoomAmenity> GuestHouseRoomAmenities { get; set; }
        public DbSet<GuestHouseRoomAvailability> GuestHouseRoomAvailabilities { get; set; }
        public DbSet<GuestHouseBooking> GuestHouseBookings { get; set; }
        public DbSet<GuestHouseBookingGuest> GuestHouseBookingGuests { get; set; }
        //public DbSet<GuestHouseBookingDocument> GuestHouseBookingDocuments { get; set; }
        public DbSet<GuestHouseBookingPayment> GuestHouseBookingPayments { get; set; }
        //public DbSet<GuestHouseCancellationPolicy> GuestHouseCancellationPolicies { get; set; }
        //public DbSet<GuestHouseBookingCancellation> GuestHouseBookingCancellations { get; set; }
        //public DbSet<GuestHouseBookingRefund> GuestHouseBookingRefunds { get; set; }
        public DbSet<GuestHouseBill> GuestHouseBills { get; set; }
        public DbSet<GuestHouseBillLineItem> GuestHouseBillLineItems { get; set; }
        public DbSet<GuestHouseRoomAllocation> GuestHouseRoomAllocations { get; set; }
        public DbSet<GuestHouseWhatsAppNotification> GuestHouseWhatsAppNotifications { get; set; }
        public DbSet<GuestHouseWhatsAppConsent> GuestHouseWhatsAppConsents { get; set; }

        //// SDWA Company Details Master
        public DbSet<SdwaCompany> SdwaCompanies { get; set; }
        public DbSet<SdwaCompanyGuestHouse> SdwaCompanyGuestHouses { get; set; }

        //// Contact Us
        //public DbSet<ContactUsMessage> ContactUsMessages { get; set; }

        //// Digital Library
        public DbSet<LibraryContent> LibraryContents { get; set; }
        public DbSet<LibraryConversation> LibraryConversations { get; set; }
        public DbSet<LibraryMessage> LibraryMessages { get; set; }
        public DbSet<LibraryCategory> LibraryCategories { get; set; }
        public DbSet<LibraryLanguage> LibraryLanguages { get; set; }
        public DbSet<LibraryContentDocument> LibraryContentDocuments { get; set; }

        //// JMDO Attendance and Tracking
        public DbSet<JMDOAttendance> JMDOAttendances { get; set; }
        public DbSet<JMDOTrackingSession> JMDOTrackingSessions { get; set; }
        public DbSet<JMDOTrackingPoint> JMDOTrackingPoints { get; set; }
        public DbSet<JmdoTaskTrackingLink> JmdoTaskTrackingLinks { get; set; }

        public DbSet<RefreshToken> RefreshTokens { get; set; }

        //// SAS: sample collection
        public DbSet<SasFarmer> SasFarmers { get; set; }
        public DbSet<SampleCollection> SampleCollections { get; set; }
        public DbSet<SampleItem> SampleItems { get; set; }
        public DbSet<SamplePayment> SamplePayments { get; set; }
        public DbSet<SampleConsignment> SampleConsignments { get; set; }
        public DbSet<ConsignmentPhoto> ConsignmentPhotos { get; set; }
        public DbSet<SasStatusEvent> SasStatusEvents { get; set; }
        public DbSet<SampleLabResult> SampleLabResults { get; set; }
        public DbSet<SasSampleCharge> SasSampleCharges { get; set; }
        public DbSet<SampleBatch> SampleBatches { get; set; }
        public DbSet<LabParameter> LabParameters { get; set; }
        public DbSet<LabDocument> LabDocuments { get; set; }
        public DbSet<LabActivity> LabActivities { get; set; }
        public DbSet<LabReport> LabReports { get; set; }
        public DbSet<LabCropRecommendation> LabCropRecommendations { get; set; }
        public DbSet<LabTranslation> LabTranslations { get; set; }
        public DbSet<SasCourier> SasCouriers { get; set; }
        //// Publicity Material Tracking
        public DbSet<PublicityMaterialType> PublicityMaterialTypes { get; set; }
        public DbSet<PublicityRequest> PublicityRequests { get; set; }
        public DbSet<PublicityRequestItem> PublicityRequestItems { get; set; }
        public DbSet<PublicityRequestLocation> PublicityRequestLocations { get; set; }
        public DbSet<PublicityDispatch> PublicityDispatches { get; set; }
        public DbSet<PublicityDispatchItem> PublicityDispatchItems { get; set; }
        public DbSet<PublicityAcknowledgement> PublicityAcknowledgements { get; set; }
        public DbSet<PublicityFile> PublicityFiles { get; set; }
        public DbSet<PublicityEvent> PublicityEvents { get; set; }
        public DbSet<PublicityNotification> PublicityNotifications { get; set; }
        public DbSet<PublicityRegionFinalization> PublicityRegionFinalizations { get; set; }
        public DbSet<PublicityDeliveryAddress> PublicityDeliveryAddresses { get; set; }

        //// Pannai Seithi
        public DbSet<PannaiPlan> PannaiPlans { get; set; }
        public DbSet<PannaiReceiptStock> PannaiReceiptStocks { get; set; }
        public DbSet<PannaiAllocation> PannaiAllocations { get; set; }
        public DbSet<PannaiRegionProposal> PannaiRegionProposals { get; set; }
        public DbSet<PannaiRegionProposalLine> PannaiRegionProposalLines { get; set; }
        public DbSet<PannaiSubmission> PannaiSubmissions { get; set; }
        public DbSet<PannaiFile> PannaiFiles { get; set; }
        public DbSet<PannaiRegistrationCounter> PannaiRegistrationCounters { get; set; }
        public DbSet<PannaiSubscriber> PannaiSubscribers { get; set; }
        public DbSet<PannaiSubscription> PannaiSubscriptions { get; set; }
        public DbSet<PannaiReceiptException> PannaiReceiptExceptions { get; set; }
        public DbSet<PannaiReceiptResendAttempt> PannaiReceiptResendAttempts { get; set; }
        public DbSet<PannaiIssue> PannaiIssues { get; set; }
        public DbSet<PannaiDispatchBatch> PannaiDispatchBatches { get; set; }
        public DbSet<PannaiDispatchExclusion> PannaiDispatchExclusions { get; set; }
        public DbSet<PannaiDispatchLabel> PannaiDispatchLabels { get; set; }

        //// Help Desk translation review
        public DbSet<HelpReviewItem> HelpReviewItems { get; set; }
        public DbSet<HelpReviewer> HelpReviewers { get; set; }
        public DbSet<HelpFeedback> HelpFeedbacks { get; set; }

        //// Farmer Portal
        public DbSet<FarmerOtpChallenge> FarmerOtpChallenges { get; set; }

        // Issue Tracker (docs/issue-tracker.md)
        public DbSet<IssueTicket> IssueTickets { get; set; }
        public DbSet<IssueAttachment> IssueAttachments { get; set; }
        public DbSet<IssueHistory> IssueHistories { get; set; }
        public DbSet<IssueOtpChallenge> IssueOtpChallenges { get; set; }
        public DbSet<IssueCaptchaUse> IssueCaptchaUses { get; set; }
        public DbSet<FarmerProfile> FarmerProfiles { get; set; }
        public DbSet<FarmerContactRequest> FarmerContactRequests { get; set; }
        public DbSet<FertilizerCropNorm> FertilizerCropNorms { get; set; }
        public DbSet<FertilizerNormSplit> FertilizerNormSplits { get; set; }
        public DbSet<CropSoilTip> CropSoilTips { get; set; }
        public DbSet<FertilizerRecommendationRun> FertilizerRecommendationRuns { get; set; }
        public DbSet<FarmerChatConversation> FarmerChatConversations { get; set; }
        public DbSet<FarmerChatMessage> FarmerChatMessages { get; set; }
        public DbSet<FarmerAiUsage> FarmerAiUsages { get; set; }
        public DbSet<LeafDiagnosis> LeafDiagnoses { get; set; }
        public DbSet<NutrientCorrective> NutrientCorrectives { get; set; }
        public DbSet<CropYieldNorm> CropYieldNorms { get; set; }
        public DbSet<YieldPrediction> YieldPredictions { get; set; }

        //// JMDO Task Allocation
        public DbSet<JmdoTaskAllocation> JmdoTaskAllocations { get; set; }
        public DbSet<JmdoTaskAllocationDealer> JmdoTaskAllocationDealers { get; set; }
        public DbSet<JmdoTaskAllocationProgram> JmdoTaskAllocationPrograms { get; set; }
        public DbSet<JmdoTaskCloseout> JmdoTaskCloseouts { get; set; }
        public DbSet<UnavailabilityReason> UnavailabilityReasons { get; set; }
        public DbSet<JmdoTaskAllocationUnavailableDay> JmdoTaskAllocationUnavailableDays { get; set; }
        public DbSet<JmdoTaskCloseoutProduct> JmdoTaskCloseoutProducts { get; set; }
        public DbSet<JmdoDealerVisitPostponeRequest> JmdoDealerVisitPostponeRequests { get; set; }
        public DbSet<JmdoYearlyTarget> JmdoYearlyTargets { get; set; }

        //// Knowledge Community
        public DbSet<CommunityPost> CommunityPosts { get; set; }
        public DbSet<CommunityPostReply> CommunityPostReplies { get; set; }
        public DbSet<CommunityPostAttachment> CommunityPostAttachments { get; set; }
        public DbSet<CommunityReaction> CommunityReactions { get; set; }
        public DbSet<CommunityProductMember> CommunityProductMembers { get; set; }

        //// Metrics & error telemetry (Services/Telemetry)
        public DbSet<AppRequestLog> AppRequestLogs { get; set; }
        public DbSet<AppPageView> AppPageViews { get; set; }
        public DbSet<AppErrorLog> AppErrorLogs { get; set; }
        public DbSet<AppUsageDaily> AppUsageDaily { get; set; }
        public DbSet<AppRouteDaily> AppRouteDaily { get; set; }
        public DbSet<AppEndpointStatusDaily> AppEndpointStatusDaily { get; set; }
        public DbSet<AppUserDaily> AppUserDaily { get; set; }
        public DbSet<AppUserRouteDaily> AppUserRouteDaily { get; set; }

        // The IFMS automation keeps its own tables in its own database; see
        // IfmsDbContext. They are deliberately not reachable from here.

        //Budget
        public DbSet<ProgramType> ProgramTypes { get; set; }
        public DbSet<ProgramMaster> ProgramMasters { get; set; }
        public DbSet<BudgetProgram> BudgetPrograms { get; set; }

        public DbSet<CSR1> CSR1 { get; set; }
        public DbSet<CSR1Products1> CSR1Products1 { get; set; }
        public DbSet<CSR1Products2> CSR1Products2 { get; set; }
        public DbSet<CSR1Products3> CSR1Products3 { get; set; }
        public DbSet<CSR1Expenses> CSR1Expenses { get; set; }
        public DbSet<CSR1ApprovalDetails> CSR1ApprovalDetails { get; set; }
        public DbSet<ProgramStateBudget> ProgramStateBudgets { get; set; }
        public DbSet<ProgramStateMapping> ProgramStateMappings { get; set; }
        public DbSet<ProgramRegionBudget> ProgramRegionBudgets { get; set; }
        public DbSet<ProgramHQBudget> ProgramHQBudgets { get; set; }

        // MD Portal - Annual Budgeting master
        public DbSet<AnnualBudgeting> AnnualBudgetings { get; set; }

        // MD Portal - State Budget Management (state-wise share of an AnnualBudgeting row)
        public DbSet<StateBudgetAllocation> StateBudgetAllocations { get; set; }

        // MD Portal - Region Budget Allocation (region-wise share of a StateBudgetAllocation row)
        public DbSet<RegionBudgetAllocation> RegionBudgetAllocations { get; set; }

        // MD Portal - Headquarters Budget Allocation (HQ-wise share of a RegionBudgetAllocation row)
        public DbSet<HeadquarterBudgetAllocation> HeadquarterBudgetAllocations { get; set; }

        // MD Portal - approval/history audit trail (one per allocation level; see OnModelCreating)
        public DbSet<StateBudgetAllocationHistory> StateBudgetAllocationHistories { get; set; }
        public DbSet<RegionBudgetAllocationHistory> RegionBudgetAllocationHistories { get; set; }
        public DbSet<HeadquarterBudgetAllocationHistory> HeadquarterBudgetAllocationHistories { get; set; }

        // MD Portal - 3-level budget allocation summary (Total Budget / Allocated / Remaining
        // triple per level; see OnModelCreating) and its approval/history audit trail
        public DbSet<StateBudgetSummary> StateBudgetSummaries { get; set; }
        public DbSet<RegionBudgetSummary> RegionBudgetSummaries { get; set; }
        public DbSet<HeadquarterBudgetSummary> HeadquarterBudgetSummaries { get; set; }
        public DbSet<StateBudgetSummaryHistory> StateBudgetSummaryHistories { get; set; }
        public DbSet<RegionBudgetSummaryHistory> RegionBudgetSummaryHistories { get; set; }
        public DbSet<HeadquarterBudgetSummaryHistory> HeadquarterBudgetSummaryHistories { get; set; }
        public DbSet<RMDHQMapping> RMDHQMappings { get; set; }
        public DbSet<SanctionNumberSequence> SanctionNumberSequences { get; set; }

        public DbSet<CSR2> CSR2s => Set<CSR2>();
        public DbSet<CSR2Participant> CSR2Participants => Set<CSR2Participant>();
        public DbSet<CSR2Employee> CSR2Employees => Set<CSR2Employee>();
        public DbSet<CSR2Media> CSR2Media => Set<CSR2Media>();
        public DbSet<CSR2Expense> CSR2Expenses => Set<CSR2Expense>();
        public DbSet<CSR2ExpenseProof> CSR2ExpenseProofs => Set<CSR2ExpenseProof>();
        public DbSet<ExpenseInformation> ExpenseInformations { get; set; }
        public DbSet<CSRExceedingDaySetting> CSRExceedingDaySettings { get; set; }
        public DbSet<GpsSetting> GpsSettings { get; set; }
        public DbSet<BudgetReallocation> BudgetReallocations { get; set; }
        public DbSet<BudgetReallocationApproval> BudgetReallocationApprovals { get; set; }
        public DbSet<CropType> CropTypes => Set<CropType>();
        public DbSet<DemoDocumentation> DemoDocumentations => Set<DemoDocumentation>();
        public DbSet<CropStage> CropStages => Set<CropStage>();
        public DbSet<DemoTreatment> DemoTreatments => Set<DemoTreatment>();
        public DbSet<DemoTreatmentObservation> DemoTreatmentObservations => Set<DemoTreatmentObservation>();
        public DbSet<DemoTreatmentPhoto> DemoTreatmentPhotos => Set<DemoTreatmentPhoto>();
        public DbSet<SalesAuditRecord> SalesAuditRecords => Set<SalesAuditRecord>();
        public DbSet<SalesAuditPlanLine> SalesAuditPlanLines => Set<SalesAuditPlanLine>();
        public DbSet<SalesAuditAchievementLine> SalesAuditAchievementLines => Set<SalesAuditAchievementLine>();
        public DbSet<SalesAuditDealerMapping> SalesAuditDealerMappings => Set<SalesAuditDealerMapping>();
        public DbSet<SalesAuditDealerSale> SalesAuditDealerSales => Set<SalesAuditDealerSale>();
        public DbSet<SalesAuditMatchedInvoice> SalesAuditMatchedInvoices => Set<SalesAuditMatchedInvoice>();
        public DbSet<SalesAuditExtensionRequest> SalesAuditExtensionRequests => Set<SalesAuditExtensionRequest>();

        //// Compliance
        public DbSet<ComplianceDocumentType> ComplianceDocumentTypes => Set<ComplianceDocumentType>();
        public DbSet<ComplianceDocumentTypeField> ComplianceDocumentTypeFields => Set<ComplianceDocumentTypeField>();
        public DbSet<ComplianceSpecialty> ComplianceSpecialties => Set<ComplianceSpecialty>();
        public DbSet<ComplianceSetting> ComplianceSettings => Set<ComplianceSetting>();
        public DbSet<ComplianceSettingState> ComplianceSettingStates => Set<ComplianceSettingState>();
        public DbSet<ComplianceCertificate> ComplianceCertificates => Set<ComplianceCertificate>();
        public DbSet<ComplianceCertificateFile> ComplianceCertificateFiles => Set<ComplianceCertificateFile>();
        public DbSet<ComplianceCertificateHistory> ComplianceCertificateHistories => Set<ComplianceCertificateHistory>();
        public DbSet<ComplianceNotification> ComplianceNotifications => Set<ComplianceNotification>();

        public DbSet<CmpDocumentTypeRole> CmpDocumentTypeRoles => Set<CmpDocumentTypeRole>();
        public DbSet<CmpDocumentTypeEmployee> CmpDocumentTypeEmployees => Set<CmpDocumentTypeEmployee>();
        public DbSet<ComplianceRenewalReceiptAttachment> ComplianceRenewalReceiptAttachments => Set<ComplianceRenewalReceiptAttachment>();
        //// Notifications
        public DbSet<NotificationMessage> NotificationMessages => Set<NotificationMessage>();
        public DbSet<NotificationAttachment> NotificationAttachments => Set<NotificationAttachment>();
        public DbSet<NotificationDevice> NotificationDevices => Set<NotificationDevice>();
        public DbSet<NotificationApiClient> NotificationApiClients => Set<NotificationApiClient>();
        public DbSet<NotificationAdminAction> NotificationAdminActions => Set<NotificationAdminAction>();
    }
}
