using System;
using System.Collections.Generic;
using SPIC.Core.Entities;

namespace SPIC.Core.DTOs
{
    // Publicity Material Tracking contract (api/Publicity, PublicityController).
    //   GET  lookups                         materials, products, couriers, people, my location
    //   GET  requests/stats | requests       KPI cards | filtered, paged list
    //   GET  requests/{id}                   full details (timeline, history, dispatches, acks, files)
    //   POST requests  PUT requests/{id}     draft / submit (Submit = true)
    //   DELETE requests/{id}                 draft only
    //   POST requests/{id}/files?kind=       upload (design file, dispatch docs, ack photos, proof)
    //   DELETE files/{id}                    GET file/{*path} (access_token allowed)
    //   POST requests/{id}/review            approver action (RM, SMD, SMM, MD Admin, MD HOD)
    //   POST requests/{id}/dispatches        admin: vendor / re-initiation dispatch or HQ transfer order
    //   POST dispatches/{id}/status          admin: in transit / delivered / confirm a transfer
    //   POST dispatches/{id}/proof           source RMDO: courier proof for a transfer order
    //   POST dispatches/ocr                  courier receipt -> transporter, AWB, date
    //   PUT  dispatches/{id}/ack             destination RMDO: acknowledgement (draft / submit)
    //   GET  notifications | notifications/{id}   POST notifications/{id}/read

