namespace SPIC.Core.Entities;

/// <summary>
/// Lifecycle status of a guest house booking.
/// </summary>
public enum GuestHouseBookingStatus
{
	Draft = 0,            // Booking started but not yet confirmed
	PendingPayment = 1,   // Details confirmed, awaiting payment
	Confirmed = 2,        // Paid and confirmed
	Cancelled = 3,        // Cancelled (with possible refund)
	Completed = 4,        // Stay completed / checked out
	CheckedIn = 5         // Guest checked in at the Front Office, room currently occupied
}

/// <summary>
/// Payment status for a guest house booking.
/// </summary>
public enum GuestHousePaymentStatus
{
	Pending = 0,              // No payment attempted yet
	Paid = 1,                 // Payment successful
	Failed = 2,               // Payment attempt failed
	Refunded = 3,             // Full amount refunded after cancellation
	PartiallyRefunded = 4     // Part of the amount refunded
}

/// <summary>
/// Payment methods offered on the payment page.
/// </summary>
public enum GuestHousePaymentMethod
{
	Razorpay = 0,     // Razorpay gateway
	UPI = 1,          // UPI ID / QR code
	Card = 2,         // Credit / Debit Card
	NetBanking = 3,   // Net Banking
	PayAfterStay = 4, // Pay at the guest house after the stay
	Complimentary = 5, // Historical free ₹0 employee booking - no payment taken (see GuestHouseBookingPolicy)
	Cash = 6,         // Cash payment collected at Front Office
	Credit = 7        // Credit billing (unpaid outstanding balance until settled)
}

/// <summary>
/// Employee roles are decided from the user's actual AppRole only (never page / designation
/// permissions). IsEmployeeFreeBooking is retained for historical records, booker identity and
/// invoice GSTIN lookup; new employee bookings use IsEmployeePayAfterStayBooking instead.
/// </summary>
public static class GuestHouseBookingPolicy
{
	private static readonly HashSet<AppRole> EmployeeRoles = new()
	{
		AppRole.CorporateAdmin, AppRole.Director, AppRole.AVP, AppRole.SMD, AppRole.SMM,
		AppRole.RM, AppRole.RMD, AppRole.MDO, AppRole.MO, AppRole.JMDO,
		AppRole.SpecialAdmin, AppRole.CommonRole
	};

	public static bool IsEmployeeFreeBooking(AppRole? role) =>
		role.HasValue && EmployeeRoles.Contains(role.Value);

	public static bool IsEmployeePayAfterStayBooking(AppRole? role) =>
		role.HasValue && EmployeeRoles.Contains(role.Value);
}

/// <summary>
/// Status of a refund raised against a cancelled booking.
/// </summary>
public enum GuestHouseRefundStatus
{
	Pending = 0,      // Refund requested, not yet started
	Processing = 1,   // Refund initiated / bank processing
	Completed = 2,    // Refund credited to the guest
	Failed = 3        // Refund could not be processed
}

/// <summary>
/// Admin decision status for a dealer's cancellation request. Kept separate from
/// GuestHouseRefundStatus because "Rejected" (admin declined the request, no refund
/// was ever due) is a materially different situation from "Failed" (admin approved,
/// but the Razorpay refund attempt itself failed) - the two must never be conflated.
/// </summary>
public enum GuestHouseCancellationApprovalStatus
{
	PendingApproval = 0,  // Dealer requested cancellation; awaiting Admin decision
	Approved = 1,          // Admin approved the cancellation (refund may still be processing/failed)
	Rejected = 2           // Admin rejected the cancellation; booking remains active
}

/// <summary>
/// Master record of a guest house (e.g. T-Nagar Guest House, Tirupathi Guest House).
/// Guest house names are data, not hard-coded.
/// </summary>
public class GuestHouse
{
	public int Id { get; set; }                                          // Primary key
	public string Name { get; set; } = string.Empty;                     // Name of the guest house (e.g. "T-Nagar Guest House")
	public string? Address { get; set; }                                 // Full postal address shown on the select-guest-house card
	public string? PhoneNumber { get; set; }                             // Contact phone number displayed on the card
	public string? Description { get; set; }                             // Short description / overview of the guest house
	public bool IsActive { get; set; } = true;                           // Whether the guest house is available for booking
	public int? StateId { get; set; }                                    // Id of the State (States table) the guest house belongs to (scopes Receptionists to their state's guest house)

