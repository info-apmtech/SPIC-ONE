using System;
using System.Collections.Generic;

namespace SPIC.Core.DTOs;

/// <summary>Data for the printed "CSR 2: Programme Expenses cum Completion Report".</summary>
public class CSR2PrintReportDto
{
    public string State { get; set; } = "";
    public string Region { get; set; } = "";
    public string Headquarters { get; set; } = "";
    public string SanctionNo { get; set; } = "";
    public string ProgramName { get; set; } = "";
    public string District { get; set; } = "";
    public DateTime? ProgramStart { get; set; }
    public DateTime? ProgramEnd { get; set; }
    public int VillagesCovered { get; set; }
    public int Farmers { get; set; }
    public int Dealers { get; set; }
    public int SpicOfficials { get; set; }
    public List<CSR2PrintCropDto> Crops { get; set; } = new();
    public List<CSR2PrintExpenseDto> Expenses { get; set; } = new();
    public string Outcome { get; set; } = "";
    public string GeneratedBy { get; set; } = "";
    public string ApprovedBy { get; set; } = "";
    public string ReimbursementTo { get; set; } = "";
}

public class CSR2PrintCropDto
{
    public string Crop { get; set; } = "";
    public string Products { get; set; } = "";
}

public class CSR2PrintExpenseDto
{
    public string Name { get; set; } = "";
    public string VoucherNumber { get; set; } = "";
    public DateTime? VoucherDate { get; set; }
    public decimal Amount { get; set; }
}
