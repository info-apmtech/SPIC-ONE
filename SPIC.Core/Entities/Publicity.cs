using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace SPIC.Core.Entities
{
    // Publicity Material Tracking (2026-11-08, docs/publicity-tracking-plan.md).
    // One request (indent) for one material of one product, approved RM -> SMD -> SMM ->
    // ADMIN-MD CS -> DGM-MD CS, then shipped in one or more dispatches (original vendor dispatch,
    // re-initiation from the vendor, or an inter-HQ stock transfer) that the RMDO acknowledges.
    // Everything that is a number on the screens (shortage, excess, usable, outstanding) is
    // computed from the dispatch + acknowledgement rows, never stored twice.

    public enum PublicityStage
    {
        IndentCreation = 0, RmReview = 1, SmdReview = 2, SmmReview = 3, AdminMdCsReview = 4, DgmMdCsReview = 5,
        Dispatch = 6, Delivery = 7, Acknowledgement = 8, ExceptionHandling = 9, ReInitiation = 10,
        InterHqTransfer = 11, TransferCreation = 12, Completed = 13,
        // 2026-11-27: every delivery shortage/damage is resolved but a reported excess still needs
        // ADMIN-MD-CS to click "Verify Excess Stock" - distinct from ExceptionHandling (an unresolved
        // SHORTAGE still needing a replacement) and from Completed (nothing left to do at all).
        // Appended at the end - never renumber existing values, they're persisted as plain ints.
        ExcessVerification = 14
    }

    public enum PublicityStatus
    {
        Draft = 0, PendingApproval = 1, PendingFinalApproval = 2, FinalApproved = 3, InDispatch = 4,
        Delivered = 5, AcknowledgementPending = 6, ExceptionRaised = 7, ReInitiationInProgress = 8,
        TransferInProgress = 9, ExceptionResolved = 10, Completed = 11, Rejected = 12, TransferOrderReceived = 13, Returned = 14,
        // 2026-11-27: pairs with PublicityStage.ExcessVerification above - appended at the end, same reason.
        ExcessVerificationPending = 15,
        // 2026-11-30: final approval completed, but every approved product/line quantity is 0 - there
        // is nothing to dispatch, so the request closes immediately instead of waiting in
        // FinalApproved/Dispatch forever (CreateDispatch already rejects a zero quantity). Stage is
        // set to Completed alongside this, exactly like a normal Completed request, so Stage-only
        // checks (e.g. BuildHistory's "stage not reached yet" sequence) need no changes.
        NoDispatchRequired = 16
    }

    public enum PublicityDispatchKind { Original = 0, ReInitiation = 1, Transfer = 2 }

    public enum PublicityDispatchStatus
    {
        TransferRequested = 0, ProofSubmitted = 1, Dispatched = 2, InTransit = 3, Delivered = 4, Acknowledged = 5
    }

    public enum PublicityFileKind
    {
        Design = 0, DispatchDocument = 1, TransportSlip = 2, EWayBill = 3, AckPhoto = 4, CourierProof = 5, Other = 6, NoteApproval = 7
    }

    public enum PublicityNotificationType { StockTransfer = 0, Exception = 1, Approval = 2, Dispatch = 3, General = 4 }

    // A Region as a whole is signed off by its state-level approver (SMD today) independently of
    // any single request's own Stage/Status - neither enum above has a "this whole region is done"
    // member, and none should: Stage/Status are per-REQUEST concepts. ZeroConfirmed exists
    // specifically for a Region that genuinely has no eligible requests this round - see
    // PublicityController.ConfirmZeroRegion's own doc comment for why this can never be inferred
    // automatically from "no rows appeared".
    // RmZeroSubmitted is when the Region's RM explicitly submitted Zero Requirement, awaiting SMD finalization.
    public enum PublicityRegionFinalizationStatus { Approved = 0, ZeroConfirmed = 1, RmZeroSubmitted = 2 }

    // Publicity Material Master (2026-11-26): Specific Product materials go through the
    // Excel-import + per-SKU-quantity flow (PublicityForm's ShowBulk); General Product materials
    // (and Gift Articles, which reuses the General list - see PublicityForm's GiftMode) go through
    // plain manual entry. Pre-existing rows (seeded before this Category column existed) default to
    // General, since that is the least disruptive bucket for materials that were previously shown to
    // both flows undifferentiated.
    public enum PublicityMaterialCategory { Specific = 0, General = 1 }

    public class PublicityMaterialType
    {
        public int Id { get; set; }
        [MaxLength(100)] public string Name { get; set; } = "";
        [MaxLength(30)] public string? Code { get; set; }
        public bool IsActive { get; set; } = true;
        public int SortOrder { get; set; }
        public PublicityMaterialCategory Category { get; set; } = PublicityMaterialCategory.General;
    }

    public class PublicityRequest
    {
        public int Id { get; set; }
        [MaxLength(30)] public string IndentNo { get; set; } = "";
        public int MaterialTypeId { get; set; }
        public PublicityMaterialType? MaterialType { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
        public int OriginalQuantity { get; set; }
        [MaxLength(100)] public string? RequestedByUserId { get; set; }
        [MaxLength(200)] public string? RequestedByName { get; set; }
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HeadquarterId { get; set; }
        public string? Remarks { get; set; }
        public PublicityStage Stage { get; set; }
        public PublicityStatus Status { get; set; }
        [MaxLength(100)] public string CreatedByUserId { get; set; } = "";
        [MaxLength(200)] public string? CreatedByName { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? SubmittedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public bool IsDeleted { get; set; }
        public bool IsGiftArticle { get; set; }
        // Request-level review sign-off at the SMD stage - distinct from Region-level approval
        // (PublicityRegionFinalization below): a Region can only be approved once every one of its
        // currently-eligible requests has this set. Cleared automatically whenever the request is
        // edited afterward (see PublicityController.ReviewOneAsync's "edit" branch), so a changed
        // request always requires a fresh look before the Region can be (re-)approved.
        public DateTime? SmdReviewedAt { get; set; }
        [MaxLength(200)] public string? SmdReviewedByName { get; set; }
        public List<PublicityDispatch> Dispatches { get; set; } = new();
        public List<PublicityEvent> Events { get; set; } = new();
        public List<PublicityRequestItem> Items { get; set; } = new();
        public List<PublicityRequestLocation> Locations { get; set; } = new();
    }

    /// <summary>One product line item within a parent PublicityRequest (used primarily for Specific Product
    /// multi-item requests from Excel import, where one Indent contains multiple products).</summary>
    public class PublicityRequestItem
    {
        public int Id { get; set; }
        public int RequestId { get; set; }
        public PublicityRequest? Request { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
        public int OriginalQuantity { get; set; }
    }

    /// <summary>One authorized Headquarter a "Region/HQ All" request was raised against ("All
    /// Headquarters" ticket, 2026-12-16 redesign). The parent PublicityRequest's own StateId/RegionId/
    /// HeadquarterId stay populated with the FIRST selected location (the "representative" location) -
    /// every existing single-HQ consumer (dispatch destination, notifications, excess/transfer
    /// matching, next-approver resolution, exports) keeps reading those three scalar fields completely
    /// unchanged, working correctly because that representative location is a genuine, real location
    /// the request was actually raised for. This child table is the ADDITIONAL, authoritative record of
    /// every OTHER location also selected - consulted only by code that must show or scope by the
    /// request's FULL location set (list/detail display, ScopedAsync visibility, List filters).
    /// A single-location request (the overwhelmingly common case, and every pre-existing request) has
    /// no rows here at all - code that reads Locations must fall back to the parent's own StateId/
    /// RegionId/HeadquarterId when this collection is empty, never assume at least one row exists.</summary>
    public class PublicityRequestLocation
    {
        public int Id { get; set; }
        public int RequestId { get; set; }
        public PublicityRequest? Request { get; set; }
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HeadquarterId { get; set; }
    }

    /// <summary>One Region's sign-off for its state-level approver's review pass - either every
    /// currently-eligible request in the Region has been reviewed and the Region itself approved as
    /// a block, or the Region has been explicitly confirmed to have zero requirements this round.
    /// One row per (StateId, RegionId) - re-finalizing overwrites the previous row (see
    /// PublicityController's ApproveRegion/ConfirmZeroRegion), so this always reflects the CURRENT
    /// finalization, not a history of every past one; PublicityEvent already owns per-request audit
    /// history, this is deliberately not a duplicate of it.
    ///
    /// Staleness (a Region finalized earlier, then new/unreviewed work appeared for it since) is
    /// never computed from this row directly - PublicityController's Consolidation() always
    /// re-derives "is this Region's finalization still accurate" from live request data (any
    /// currently-eligible request with SmdReviewedAt == null, or anything still short of the SMD
    /// stage, invalidates it) every time the page loads. There is no "cycle"/"batch" concept
    /// anywhere in this module (confirmed - no such field exists on PublicityRequest), so this
    /// row's validity is always judged against present-moment data, not a closed period.
    ///
    /// SubmittedAt marks a DIFFERENT thing from staleness: once PublicityController.ReviewBulk
    /// successfully forwards this Region's work to SMM, every one of its once-eligible requests has
    /// moved past SmdReview - so a fresh page load would otherwise see 0 currently-eligible requests
    /// and, for an Approved row, wrongly treat that as "nothing happened yet" rather than "already
    /// submitted". SubmittedAt records that this row's Approved/ZeroConfirmed decision was already
    /// acted on, without deleting the row (FinalizedByName/FinalizedAt stay as the only record of who
    /// reviewed/declared this Region, since neither ApproveRegion, ConfirmZeroRegion nor
    /// FinalizeZeroRegion write a PublicityEvent of their own). Any later explicit SMD/RM action on
    /// this Region (a fresh ApproveRegion/ConfirmZeroRegion/FinalizeZeroRegion call, meaning a
    /// genuinely new round) resets it back to null - see UpsertRegionFinalizationAsync.</summary>
    public class PublicityRegionFinalization
    {
        public int Id { get; set; }
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public PublicityRegionFinalizationStatus Status { get; set; }
        [MaxLength(100)] public string FinalizedByUserId { get; set; } = "";
        [MaxLength(200)] public string? FinalizedByName { get; set; }
        public DateTime FinalizedAt { get; set; } = DateTime.Now;
        public DateTime? SubmittedAt { get; set; }
    }

    /// <summary>One shipment towards <see cref="RequestId"/>. A Transfer is sourced from another
    /// HQ's excess (<see cref="SourceRequestId"/>) and needs that HQ's courier proof first.</summary>
    public class PublicityDispatch
    {
        public int Id { get; set; }
        [MaxLength(30)] public string DispatchNo { get; set; } = "";
        public int RequestId { get; set; }
        public PublicityRequest? Request { get; set; }
        public PublicityDispatchKind Kind { get; set; }
        public PublicityDispatchStatus Status { get; set; }
        [MaxLength(200)] public string? VendorName { get; set; }
        public int? SourceHqId { get; set; }
        public int? SourceRequestId { get; set; }
        // DestinationAddress stays the free-text field actually shown everywhere (PubDispatchCard,
        // dispatch history) - CreateDispatch now always COMPOSES it from the selected
        // PublicityDeliveryAddress's fields at the moment of creation, so it is already the
        // immutable snapshot the business requires: a later edit to the address book (there is no
        // edit endpoint today, but even if one existed) can never retroactively change what this
        // dispatch's own row says, because this is a copy, not a live reference.
        [MaxLength(500)] public string? DestinationAddress { get; set; }
        // The structured reference, kept alongside the text snapshot above purely for reporting/
        // filtering by address book entry - never read back to regenerate DestinationAddress.
        public int? DeliveryAddressId { get; set; }
        public PublicityDeliveryAddress? DeliveryAddress { get; set; }
        public int Quantity { get; set; }
        [MaxLength(150)] public string? Transporter { get; set; }
        [MaxLength(100)] public string? TrackingNo { get; set; }
        [MaxLength(50)] public string? VehicleNo { get; set; }
        [MaxLength(100)] public string? ResponsibleUserId { get; set; }
        [MaxLength(200)] public string? ResponsibleName { get; set; }
        [MaxLength(60)] public string? ResponsibleRole { get; set; }
        public DateTime? DispatchDate { get; set; }
        public DateTime? ExpectedDeliveryDate { get; set; }
        [MaxLength(200)] public string? CurrentLocation { get; set; }
        public DateTime? InTransitAt { get; set; }
        public DateTime? DeliveredAt { get; set; }
        public string? Remarks { get; set; }
        [MaxLength(100)] public string? CreatedByUserId { get; set; }
        [MaxLength(200)] public string? CreatedByName { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        [MaxLength(200)] public string? ProofByName { get; set; }
        public DateTime? ProofAt { get; set; }
        public PublicityAcknowledgement? Acknowledgement { get; set; }
        public List<PublicityDispatchItem> Items { get; set; } = new();
    }

    /// <summary>Item-level dispatch quantity tracking for multi-item requests.</summary>
    public class PublicityDispatchItem
    {
        public int Id { get; set; }
        public int DispatchId { get; set; }
        public PublicityDispatch? Dispatch { get; set; }
        public int? RequestItemId { get; set; }
        public PublicityRequestItem? RequestItem { get; set; }
        public int ProductId { get; set; }
        public int DispatchedQty { get; set; }
        public int ReceivedQty { get; set; }
        public int DamagedQty { get; set; }
        // Per-product acknowledgement remarks (2026-11-27, product-wise acknowledgement feature) -
        // the only field this already-migrated, previously-unused table was missing; IsDamaged is
        // deliberately NOT a persisted column - DamagedQty > 0 already reconstructs it losslessly.
        public string? Remarks { get; set; }
    }

    public class PublicityAcknowledgement
    {
        public int Id { get; set; }
        public int DispatchId { get; set; }
        public PublicityDispatch? Dispatch { get; set; }
        public int RequestId { get; set; }
        public int ReceivedQty { get; set; }
        public bool IsDamaged { get; set; }
        public int DamagedQty { get; set; }
        [MaxLength(100)] public string? AcknowledgedByUserId { get; set; }
        [MaxLength(200)] public string? AcknowledgedByName { get; set; }
        public string? Remarks { get; set; }
        public bool IsDraft { get; set; } = true;
        public DateTime? SubmittedAt { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>Every file of the module: design file, dispatch documents, ack photos, courier proof.</summary>
    public class PublicityFile
    {
        public int Id { get; set; }
        public int RequestId { get; set; }
        public int? DispatchId { get; set; }
        public int? RequestItemId { get; set; }
        public PublicityFileKind Kind { get; set; }
        [MaxLength(260)] public string FileName { get; set; } = "";
        [MaxLength(500)] public string Path { get; set; } = "";
        public long SizeBytes { get; set; }
        [MaxLength(200)] public string? UploadedByName { get; set; }
        public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>A reusable, saved shipping destination for Publicity dispatches (e.g. a regional
    /// office) - a small Publicity-specific address book, not a duplicate of any employee/customer
    /// personal-address record (confirmed none existed anywhere in SPIC.Core to reuse). Selecting one
    /// for a dispatch copies its fields into that PublicityDispatch's own DestinationAddress text at
    /// that moment (see PublicityDispatch.DestinationAddress's doc comment) - this row itself may be
    /// edited/deactivated later without touching any dispatch already created against it.</summary>
    public class PublicityDeliveryAddress
    {
        public int Id { get; set; }
        [MaxLength(150)] public string AddressLabel { get; set; } = "";
        [MaxLength(200)] public string RecipientName { get; set; } = "";
        [MaxLength(150)] public string? ContactPerson { get; set; }
        [MaxLength(15)] public string MobileNumber { get; set; } = "";
        [MaxLength(300)] public string AddressLine1 { get; set; } = "";
        [MaxLength(300)] public string? AddressLine2 { get; set; }
        [MaxLength(150)] public string? Landmark { get; set; }
        public int StateId { get; set; }
        public int? DistrictId { get; set; }
        [MaxLength(150)] public string City { get; set; } = "";
        [MaxLength(6)] public string PinCode { get; set; } = "";
        public bool IsActive { get; set; } = true;
        [MaxLength(100)] public string CreatedByUserId { get; set; } = "";
        [MaxLength(200)] public string? CreatedByName { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        [MaxLength(100)] public string? UpdatedByUserId { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }

    /// <summary>Approval history + timeline: one row per action.</summary>
    public class PublicityEvent
    {
        public int Id { get; set; }
        public int RequestId { get; set; }
        public PublicityRequest? Request { get; set; }
        public int? DispatchId { get; set; }
        public PublicityStage Stage { get; set; }
        [MaxLength(40)] public string Action { get; set; } = "";
        [MaxLength(100)] public string? ActorUserId { get; set; }
        [MaxLength(200)] public string? ActorName { get; set; }
        [MaxLength(60)] public string? ActorRole { get; set; }
        public string? Remarks { get; set; }
        public DateTime At { get; set; } = DateTime.UtcNow;
    }

    /// <summary>In-app notice. Delivered to a user, or to a role (optionally limited to one HQ).</summary>
    public class PublicityNotification
    {
        public int Id { get; set; }
        public PublicityNotificationType Type { get; set; }
        [MaxLength(100)] public string? TargetUserId { get; set; }
        public AppRole? TargetRole { get; set; }
        public int? TargetHqId { get; set; }
        [MaxLength(200)] public string Title { get; set; } = "";
        [MaxLength(500)] public string Message { get; set; } = "";
        [MaxLength(300)] public string? SubText { get; set; }
        public int RequestId { get; set; }
        public int? DispatchId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? ReadAt { get; set; }
    }
}