	// Audit
	public string? CreatedBy { get; set; }                               // User who created the record
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
	public string? UpdatedBy { get; set; }                               // User who last updated the record
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the record was last updated

	// Relationships
	public ICollection<GuestHouseImage> Images { get; set; } = new List<GuestHouseImage>();                      // Gallery images of the guest house
	public ICollection<GuestHouseRoom> Rooms { get; set; } = new List<GuestHouseRoom>();                          // Room types available in this guest house
	public ICollection<GuestHouseCancellationPolicy> CancellationPolicies { get; set; } = new List<GuestHouseCancellationPolicy>(); // Cancellation rules applicable to this guest house
	public ICollection<GuestHouseBooking> Bookings { get; set; } = new List<GuestHouseBooking>();                 // All bookings made against this guest house
}

/// <summary>
/// An image belonging to a guest house. A guest house can have multiple images.
/// </summary>
public class GuestHouseImage
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseId { get; set; }                                // FK to the parent guest house
	public GuestHouse? GuestHouse { get; set; }                          // Navigation to the parent guest house

	public string? FileName { get; set; }                                // Original name of the image file
	public string? FilePath { get; set; }                                // Stored path/location of the image on the server
	public bool IsPrimary { get; set; }                                  // Whether this is the main/cover image
	public int DisplayOrder { get; set; }                                // Order in which the image appears in the gallery
	public bool IsActive { get; set; } = true;                           // Whether the image is currently shown

	// Audit
	public string? CreatedBy { get; set; }                               // User who uploaded the image
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the image was uploaded
}

/// <summary>
/// Master record for a room type (e.g. AC Deluxe Room, Non AC Standard Room, Dormitory Bed).
/// Managed via Settings > Guest House & Room Master > Room Type tab.
/// </summary>
public class GuestHouseRoomType
{
	public int Id { get; set; }                                          // Primary key
	public string Name { get; set; } = string.Empty;                     // Name of the room type (e.g. "AC Deluxe Room")
	public bool IsActive { get; set; } = true;                           // Whether the room type is active
	// Maximum persons a single room of this type accommodates (nullable: existing room types
	// created before this field existed have no configured value - this is a deliberate backward
	// compatibility gap, never auto-assigned, never defaulted to a guessed number. Required by
	// GuestHouseMasterController validation for every new create/update going forward).
	public int? MaxPersons { get; set; }
	public string? CreatedBy { get; set; }                               // User who created the record
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
	public string? UpdatedBy { get; set; }                               // User who last updated the record
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the record was last updated

	// Relationships
	public ICollection<GuestHouseRoom> Rooms { get; set; } = new List<GuestHouseRoom>(); // Rooms mapped to this room type
	public ICollection<GuestHouseRoomTypeImage> Images { get; set; } = new List<GuestHouseRoomTypeImage>(); // Cover images of this room type
}

/// <summary>
/// An image belonging to a room type master. Uses separate storage under Uploads/RoomType/{id}.
/// </summary>
public class GuestHouseRoomTypeImage
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseRoomTypeId { get; set; }                        // FK to the parent room type master
	public GuestHouseRoomType? RoomType { get; set; }                    // Navigation to the parent room type

	public string? FileName { get; set; }                                // Original name of the image file
	public string? FilePath { get; set; }                                // Stored path/location of the image on the server
	public bool IsPrimary { get; set; }                                  // Whether this is the main/cover image
	public int DisplayOrder { get; set; }                                // Order in which the image appears
	public bool IsActive { get; set; } = true;                           // Whether the image is currently shown

	// Audit
	public string? CreatedBy { get; set; }                               // User who uploaded the image
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the image was uploaded
}