    public sealed class PubOption
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>A Region/Headquarter option for the Publicity Request create form and list filter bar,
    /// role-scoped server-side (PublicityController's request-regions/request-headquarters endpoints -
    /// never the unrelated, unscoped api/RMDHQMapping lookups). <see cref="IsAll"/> marks the synthetic
    /// "All Regions"/"All Headquarters" row, carrying <see cref="PublicityScope.AllSentinel"/> as its Id -
    /// a value that is never a real Region/Headquarter row and is never persisted onto a request; it only
    /// ever means "expand to every authorized id" at submission time, resolved and re-validated server-side.</summary>
    public sealed class PubRequestLocationOption
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public bool IsAll { get; set; }
    }

    /// <summary>The one frontend-only sentinel used by the Region/Headquarter "All" dropdown option
    /// everywhere in the Publicity Request module - never a real database id, never written to
    /// PublicityRequest.RegionId/HeadquarterId (both remain plain, FK-validated, non-nullable ints).</summary>
    public static class PublicityScope
    {
        public const int AllSentinel = -1;
    }

    /// <summary>Materials lookup row - like PubOption, plus Category so PublicityForm can filter the
    /// one active-materials list into Specific Product / General Product (Gift Articles reuses the
    /// General bucket) without a second API call.</summary>
    public sealed class PubMaterialOption
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public PublicityMaterialCategory Category { get; set; }
    }

    /// <summary>Publicity Material Master grid row (ADMIN-MD CS only) - every material regardless of
    /// active status, since deactivated ones must still be visible/manageable here even though
    /// PubLookupsDto.Materials (used by request creation) only ever returns active ones.</summary>
    public sealed class PubMaterialAdminDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public PublicityMaterialCategory Category { get; set; }
        public bool IsActive { get; set; }
        public int SortOrder { get; set; }
    }

    public sealed class PubMaterialUpsertDto
    {
        public string Name { get; set; } = "";
        public PublicityMaterialCategory Category { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public sealed class PubPerson
    {
        public string UserId { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Role { get; set; }
    }

    public sealed class PubLookupsDto
    {
        public List<PubMaterialOption> Materials { get; set; } = new();
        public List<PubOption> Products { get; set; } = new();
        public List<string> Couriers { get; set; } = new();
        public List<string> Vendors { get; set; } = new();
        public List<PubPerson> People { get; set; } = new();
        public string? MyUserId { get; set; }
        public string? MyName { get; set; }
        public int MyStateId { get; set; }
        public int MyRegionId { get; set; }
        public int MyHqId { get; set; }
        public string? MyScope { get; set; }
    }

    public sealed class PubStatsDto
    {
        public int Total { get; set; }
        public int Draft { get; set; }
        public int PendingApproval { get; set; }
        public int FinalApproved { get; set; }
        public int InDispatch { get; set; }
        public int AckPending { get; set; }
        public int Completed { get; set; }
        public int Exception { get; set; }
        public int PendingMine { get; set; }
        public int ApprovedByMe { get; set; }
        public int Returned { get; set; }
        public int FinalApproval { get; set; }
        public int WithDgm { get; set; }
        public int DispatchPending { get; set; }
        public int PublicityMaterialCount { get; set; }
        public int GiftArticlesCount { get; set; }
    }

    public sealed class PubRequestItemDto
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public string ProductName { get; set; } = "";
        public int Quantity { get; set; }
        public int OriginalQuantity { get; set; }
        public int? DesignFileId { get; set; }
        public string? DesignFileName { get; set; }
        public string? DesignFilePath { get; set; }
        public long DesignFileSizeBytes { get; set; }
    }

    public sealed class PubRowDto
    {
        public int Id { get; set; }
        public string IndentNo { get; set; } = "";
        public string Product { get; set; } = "";
        public string Material { get; set; } = "";
        public int Quantity { get; set; }
        public string Hq { get; set; } = "";
        public PublicityStage Stage { get; set; }
        public PublicityStatus Status { get; set; }
        public string? StatusNote { get; set; }
        public string State { get; set; } = "";
        public string Region { get; set; } = "";
        public int OriginalQuantity { get; set; }
        public bool AwaitingMe { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedByName { get; set; }
        public int ItemCount { get; set; }
        public int DesignFilesCount { get; set; }
        public PublicityMaterialCategory MaterialCategory { get; set; }
        public bool IsGiftArticle { get; set; }
        public string? ExceptionType { get; set; }
        public List<PubRequestItemDto> Items { get; set; } = new();
        public List<PubLocationDto> Locations { get; set; } = new();
        // Who actually performed the RM-stage "Approved" action on this request - resolved from the
        // existing PublicityEvent audit trail (Action="Approved", Stage=RmReview), never from the
        // Region's CURRENT RM assignment (that could be a different person than whoever approved
        // this specific request historically). Null if that event can't be found (e.g. a request
        // created directly past RmReview by a chain role) - the UI must show the plain "Approved by
        // RM" label in that case, never a fabricated name.
        public string? RmApprovedByName { get; set; }
        // Request-level sign-off at the SMD stage - see PublicityRequest.SmdReviewedAt's own doc
        // comment. Null means not yet reviewed.
        public DateTime? SmdReviewedAt { get; set; }
        public string? SmdReviewedByName { get; set; }
    }

    // Display-only status for a Region's current state in the SMD consolidation screen - computed
    // fresh from live request data (+ any PublicityRegionFinalization row) every time, never stored
    // as its own column anywhere. See PublicityController.Consolidation() for the derivation and
    // PublicityRegionFinalization's doc comment for why staleness is always re-checked live.
    // PendingReview specifically means "the responsible RM has not completed a submission" (no
    // eligible request has reached SMD yet, whether because nothing was ever raised or because some
    // of the Region's requests are still sitting at RM review) - distinct from Submitted, where the
    // RM's submission is complete and SMD simply hasn't started reviewing it yet. ZeroSubmittedByRm
    // means the RM has explicitly submitted Zero Requirement, awaiting SMD finalization. ZeroConfirmed
    // means SMD has finalized/acknowledged the zero requirement.
    // SubmittedToSmm means this Region's Approved/ZeroConfirmed decision has already been forwarded
    // to SMM (PublicityRegionFinalization.SubmittedAt is set) and nothing new has arrived for it
    // since - distinct from Approved/ZeroConfirmed so an already-submitted Region never keeps
    // counting toward RegionsFinalized or re-enabling "Approve & Submit to SMM" for a closed round.
    public enum PubRegionStatus { PendingReview = 0, InReview = 1, Reviewed = 2, Approved = 3, ZeroConfirmed = 4, Submitted = 5, ZeroSubmittedByRm = 6, SubmittedToSmm = 7 }

    public sealed class PubPageDto
    {
        public List<PubRowDto> Items { get; set; } = new();
        public int Total { get; set; }
    }

    public sealed class PubUpsertDto
    {
        public int MaterialTypeId { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
        public string? RequestedByUserId { get; set; }
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HeadquarterId { get; set; }
        public string? Remarks { get; set; }
        public bool Submit { get; set; }
        public bool IsGiftArticle { get; set; }

        /// <summary>Set only when the caller picked "All Regions" and/or "All Headquarters" and the
        /// client has already resolved that to a concrete set of headquarter ids (PublicityController
        /// re-validates every one of them against the caller's own authorized scope - this list is never
        /// trusted as-is). Null/empty means the normal single-location path: StateId/RegionId/
        /// HeadquarterId above are used exactly as before, byte-identical to existing behavior.</summary>
        public List<int>? HeadquarterIds { get; set; }
    }

    /// <summary>One parsed, not-yet-saved row from a "Specific Product" Excel import - the client
    /// shows/edits these in the Request Items table before anything is persisted.</summary>
    public sealed class PubBulkImportRowDto
    {
        public int RowNumber { get; set; }
        public string? ProductName { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
        public string? Error { get; set; }
    }

    public sealed class PubBulkItemDto
    {
        public int ProductId { get; set; }
        public int Quantity { get; set; }
    }

    /// <summary>"Specific Product" bulk create - ONE parent PublicityRequest plus one PublicityRequestItem
    /// child per Item (see PublicityController.CreateBulk).</summary>
    public sealed class PubBulkUpsertDto
    {
        public int MaterialTypeId { get; set; }
        public string? RequestedByUserId { get; set; }
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HeadquarterId { get; set; }
        public string? Remarks { get; set; }
        public bool Submit { get; set; }
        public List<PubBulkItemDto> Items { get; set; } = new();

        /// <summary>Same "All Regions"/"All Headquarters" resolved-ids signal as PubUpsertDto.
        /// HeadquarterIds - null/empty means the normal single-location path (StateId/RegionId/
        /// HeadquarterId above, exactly as before); set means every imported Excel row is associated
        /// with every one of these Headquarters under the SAME one parent request, never a separate
        /// request per HQ.</summary>
        public List<int>? HeadquarterIds { get; set; }
    }

    public sealed class PubBulkCreatedItemDto
    {
        public int Id { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
    }

    public sealed class PubBulkCreatedDto
    {
        public int Id { get; set; }
        public string IndentNo { get; set; } = "";
        public int TotalQuantity { get; set; }
        public List<PubBulkCreatedItemDto> Items { get; set; } = new();
    }

    /// <summary>One row of a Specific Product (multi-item) request's edit payload - PUT
    /// requests/{id}/items (PublicityController.UpdateItems). Id null = a new item to add; Id set
    /// but missing from the submitted list = that item is deleted. Reuses PubBulkCreatedDto/
    /// PubBulkCreatedItemDto as the response shape (same {Id, ProductId, Quantity} per item needed
    /// to attach a freshly-picked design file to the right - possibly newly created - item id).</summary>
    public sealed class PubItemUpdateDto
    {
        public int? Id { get; set; }
        public int ProductId { get; set; }
        public int Quantity { get; set; }
    }

    public sealed class PubItemsUpdateDto
    {
        public List<PubItemUpdateDto> Items { get; set; } = new();
    }

    /// <summary>One node of a stepper. State: 0 pending, 1 current, 2 done, 3 warning.</summary>
    public sealed class PubStepDto
    {
        public string Label { get; set; } = "";
        public string? Pill { get; set; }
        public string? Note { get; set; }
        public DateTime? At { get; set; }
        public int State { get; set; }
        // Only the delivery timeline's "In Transit" step sets this - a request/approval-chain
        // timeline step never does, so PubStepper's generic checkmark icon is unaffected everywhere
        // else. Rendered as a spinning loading icon ONLY while State == 1 (current/active); once the
        // step moves to done (acknowledged) or this is simply a different step, it's inert.
        public bool UseSpinner { get; set; }
    }

    public sealed class PubHistoryDto
    {
        public string Stage { get; set; } = "";
        public string Action { get; set; } = "Not Started";
        public string? By { get; set; }
        public string? Role { get; set; }
        public DateTime? At { get; set; }
        public string? Remarks { get; set; }
        public int State { get; set; }
    }

    public sealed class PubFileDto
    {
        public int Id { get; set; }
        public int? DispatchId { get; set; }
        public int? RequestItemId { get; set; }
        public PublicityFileKind Kind { get; set; }
        public string FileName { get; set; } = "";
        public string Path { get; set; } = "";
        public long SizeBytes { get; set; }
        public string? UploadedByName { get; set; }
        public DateTime UploadedAt { get; set; }
    }

    public sealed class PubAckDto
    {
        public int Id { get; set; }
        public int ReceivedQty { get; set; }
        public bool IsDamaged { get; set; }
        public int DamagedQty { get; set; }
        public int ShortageQty { get; set; }
        public int ExcessQty { get; set; }
        public string? AcknowledgedByUserId { get; set; }
        public string? AcknowledgedByName { get; set; }
        public string? Remarks { get; set; }
        public bool IsDraft { get; set; }
        public DateTime? SubmittedAt { get; set; }
        public string ExceptionType { get; set; } = "None";
    }

    public sealed class PubDispatchItemDto
    {
        public int Id { get; set; }
        public int? RequestItemId { get; set; }
        public int ProductId { get; set; }
        public string ProductName { get; set; } = "";
        public int DispatchedQty { get; set; }
        public int ReceivedQty { get; set; }
        public int DamagedQty { get; set; }
        public string? Remarks { get; set; }
        // Shortage and damage are kept separate (2026-11-27 product-wise acknowledgement spec) - a
        // damaged unit was still RECEIVED, so it must never reduce Shortage; the previous
        // "- DamagedQty" term here was dead code (this DTO was never populated before this feature),
        // so correcting it now carries no behavioral regression.
        public int ShortageQty => Math.Max(0, DispatchedQty - ReceivedQty);
        public int ExcessQty => Math.Max(0, ReceivedQty - DispatchedQty);
        // 2026-11-27 fix: usable-based figures (net of DamagedQty) for the Exception Summary's
        // aggregate totals - a damaged unit was received but is not transferable, so it must not
        // read as "Excess" nor mask a real "Shortage". ShortageQty/ExcessQty above are left untouched
        // (preserved as the gross, per-row audit figures).
        public int UsableShortageQty => Math.Max(0, DispatchedQty - (ReceivedQty - DamagedQty));
        public int UsableExcessQty => Math.Max(0, (ReceivedQty - DamagedQty) - DispatchedQty);
        // A real settable property (not computed from DamagedQty) so the client's Good/Damaged radio
        // can @bind directly to it, same pattern as PubAckUpsertDto.IsDamaged - the server always
        // populates it as DamagedQty > 0 when building this DTO, so it never actually disagrees with
        // DamagedQty for data that came from the server.
        public bool IsDamaged { get; set; }
        public string ExceptionType
        {
            get
            {
                var parts = new List<string>();
                if (ShortageQty > 0) parts.Add("Shortage");
                if (ExcessQty > 0) parts.Add("Excess");
                if (DamagedQty > 0) parts.Add("Damage");
                return parts.Count == 0 ? "None" : string.Join(" + ", parts);
            }
            set { }
        }
    }

    public sealed class PubDispatchDto
    {
        public int Id { get; set; }
        public string DispatchNo { get; set; } = "";
        public int RequestId { get; set; }
        public string RequestIndentNo { get; set; } = "";
        public PublicityDispatchKind Kind { get; set; }
        public PublicityDispatchStatus Status { get; set; }
        public string SourceName { get; set; } = "";
        public int? SourceHqId { get; set; }
        public int? SourceRequestId { get; set; }
        public string? SourceIndentNo { get; set; }
        public string DestinationHq { get; set; } = "";
        public string? DestinationState { get; set; }
        public string? DestinationRegion { get; set; }
        public string? DestinationAddress { get; set; }
        public int? DeliveryAddressId { get; set; }
        public int Quantity { get; set; }
        public string? Transporter { get; set; }
        public string? TrackingNo { get; set; }
        public string? VehicleNo { get; set; }
        public string? ResponsibleUserId { get; set; }
        public string? ResponsibleName { get; set; }
        public string? ResponsibleRole { get; set; }
        public DateTime? DispatchDate { get; set; }
        public DateTime? ExpectedDeliveryDate { get; set; }
        public string? CurrentLocation { get; set; }
        public DateTime? DeliveredAt { get; set; }
        public string? Remarks { get; set; }
        public string? CreatedByName { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? ProofByName { get; set; }
        public DateTime? ProofAt { get; set; }
        public PubAckDto? Ack { get; set; }
        public List<PubStepDto> Steps { get; set; } = new();
        public List<PubFileDto> Files { get; set; } = new();
        public List<PubDispatchItemDto> Items { get; set; } = new();
        public string? Product { get; set; }
        public string? Material { get; set; }
        public int? SourceProductExcess { get; set; }
        public int? SourceProductAvailableExcess { get; set; }
        public bool CanAcknowledge { get; set; }
        public bool CanSubmitProof { get; set; }
    }

    public sealed class PubSummaryDto
    {
        public int Requested { get; set; }
        public int Dispatched { get; set; }
        public int OriginalDispatched { get; set; }
        public int OriginalReceived { get; set; }
        public int ReplacementDispatched { get; set; }
        public int ReplacementReceived { get; set; }
        public int Received { get; set; }
        public int Damaged { get; set; }
        public int Shortage { get; set; }
        // 2026-11-27 fix: Excess is now always the USABLE excess (ReceivedQty - DamagedQty, net of
        // damaged stock) - damaged items were never eligible for transfer and must not inflate what
        // looks transferable. GrossExcess preserves the old pre-damage-adjustment figure (ReceivedQty
        // alone) purely for audit/reporting - nothing reads it for stock/transfer/completion decisions.
        public int Excess { get; set; }
        public int GrossExcess { get; set; }
        public int Usable { get; set; }
        public int Outstanding { get; set; }
        public int TransferredOut { get; set; }
        public string ExceptionType { get; set; } = "None";
        public string ExceptionStatus { get; set; } = "None";
        public string MaterialCondition { get; set; } = "-";
        public bool ExcessVerified { get; set; }
        public DateTime? ExcessVerifiedAt { get; set; }
        public string? ExcessVerifiedByName { get; set; }
    }

    public sealed class PubDetailDto
    {
        public int Id { get; set; }
        public string IndentNo { get; set; } = "";
        public PublicityStage Stage { get; set; }
        public PublicityStatus Status { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public PublicityMaterialCategory MaterialCategory { get; set; }
        public bool IsGiftArticle { get; set; }
        public int MaterialTypeId { get; set; }
        public string Material { get; set; } = "";
        public int ProductId { get; set; }
        public string Product { get; set; } = "";
        public int Quantity { get; set; }
        public string? RequestedByUserId { get; set; }
        public string? RequestedByName { get; set; }
        public string? RequestedByRole { get; set; }
        public string? OwnerName { get; set; }
        public string? OwnerRole { get; set; }
        public string OwnerCaption { get; set; } = "Current Approver";
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public int HeadquarterId { get; set; }
        public string State { get; set; } = "";
        public string Region { get; set; } = "";
        public string Hq { get; set; } = "";
        public List<PubLocationDto> Locations { get; set; } = new();
        public string? Remarks { get; set; }
        public bool CanEdit { get; set; }
        public bool CanReview { get; set; }
        public bool CanDispatch { get; set; }
        public bool CanResolve { get; set; }
        public DateTime? SmdReviewedAt { get; set; }
        public string? SmdReviewedByName { get; set; }
        public string? ExceptionRaisedBy { get; set; }
        public DateTime? ExceptionRaisedAt { get; set; }
        public string? ExceptionRemarks { get; set; }
        public string? ExceptionResolvedBy { get; set; }
        public DateTime? ExceptionResolvedAt { get; set; }
        public string? ExceptionResolvedRemarks { get; set; }
        /// <summary>Latest remarks an approver entered (the "Additional Remarks" card).</summary>
        public string? ApproverRemarks { get; set; }
        public List<string> KnownAddresses { get; set; } = new();
        /// <summary>Other HQs' requests for the same product + material that still hold excess (transfer sources).</summary>
        public List<PubExcessDto> ExcessSources { get; set; } = new();
        public List<PubStepDto> Timeline { get; set; } = new();
        public List<PubHistoryDto> History { get; set; } = new();
        public List<PubFileDto> Files { get; set; } = new();
        public List<PubRequestItemDto> Items { get; set; } = new();
        public List<PubDispatchDto> Dispatches { get; set; } = new();
        public List<PubDispatchDto> OutgoingTransfers { get; set; } = new();
        public PubSummaryDto Summary { get; set; } = new();
    }

    public sealed class PubLocationDto
    {
        public int StateId { get; set; }
        public string State { get; set; } = "";
        public int RegionId { get; set; }
        public string Region { get; set; } = "";
        public int HeadquarterId { get; set; }
        public string Hq { get; set; } = "";
    }

    public sealed class PubExcessDto
    {
        public int RequestId { get; set; }
        public string IndentNo { get; set; } = "";
        public string Hq { get; set; } = "";
        public int StateId { get; set; }
        public string State { get; set; } = "";
        public int RegionId { get; set; }
        public string Region { get; set; } = "";
        public int HqId { get; set; }
        // The raw excess this source acknowledged (Usable - Requested), before subtracting quantity
        // already committed to other transfer orders sourced from it.
        public int ReportedExcess { get; set; }
        // ReportedExcess minus everything already transferred out (any PublicityDispatch already
        // created with this request as SourceRequestId, regardless of that transfer's own further
        // progress) - this is what's actually left to offer, and is what callers must validate
        // Transfer Quantity against, never Remaining/ReportedExcess alone.
        public int Remaining { get; set; }
        public DateTime? LastUpdated { get; set; }
        public string? SourceEmployeeName { get; set; }
    }

    /// <summary>Approver consolidation: requests waiting at my stage, grouped by region. At the SMD
    /// stage, Groups always includes EVERY Region in the state (active, or with any request that
    /// hasn't fully passed the SMD stage yet) - not just ones with currently-pending requests - see
    /// PublicityController.Consolidation()'s own comment on why that distinction matters.</summary>
    public sealed class PubConsolidationDto
    {
        public string Scope { get; set; } = "";
        public string StageLabel { get; set; } = "";
        public string NextLabel { get; set; } = "";
        public string? SubmissionId { get; set; }
        public DateTime? SubmittedAt { get; set; }
        public int Regions { get; set; }
        public int Hqs { get; set; }
        /// <summary>Sum of each Region's EligibleCount only - requests still short of my stage
        /// (StillAtRmCount) are real but not yet mine to act on, so they're deliberately excluded
        /// from this total (see PubRegionDto.StillAtRmCount's own comment).</summary>
        public int Requests { get; set; }
        public int Quantity { get; set; }
        public int RegionsFinalized { get; set; }
        public int ApprovedRegions { get; set; }
        public int ZeroConfirmedRegions { get; set; }
        public List<PubRegionDto> Groups { get; set; } = new();
    }

    public sealed class PubRegionDto
    {
        public int StateId { get; set; }
        public int RegionId { get; set; }
        public string State { get; set; } = "";
        public string Region { get; set; } = "";
        public int Hqs { get; set; }
        public int Quantity { get; set; }
        /// <summary>Requests currently AT my stage (SmdReview), i.e. actually eligible for me to
        /// review right now. This is what "Total Requests"/the review-progress denominator should
        /// be built from - NOT StillAtRmCount, which is a different, earlier-stage concept.</summary>
        public int EligibleCount { get; set; }
        /// <summary>Of EligibleCount, how many already have SmdReviewedAt set.</summary>
        public int ReviewedCount { get; set; }
        /// <summary>Requests from this Region that exist but haven't reached my stage yet (still
        /// with RM or earlier) - real, but not "mine" to review yet. Approving/zero-confirming a
        /// Region requires this to be 0 first (see ApproveRegion/ConfirmZeroRegion), so these can't
        /// be silently skipped by forwarding before RM has finished its own part.</summary>
        public int StillAtRmCount { get; set; }
        public PubRegionStatus Status { get; set; }
        public string? FinalizedByName { get; set; }
        public DateTime? FinalizedAt { get; set; }
        public DateTime? LastUpdated { get; set; }
        public List<PubRowDto> Rows { get; set; } = new();
    }

    /// <summary>Body for POST regions/{stateId}/{regionId}/approve and .../confirm-zero - both take
    /// only an optional remark, every other input is resolved server-side from the authenticated
    /// caller's own state/role claim and the live request data (see PublicityController).</summary>
    public sealed class PubRegionActionDto
    {
        public string? Remarks { get; set; }
    }

    /// <summary>Body for POST requests/{id}/mark-reviewed - a toggle, not a one-way action, so SMD
    /// can un-review a request to look again before approving the Region.</summary>
    public sealed class PubMarkReviewedDto
    {
        public bool Reviewed { get; set; } = true;
    }

    public sealed class PubBulkReviewDto
    {
        public List<int> Ids { get; set; } = new();
        public string? Remarks { get; set; }
    }

    /// <summary>ReviewBulk's actual response shape - Approved is the server-confirmed count, which
    /// can be less than the number of ids submitted (already-forwarded/out-of-scope ids are silently
    /// skipped, never retried) - callers must report THIS count, not their own request-list length,
    /// so a partial failure is never shown as "every request processed".</summary>
    public sealed class PubBulkResultDto
    {
        public bool Success { get; set; }
        public int Approved { get; set; }
        public int? UnreadNotificationsCount { get; set; }
    }

    public sealed class PubReviewDto
    {
        /// <summary>Approve, Return, Reject or Edit (Edit changes the quantity and stays on the stage).</summary>
        public string Action { get; set; } = "Approve";
        public int? Quantity { get; set; }
        public string? Remarks { get; set; }
    }

    public sealed class PubDispatchItemCreateDto
    {
        public int RequestItemId { get; set; }
        public int ProductId { get; set; }
        public int DispatchQty { get; set; }
    }

    public sealed class PubDispatchCreateDto
    {
        public PublicityDispatchKind Kind { get; set; }
        public string? VendorName { get; set; }
        public int? SourceRequestId { get; set; }
        public int Quantity { get; set; }
        /// <summary>Stock transfer only: which of the destination's own line items this transfer
        /// resolves, for a Specific Product request with multiple products. Null for General
        /// Product/Gift Articles/single-item requests, matching every other product-wise field.</summary>
        public int? RequestItemId { get; set; }
        public string? Transporter { get; set; }
        public string? TrackingNo { get; set; }
        public string? VehicleNo { get; set; }
        public string? ResponsibleUserId { get; set; }
        public DateTime? DispatchDate { get; set; }
        public DateTime? ExpectedDeliveryDate { get; set; }
        // Original/ReInitiation dispatches: this is now the ONLY way the client picks a destination -
        // the server resolves it to a PublicityDeliveryAddress row, validates it's active, and
        // composes DestinationAddress from it server-side (see CreateDispatch) - never trusted as
        // free text for these two kinds. Transfer dispatches (a different page/flow) still send
        // DestinationAddress directly, unchanged from before.
        public int? DeliveryAddressId { get; set; }
        public string? DestinationAddress { get; set; }
        public string? Remarks { get; set; }
        /// <summary>Product-wise dispatch details for Specific Product requests.</summary>
        public List<PubDispatchItemCreateDto>? Items { get; set; }
    }

    public sealed class PubDeliveryAddressDto
    {
        public int Id { get; set; }
        public string AddressLabel { get; set; } = "";
        public string RecipientName { get; set; } = "";
        public string? ContactPerson { get; set; }
        public string MobileNumber { get; set; } = "";
        public string AddressLine1 { get; set; } = "";
        public string? AddressLine2 { get; set; }
        public string? Landmark { get; set; }
        public int StateId { get; set; }
        public string? StateName { get; set; }
        public int? DistrictId { get; set; }
        public string? DistrictName { get; set; }
        public string City { get; set; } = "";
        public string PinCode { get; set; } = "";
        // Only populated/meaningful on the admin management list (GET delivery-addresses/admin) -
        // the dispatch-dropdown endpoint (GET delivery-addresses) still only ever returns active rows,
        // so this is always true there and safely ignored by PublicityDispatch.razor.
        public bool IsActive { get; set; } = true;
    }

    public sealed class PubDeliveryAddressCreateDto
    {
        public string AddressLabel { get; set; } = "";
        public string RecipientName { get; set; } = "";
        public string? ContactPerson { get; set; }
        public string MobileNumber { get; set; } = "";
        public string AddressLine1 { get; set; } = "";
        public string? AddressLine2 { get; set; }
        public string? Landmark { get; set; }
        public int StateId { get; set; }
        public int? DistrictId { get; set; }
        public string City { get; set; } = "";
        public string PinCode { get; set; } = "";
    }

    // Edit form for Delivery Address Management (ADMIN-MD CS only) - same fields as create, plus
    // IsActive so an address can be deactivated (never hard-deleted while referenced by dispatches)
    // without a separate toggle endpoint, mirroring PubMaterialUpsertDto's IsActive-on-upsert pattern.
    public sealed class PubDeliveryAddressUpdateDto
    {
        public string AddressLabel { get; set; } = "";
        public string RecipientName { get; set; } = "";
        public string? ContactPerson { get; set; }
        public string MobileNumber { get; set; } = "";
        public string AddressLine1 { get; set; } = "";
        public string? AddressLine2 { get; set; }
        public string? Landmark { get; set; }
        public int StateId { get; set; }
        public int? DistrictId { get; set; }
        public string City { get; set; } = "";
        public string PinCode { get; set; } = "";
        public bool IsActive { get; set; } = true;
    }

    public sealed class PubDispatchStatusDto
    {
        public PublicityDispatchStatus Status { get; set; }
        public string? CurrentLocation { get; set; }
        public DateTime? ExpectedDeliveryDate { get; set; }
        public string? Transporter { get; set; }
        public string? TrackingNo { get; set; }
        public DateTime? DispatchDate { get; set; }
        public string? VehicleNo { get; set; }
        public string? ResponsibleUserId { get; set; }
        public string? Remarks { get; set; }
    }

    public sealed class PubProofDto
    {
        public string? Transporter { get; set; }
        public string? TrackingNo { get; set; }
        public DateTime? DispatchDate { get; set; }
        public string? VehicleNo { get; set; }
        public string? Remarks { get; set; }
    }

    public sealed class PubOcrDto
    {
        public string? Transporter { get; set; }
        public string? TrackingNo { get; set; }
        public DateTime? DispatchDate { get; set; }
        public string? VehicleNo { get; set; }
        public bool Found { get; set; }
    }

    public sealed class PubAckUpsertDto
    {
        public int ReceivedQty { get; set; }
        public bool IsDamaged { get; set; }
        public int DamagedQty { get; set; }
        public string? AcknowledgedByUserId { get; set; }
        public string? Remarks { get; set; }
        public bool Submit { get; set; }
        public bool IsGiftArticle { get; set; }
        // Product-wise acknowledgement (Specific Product, multi-item requests only - 2026-11-27).
        // Null/empty for every General Product, Gift Articles, or single-item request - those keep
        // using ReceivedQty/IsDamaged/DamagedQty above exactly as before. When present, the server
        // computes ReceivedQty/IsDamaged/DamagedQty above as the SUM across these items instead of
        // trusting the client-sent aggregate, so every existing Summary/exception/notification
        // computation (which only ever reads the aggregate fields) keeps working unmodified.
        public List<PubAckItemUpsertDto>? Items { get; set; }
    }

    public sealed class PubAckItemUpsertDto
    {
        public int RequestItemId { get; set; }
        public int ReceivedQty { get; set; }
        public bool IsDamaged { get; set; }
        public int DamagedQty { get; set; }
        public string? Remarks { get; set; }
    }

    public sealed class PubUnreadCountDto
    {
        public int Count { get; set; }
    }

    public sealed class PubPendingExcessDto
    {
        public bool Pending { get; set; }
    }

    public sealed class PubNotificationDto
    {
        public int Id { get; set; }
        public PublicityNotificationType Type { get; set; }
        public string Title { get; set; } = "";
        public string Message { get; set; } = "";
        public string? SubText { get; set; }
        public int RequestId { get; set; }
        public int? DispatchId { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool IsRead { get; set; }
    }

    /// <summary>The notification drawer: notice + the dispatch / transfer order it points at.</summary>
    public sealed class PubNotificationDetailDto
    {
        public PubNotificationDto Notice { get; set; } = new();
        // Only true for an "Approval" notice whose request is STILL actually dispatch-eligible right
        // now (Status == FinalApproved) and the viewer is ADMIN-MD CS - re-checked live against the
        // request on every open, never cached from when the notice was created, so once a dispatch
        // exists (or anyone else already acted) this goes false on its own and the notice just stays
        // as history, never an active action for a completed operation.
        public bool CanDispatch { get; set; }
        public bool IsTransfer { get; set; }
        public string? DispatchNo { get; set; }
        public string? RequestIndentNo { get; set; }
        public int DispatchQty { get; set; }
        public DateTime? DispatchDate { get; set; }
        public string? VendorName { get; set; }
        public string? DestinationAddress { get; set; }
        public string? Transporter { get; set; }
        public string? TrackingNo { get; set; }
        public int? ReceivedQty { get; set; }
        public int? ExcessQty { get; set; }
        public int? ShortageQty { get; set; }
        public int? DamagedQty { get; set; }
        public string? ReportedByName { get; set; }
        public DateTime? ReportedDate { get; set; }
        public string? DestinationIndentNo { get; set; }
        public string? SourceIndentNo { get; set; }
        public string? SourceHq { get; set; }
        public string? DestinationHq { get; set; }
        public string? Product { get; set; }
        public string? Material { get; set; }
        public int TransferQty { get; set; }
        public string? Status { get; set; }
        public int ReportedExcess { get; set; }
        public int VerifiedExcess { get; set; }
        public bool IsVerified { get; set; }
        public int AlreadyTransferred { get; set; }
        public int RemainingExcess { get; set; }
        public string? Reason { get; set; }
        public List<PubDispatchItemDto> Items { get; set; } = new();
        public List<PubSourceExcessItemDto> SourceExcessItems { get; set; } = new();
    }

    public sealed class PubSourceExcessItemDto
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = "";
        public int ReportedExcess { get; set; }
        public int VerifiedExcess { get; set; }
        public bool IsVerified { get; set; }
        public int AlreadyTransferred { get; set; }
        public int RemainingAvailable { get; set; }
        public bool IsCurrentTransfer { get; set; }
        public int CurrentTransferQty { get; set; }
    }
}
