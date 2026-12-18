using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SPIC.Core.Entities
{
    [Table("ComplianceRenewalReceiptAttachments")]
    public class ComplianceRenewalReceiptAttachment
    {
        [Key, DatabaseGenerated(DatabaseGeneratedOption.None)]
        public int CertificateId { get; set; }

        [ForeignKey(nameof(CertificateId))]
        public ComplianceCertificate Certificate { get; set; } = null!;

        [Required, MaxLength(260)]
        public string FileName { get; set; } = "";

        [Required, MaxLength(100)]
        public string ContentType { get; set; } = "";

        [Required, Column(TypeName = "bytea")]
        public byte[] FileData { get; set; } = System.Array.Empty<byte>();
    }
}