/// <summary>
/// A room type belonging to a guest house, maintained as an inventory quantity
/// (per the availability design). E.g. AC Deluxe Room, Non AC Standard Room, Family Suite, Dormitory Bed.
/// </summary>
public class GuestHouseRoom
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseId { get; set; }                                // FK to the parent guest house
	public GuestHouse? GuestHouse { get; set; }                          // Navigation to the parent guest house

	public int? RoomTypeId { get; set; }                                 // Optional FK to Room Type Master (GuestHouseRoomType)
	public GuestHouseRoomType? RoomTypeMaster { get; set; }              // Navigation to Room Type Master

	public string? RoomType { get; set; }                                // Name of the room type (e.g. "AC Deluxe Room")
	public string? RoomNumber { get; set; }                              // Physical room identifier (e.g. "101"), preserved from the master data file
	public string? Description { get; set; }                             // Description shown on the room details page
	public int? Capacity { get; set; }                                   // Maximum total occupants the room can hold
	public int? NumberOfAdults { get; set; }                             // Base number of adults the room accommodates (max occupancy)
	public int? NumberOfChildren { get; set; }                           // Number of children accommodated with the adults
	public decimal PricePerNight { get; set; }                           // Base price for one night (₹)
	public decimal? ExtraCotPrice { get; set; }                          // Price per extra cot per night (shown as "Extra Bed ₹250 per night")
	public int AvailableQuantity { get; set; }                           // Inventory / number of such rooms available
	public bool IsActive { get; set; } = true;                           // Whether the room type can be booked

	// Audit
	public string? CreatedBy { get; set; }                               // User who created the record
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
	public string? UpdatedBy { get; set; }                               // User who last updated the record
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the record was last updated

	// Relationships
	public ICollection<GuestHouseRoomImage> Images { get; set; } = new List<GuestHouseRoomImage>();           // Photos of this room type
	public ICollection<GuestHouseRoomAmenity> Amenities { get; set; } = new List<GuestHouseRoomAmenity>();    // Amenities (AC, WiFi, TV, Hot Water, etc.)
	public ICollection<GuestHouseRoomAvailability> Availabilities { get; set; } = new List<GuestHouseRoomAvailability>(); // Per-date availability records
	public ICollection<GuestHouseBooking> Bookings { get; set; } = new List<GuestHouseBooking>();             // Bookings made for this room type
	public ICollection<GuestHouseRoomAllocation> Allocations { get; set; } = new List<GuestHouseRoomAllocation>();  // Exact physical room(s) assigned by the Front Office at check-in
}

/// <summary>
/// An image belonging to a room type. A room can have multiple images.
/// </summary>
public class GuestHouseRoomImage
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseRoomId { get; set; }                            // FK to the parent room type
	public GuestHouseRoom? GuestHouseRoom { get; set; }                  // Navigation to the parent room type

	public string? FileName { get; set; }                                // Original name of the image file
	public string? FilePath { get; set; }                                // Stored path/location of the image on the server
	public bool IsPrimary { get; set; }                                  // Whether this is the main/cover image of the room
	public int DisplayOrder { get; set; }                                // Order in which the image appears in the gallery
	public bool IsActive { get; set; } = true;                           // Whether the image is currently shown

	// Audit
	public string? CreatedBy { get; set; }                               // User who uploaded the image
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the image was uploaded
}

/// <summary>
/// An amenity available in a room type (AC, WiFi, TV, Hot Water, Parking, Locker, Common Bath, Breakfast, etc.).
/// </summary>
public class GuestHouseRoomAmenity
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseRoomId { get; set; }                            // FK to the parent room type
	public GuestHouseRoom? GuestHouseRoom { get; set; }                  // Navigation to the parent room type

	public string? AmenityName { get; set; }                             // Amenity name (e.g. "AC", "WiFi", "TV", "Breakfast")
	public bool IsActive { get; set; } = true;                           // Whether the amenity is currently shown

	// Audit
	public string? CreatedBy { get; set; }                               // User who created the record
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
}

/// <summary>
/// Per-date availability for a room type, used later for the check-in → check-out availability lookup.
/// </summary>
public class GuestHouseRoomAvailability
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseRoomId { get; set; }                            // FK to the parent room type
	public GuestHouseRoom? GuestHouseRoom { get; set; }                  // Navigation to the parent room type

	public DateTime Date { get; set; }                                   // The date this availability record applies to
	public int TotalRooms { get; set; }                                  // Total number of rooms of this type
	public int AvailableRooms { get; set; }                              // Rooms still free on this date
	public int BookedRooms { get; set; }                                 // Rooms already booked on this date
	public bool IsBlocked { get; set; }                                  // Whether the date is blocked (no bookings allowed)

	// Audit
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the record was last updated
}

/// <summary>
/// A guest house booking placed by a dealer/employee. Prices are snapshotted at booking time.
/// </summary>
public class GuestHouseBooking
{
	public int Id { get; set; }                                          // Primary key
	public string? BookingReference { get; set; }                        // Generated public reference shown to the user (e.g. "BK7A3K9XY")
	public int GuestHouseId { get; set; }                                // FK to the booked guest house
	public GuestHouse? GuestHouse { get; set; }                          // Navigation to the booked guest house
	public int GuestHouseRoomId { get; set; }                            // FK to the booked room type
	public GuestHouseRoom? GuestHouseRoom { get; set; }                  // Navigation to the booked room type

	// Booking Dates
	public DateTime? CheckInDate { get; set; }                           // Date of check-in
	public TimeSpan? CheckInTime { get; set; }                           // Time of check-in (e.g. 2 PM)
	public DateTime? CheckOutDate { get; set; }                          // Date of check-out
	public TimeSpan? CheckOutTime { get; set; }                          // Time of check-out (e.g. 12 AM)

	// Booking Quantity
	public int? NumberOfNights { get; set; }                             // Stay length in nights
	public int? NumberOfRooms { get; set; }                              // Number of rooms of the selected room type booked
	public int? NumberOfPersons { get; set; }                            // Total number of guests
	public int? NumberOfAdults { get; set; }                             // Number of adult guests
	public int? NumberOfChildren { get; set; }                           // Number of children (below 12 years)
	public int? ExtraCotQuantity { get; set; }                           // Number of extra cots / extra beds booked (updatable at check-in)

	// Front Office / Stay Tracking
	public DateTime? ActualCheckInAt { get; set; }                       // When the guest physically checked in (set by Front Office)
	public DateTime? ActualCheckOutAt { get; set; }                      // When the guest checked out (set by Front Office)
	public string? AllocatedRoomNumber { get; set; }                     // Snapshot of the exact physical room number(s) (from GuestHouseRoomAllocation) taken at Check-Out, just before the allocation rows are released back to the pool. This is the authoritative Room No for billing/invoicing once the stay is complete.

	// Pricing
	public decimal RoomPrice { get; set; }                               // Room price per night snapshot (₹)
	public decimal? ExtraCotPrice { get; set; }                          // Extra cot price per night snapshot (₹)
	public decimal? SubTotal { get; set; }                               // Room total + extra cot total before tax
	public decimal? TaxAmount { get; set; }                              // Applicable tax amount (e.g. 12% GST)
	public decimal? TotalAmount { get; set; }                            // Grand total payable

	// Status
	public GuestHouseBookingStatus BookingStatus { get; set; } = GuestHouseBookingStatus.Draft; // Current booking stage
	public GuestHousePaymentStatus PaymentStatus { get; set; } = GuestHousePaymentStatus.Pending; // Payment stage of the booking

	// Audit
	public string? CreatedBy { get; set; }                               // User who created the booking
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the booking was created
	public string? UpdatedBy { get; set; }                               // User who last updated the booking
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the booking was last updated

	// Relationships
	public ICollection<GuestHouseBookingGuest> Guests { get; set; } = new List<GuestHouseBookingGuest>();             // Guest information for this booking
	public ICollection<GuestHouseBookingDocument> Documents { get; set; } = new List<GuestHouseBookingDocument>();    // Uploaded ID proof documents
	public ICollection<GuestHouseBookingPayment> Payments { get; set; } = new List<GuestHouseBookingPayment>();       // Payments made for this booking
	public GuestHouseBookingCancellation? Cancellation { get; set; }     // Cancellation record (if the booking was cancelled)
	public GuestHouseBookingRefund? Refund { get; set; }                 // Refund record (if a refund was raised)
	public ICollection<GuestHouseRoomAllocation> RoomAllocations { get; set; } = new List<GuestHouseRoomAllocation>(); // Exact physical room(s) assigned by the Front Office at check-in
}

/// <summary>
/// Guest information captured for a booking. The dealer/employee code is snapshotted
/// following the project's submitted-record convention; no user entity is duplicated.
/// </summary>
public class GuestHouseBookingGuest
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseBookingId { get; set; }                         // FK to the parent booking
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the parent booking

	public string? EmployeeOrDealerCode { get; set; }                    // Employee ID / Dealer Code entered on the guest form
	public string? GuestName { get; set; }                               // Name of the guest staying
	public string? CompanyName { get; set; }                             // Company / firm of the guest
	public string? PhoneNumber { get; set; }                             // Guest contact number
	public string? Email { get; set; }                                   // Guest email ID
	public string? AadhaarOrPassportNumber { get; set; }                 // Guest ID proof number (Aadhaar / Passport)
	public string? Nationality { get; set; }                             // Nationality (Indian / NRI / Foreigner)
	public int? NumberOfPersons { get; set; }                            // Total number of persons in the stay
	public int? NumberOfAdults { get; set; }                             // Number of adults in the stay
	public int? NumberOfChildren { get; set; }                           // Number of children (below 12 years)
	public string? Address { get; set; }                                 // Guest address

	// Company Master (optional — populated from SDWA Company Details Master)
	public int? SdwaCompanyId { get; set; }                              // FK to the selected company master
	public SdwaCompany? SdwaCompany { get; set; }                       // Navigation to the selected company
	public string? GstinNumber { get; set; }                             // GSTIN snapshot from selected company

	// Audit
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the guest record was created
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the guest record was last updated
}

/// <summary>
/// An optional ID proof document uploaded against a booking.
/// </summary>
public class GuestHouseBookingDocument
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseBookingId { get; set; }                         // FK to the parent booking
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the parent booking

	public string? DocumentType { get; set; }                            // Type of document (e.g. "Aadhaar", "Passport")
	public string? FileName { get; set; }                                // Original name of the uploaded file
	public string? FilePath { get; set; }                                // Stored path/location of the file on the server
	public string? ContentType { get; set; }                             // MIME type of the file (e.g. "application/pdf", "image/jpeg")
	public long? FileSize { get; set; }                                  // Size of the file in bytes
	public bool IsVerified { get; set; }                                 // Whether the office verified this document
	public string? UploadedBy { get; set; }                              // User who uploaded the document
	public DateTime UploadedAt { get; set; } = DateTime.Now;             // When the document was uploaded
}

/// <summary>
/// A payment attempt/record for a booking. Supports multiple payment methods (Razorpay, UPI, Card, Net Banking).
/// Gateway integration is not implemented yet.
/// </summary>
public class GuestHouseBookingPayment
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseBookingId { get; set; }                         // FK to the parent booking
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the parent booking

	public string? PaymentReference { get; set; }                        // Internal reference for this payment
	public GuestHousePaymentMethod PaymentMethod { get; set; }           // Method used (Razorpay / UPI / Card / NetBanking)
	public GuestHousePaymentStatus PaymentStatus { get; set; } = GuestHousePaymentStatus.Pending; // Outcome of the payment
	public decimal Amount { get; set; }                                  // Amount paid (₹)
	public string? TransactionId { get; set; }                           // Gateway/bank transaction ID
	public DateTime? PaymentDate { get; set; }                           // When the payment was made
	public string? GatewayResponse { get; set; }                         // Raw gateway response / reference (reserved for later integration)

	// Audit
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the payment record was created
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the payment record was last updated
}

/// <summary>
/// Cancellation policy applicable to a guest house (e.g. free up to 24h, 50% refund within 24–48h, no refund within 24h).
/// Rules are data, not hard-coded into the booking entity.
/// </summary>
public class GuestHouseCancellationPolicy
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseId { get; set; }                                // FK to the guest house this policy applies to
	public GuestHouse? GuestHouse { get; set; }                          // Navigation to the guest house

	public string? PolicyName { get; set; }                              // Name of the policy (e.g. "Standard Cancellation Policy")
	public string? Description { get; set; }                             // Human readable rule description shown to the user
	public int? HoursBeforeCheckIn { get; set; }                         // Cut-off: hours before check-in that this policy tier applies
	public decimal? RefundPercentage { get; set; }                       // Percentage of the amount refunded under this tier
	public decimal? CancellationChargePercentage { get; set; }           // Percentage charged as cancellation fee under this tier
	public bool IsActive { get; set; } = true;                           // Whether this policy is currently applicable

	// Audit
	public string? CreatedBy { get; set; }                               // User who created the record
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
	public string? UpdatedBy { get; set; }                               // User who last updated the record
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the record was last updated
}

/// <summary>
/// Cancellation record for a booking, including the refund calculation snapshot.
/// </summary>
public class GuestHouseBookingCancellation
{
	public int Id { get; set; }                                          // Primary key
	public string? CancellationReference { get; set; }                   // Generated public reference (e.g. "CAN-2025-0089")
	public int GuestHouseBookingId { get; set; }                         // FK to the booking being cancelled
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the booking

	public string? CancellationReason { get; set; }                      // Reason selected by the user (e.g. "Change of Plans")
	public string? CancelledBy { get; set; }                             // Who cancelled (user name / role)
	public DateTime CancelledAt { get; set; } = DateTime.Now;            // When the cancellation was recorded
	public decimal? CancellationCharge { get; set; }                     // Cancellation charges deducted (₹)
	public decimal? TaxAdjustment { get; set; }                          // GST tax adjustment deducted (₹)
	public decimal? RefundAmount { get; set; }                           // Net amount to be refunded (₹)
	public string? RefundMethod { get; set; }                            // How the refund will be made (e.g. "Original Payment Method")
	public GuestHouseRefundStatus RefundStatus { get; set; } = GuestHouseRefundStatus.Pending; // Refund stage
	public DateTime? EstimatedRefundDate { get; set; }                   // Expected refund date shown to the user
	public string? Remarks { get; set; }                                 // Additional remarks

	// Admin approval workflow (see GuestHouseCancellationApprovalStatus for why this is
	// separate from RefundStatus).
	public GuestHouseCancellationApprovalStatus ApprovalStatus { get; set; } = GuestHouseCancellationApprovalStatus.PendingApproval;
	public string? AdminDecisionBy { get; set; }                         // Admin/CorporateAdmin user who approved or rejected the request
	public DateTime? AdminDecisionAt { get; set; }                       // When the approval/rejection decision was made
	public string? RejectionReason { get; set; }                        // Reason recorded when Admin rejects the request
}

/// <summary>
/// Refund record linked to a cancelled booking. No generic refund entity exists in the project, so this is created.
/// </summary>
public class GuestHouseBookingRefund
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseBookingId { get; set; }                         // FK to the original booking
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the original booking
	public int? GuestHouseBookingCancellationId { get; set; }            // FK to the cancellation that triggered the refund
	public GuestHouseBookingCancellation? GuestHouseBookingCancellation { get; set; } // Navigation to the cancellation

	public decimal? OriginalAmount { get; set; }                         // Total amount originally paid (₹)
	public decimal? CancellationCharge { get; set; }                     // Cancellation charges deducted (₹)
	public decimal? TaxAdjustment { get; set; }                          // Tax adjustment deducted (₹)
	public decimal? RefundAmount { get; set; }                           // Net amount refunded (₹)
	public string? RefundMethod { get; set; }                            // How the refund was made
	public GuestHouseRefundStatus RefundStatus { get; set; } = GuestHouseRefundStatus.Pending; // Refund stage
	public string? RefundReference { get; set; }                         // Gateway/bank refund reference (e.g. "TXN-AXBK-20250115-9842")
	public DateTime? ProcessedAt { get; set; }                           // When the refund was processed

	// Audit
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the record was created
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the record was last updated
}

/// <summary>
/// An invoice / bill generated by the Front Office for a completed guest house stay.
/// The bill snapshots the booking, stay and payment details so it can be printed or
/// downloaded at any time even if the underlying booking changes.
/// </summary>
public class GuestHouseBill
{
	public int Id { get; set; }                                          // Primary key
	public string? BillNumber { get; set; }                              // Generated public bill reference (e.g. "BILL-000123")
	public int GuestHouseBookingId { get; set; }                         // FK to the completed booking
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the completed booking
	public DateTime BillDate { get; set; } = DateTime.Now;               // When the bill was generated

	// Booking / guest snapshot (for a stable printable invoice)
	public string? BookingReference { get; set; }                        // Booking reference snapshot
	public string? GuestName { get; set; }                               // Guest name snapshot
	public string? CompanyName { get; set; }                             // Company name snapshot (from SDWA Company Details Master)
	public string? GstinNumber { get; set; }                             // GSTIN snapshot (from SDWA Company Details Master)
	public string? Address { get; set; }                                 // Guest address snapshot
	public string? Email { get; set; }                                   // Guest email snapshot
	public string? PhoneNumber { get; set; }                             // Guest phone snapshot
	public string? GuestHouseName { get; set; }                          // Guest house name snapshot
	public string? RoomNumber { get; set; }                              // Room number snapshot
	public string? RoomType { get; set; }                                // Room type snapshot
	public DateTime? CheckInAt { get; set; }                             // Actual stay check-in
	public DateTime? CheckOutAt { get; set; }                            // Actual stay check-out
	public int? NumberOfNights { get; set; }                             // Stay length in nights
	public int? NumberOfRooms { get; set; }                              // Number of rooms booked
	public int? NumberOfPersons { get; set; }                            // Number of guests
	public int? ExtraBeds { get; set; }                                  // Number of additional beds

	// Billing amounts
	public decimal Subtotal { get; set; }                                // Sum of base line amounts (before tax)
	public decimal CgstAmount { get; set; }                              // Total CGST across all lines
	public decimal SgstAmount { get; set; }                              // Total SGST across all lines
	public decimal TotalAmount { get; set; }                             // Gross total = Subtotal + CGST + SGST
	public decimal Discount { get; set; }                                // Discounted amount applied
	public decimal AdvancePayment { get; set; }                          // Advance / amount already paid
	public decimal RoundOff { get; set; }                                // Round off adjustment (+/-)
	public decimal BalanceAmount { get; set; }                           // Final payable = Total - Discount - Advance + RoundOff
	public string? Remarks { get; set; }                                 // Front Office remarks on the bill

	// Payment
	public GuestHousePaymentMethod PaymentMethod { get; set; }           // Method used to settle the bill
	public GuestHousePaymentStatus PaymentStatus { get; set; } = GuestHousePaymentStatus.Pending; // Settlement status

	// Audit
	public string? CreatedBy { get; set; }                               // User who generated the bill
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the bill was recorded
	public string? UpdatedBy { get; set; }                               // User who last updated the bill
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // When the bill was last updated

	// Relationships
	public ICollection<GuestHouseBillLineItem> LineItems { get; set; } = new List<GuestHouseBillLineItem>(); // Billed line items
}

/// <summary>
/// A single billed line item on a Guest House invoice (room, food, additional beds, laundry, etc.).
/// Supports per-item CGST / SGST percentages so the tax is calculated per line, not hard-coded.
/// </summary>
public class GuestHouseBillLineItem
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseBillId { get; set; }                            // FK to the parent bill
	public GuestHouseBill? GuestHouseBill { get; set; }                  // Navigation to the parent bill

	public string? Description { get; set; }                             // Line description (e.g. "AC Deluxe Room (2 nights)")
	public decimal Quantity { get; set; }                                // Quantity / No. of rooms / voucher count
	public decimal Rate { get; set; }                                    // Charge / rate per unit
	public decimal Amount { get; set; }                                  // Base amount = Quantity * Rate
	public decimal CgstPercent { get; set; }                             // CGST % applicable to this line
	public decimal SgstPercent { get; set; }                             // SGST % applicable to this line
	public decimal CgstAmount { get; set; }                              // Computed CGST amount = Amount * Cgst% / 100
	public decimal SgstAmount { get; set; }                              // Computed SGST amount = Amount * Sgst% / 100
	public decimal LineTotal { get; set; }                               // Amount + CGST + SGST for this line

	// Audit
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the line item was recorded
}

/// <summary>
/// The exact physical room(s) actually assigned to a booking by the Front Office at check-in.
/// This is the ONLY place the specific room number a guest occupies is recorded.
/// Guests never select a room during online booking (the booking is count-based);
/// the Front Office picks the physical RoomNumber(s) from the free rooms of the booked
/// type and stay period, and one allocation row is created per room.
/// Non-active stays (Cancelled / Completed) release their rooms, so an allocation only
/// exists while the stay is active and resets automatically when the stay ends.
/// </summary>
public class GuestHouseRoomAllocation
{
	public int Id { get; set; }                                          // Primary key
	public int GuestHouseBookingId { get; set; }                         // FK to the booking being checked in
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the parent booking

	public int GuestHouseId { get; set; }                                // FK to the guest house (denormalized for fast availability queries)
	public GuestHouse? GuestHouse { get; set; }                          // Navigation to the guest house

	public int GuestHouseRoomId { get; set; }                            // FK to the room TYPE row (not a physical room)
	public GuestHouseRoom? GuestHouseRoom { get; set; }                  // Navigation to the room type

	public string RoomNumber { get; set; } = string.Empty;               // The exact physical room number (e.g. "103")

	public DateTime CheckInDate { get; set; }                            // Copy of the booking stay window, so the no-double-allocation
	public DateTime CheckOutDate { get; set; }                           // overlap rule can be enforced purely against this table.

	// Audit
	public string? AssignedBy { get; set; }                              // Front Office user who assigned the room
	public DateTime AssignedAt { get; set; } = DateTime.Now;             // When the room was assigned
}

/// <summary>Which WhatsApp notification (Guest House or SDWA Welfare Scheme) a <see cref="GuestHouseWhatsAppNotification"/> row is for. Stored as an integer: existing values must never change.</summary>
public enum GuestHouseWhatsAppNotificationType
{
	BookingConfirmation = 0,   // Guest: "room_booking_confirmation", once per booking
	CancellationNotice = 1,     // Guest: "room_cancellation_tirupathi" / "room_cancellation_tnagar", once per booking (stored value unchanged)
	CheckOutThankYou = 2,       // Guest: "checkout_room" after Front Office Check-Out, once per booking
	CheckInWelcome = 3,         // Guest: "checkin_welcome" after Front Office Check-In, once per booking
	CheckOutReminder = 4,       // Guest: "checkout_reminder" ~2h before scheduled Check-Out, once per booking, only while still CheckedIn

	// ---- SDWA Welfare Scheme notifications (rows with WelfareApplicationId set; same table, separate unique index) ----
	WelfareSubmitted = 10,        // Dealer: "welfare_scheme_submitted" (new submission or resubmission)
	WelfarePendingRm = 11,        // RM: "welfare_pending_rm" after MO approval
	WelfarePendingSmm = 12,       // SM/SMM: "welfare_pending_smm" after RM approval
	WelfarePendingDgmMdcs = 13,   // DGM-MD&CS (SDWA permission holders): "welfare_pending_hod_mdcs" after SM approval
	WelfarePendingSdwaAdmin = 14, // SDWA Admin: "welfare_scheme_approved_sdwa_admin" after DGM-MD&CS approval
	WelfareApproved = 15,         // Dealer: "welfare_scheme_approved" after the FINAL SDWA Admin approval only
	WelfareRejected = 16          // Dealer: "welfare_scheme_rejected" after a rejection by MO / RM / SM / DGM-MD&CS / SDWA Admin
}

/// <summary>Delivery state of a Guest House WhatsApp notification.</summary>
public enum GuestHouseWhatsAppNotificationStatus
{
	Sending = 0,  // Claimed by exactly one request; the Meta call is in flight (or the process died mid-call - never auto-resent)
	Sent = 1,     // Meta accepted the message; MessageId is recorded
	Failed = 2    // Not sent; ErrorMessage says why. Only a Failed row can be claimed again for a retry.
}

/// <summary>
/// Persisted once-only marker + audit log for the Guest House WhatsApp notifications. The unique
/// index on (GuestHouseBookingId, NotificationType) is the atomic claim: whichever concurrent request
/// inserts the row first is the only one that sends, so a duplicate callback / double click / retry can
/// never send a second message. A WhatsApp failure only ever changes this row, never the booking.
/// </summary>
public class GuestHouseWhatsAppNotification
{
	public int Id { get; set; }                                          // Primary key
	public int? GuestHouseBookingId { get; set; }                        // FK to the booking (Guest House rows); NULL for a Welfare row. Exactly one of this and WelfareApplicationId is set
	public GuestHouseBooking? GuestHouseBooking { get; set; }            // Navigation to the booking
	public int? WelfareApplicationId { get; set; }                       // FK to the Welfare application (Welfare rows); NULL for a Guest House row
	public WelfareApplication? WelfareApplication { get; set; }          // Navigation to the Welfare application
	public int? CycleNo { get; set; }                                    // Welfare only: submission / rejection cycle the message belongs to (NULL for Guest House)
	public string? RecipientUserId { get; set; }                         // Welfare only: internal approver user id (NULL for the dealer and for Guest House)
	public GuestHouseWhatsAppNotificationType NotificationType { get; set; } // Which notification (unique per booking)
	public string? TemplateName { get; set; }                            // Registered Meta template used
	public string? Recipient { get; set; }                               // Number the message was addressed to (as stored / configured)
	public GuestHouseWhatsAppNotificationStatus Status { get; set; }     // Sending / Sent / Failed
	public string? MessageId { get; set; }                               // Meta message id (wamid...) once accepted
	public string? ErrorMessage { get; set; }                            // Why it failed (never contains a token)
	public int? ErrorCode { get; set; }                                  // Meta error code, if any
	public int AttemptCount { get; set; }                                // Number of times a send was attempted
	public DateTime CreatedAt { get; set; } = DateTime.Now;              // When the claim was made
	public DateTime UpdatedAt { get; set; } = DateTime.Now;              // Last status change
	public DateTime? SentAt { get; set; }                                // When Meta accepted the message
}

/// <summary>
/// Explicit opt-in consent and opt-out audit record for Guest House transactional WhatsApp notifications.
/// Stored in a separate table so unmigrated databases keep querying GuestHouseBookings without 42703 errors.
/// </summary>
public class GuestHouseWhatsAppConsent
{
	public int Id { get; set; }
	public int GuestHouseBookingId { get; set; }
	public GuestHouseBooking? GuestHouseBooking { get; set; }
	public bool ConsentGiven { get; set; }
	public DateTime? ConsentedAt { get; set; }
	public string? ConsentSource { get; set; }
	public DateTime? OptedOutAt { get; set; }
}
