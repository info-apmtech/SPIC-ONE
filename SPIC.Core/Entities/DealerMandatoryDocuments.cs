namespace SPIC.Core.Entities
{
    /// <summary>
    /// Mandatory uploads of the dealer registration wizard, shared by the pages and the API
    /// so both name the same missing documents. They are mandatory for new dealers only;
    /// existing dealers may upload them but are never blocked.
    /// </summary>
    public static class DealerMandatoryDocuments
    {
        public const string Ec = "EC (Encumbrance Certificate)";
        public const string PropertyDocument = "Property Document";
        public const string ValuationCertificate = "Valuation Certificate";

        public static List<string> Missing(DealerAssetLand land) => Names(
            (Ec, land.UploadedECDocumentPath),
            (PropertyDocument, land.UploadedLandDocumentPath),
            (ValuationCertificate, land.UploadedValuationCertificatePath));

        public static List<string> Missing(DealerAssetBuilding building) => Names(
            (Ec, building.UploadedECDocumentPath),
            (PropertyDocument, building.UploadedBuildingDocumentPath),
            (ValuationCertificate, building.UploadedValuationCertificatePath));

        /// <summary>Documents that <paramref name="current"/> has and <paramref name="incoming"/> would blank.</summary>
        public static List<string> Removed(DealerAssetLand current, DealerAssetLand incoming) =>
            Missing(incoming).Except(Missing(current)).ToList();

        public static List<string> Removed(DealerAssetBuilding current, DealerAssetBuilding incoming) =>
            Missing(incoming).Except(Missing(current)).ToList();

        public static bool IsMandatoryFor(DealerRegistration? dealer) => dealer?.IsNewDealerRegistration == true;

        /// <summary>
        /// The ITR financial years must be picked only while a new dealer is still being registered.
        /// Once the dealer code is issued the record is maintained like an existing dealer.
        /// </summary>
        public static bool RequiresFinancialYears(DealerRegistration? dealer) =>
            IsMandatoryFor(dealer) && string.IsNullOrWhiteSpace(dealer!.DealerCode);

        /// <summary>ITR (both years, with their financial year) and the specimen signature of each company the dealer belongs to.</summary>
        public static List<string> Missing(DealerRegistration dealer, DealerRegistrationDocuments? documents)
        {
            if (!IsMandatoryFor(dealer)) return new List<string>();

            var required = new List<(string, string?)>
            {
                ("IT Returns for Last Year", documents?.FY1ITReturnFilePath),
                ("IT Returns for Last 2nd Year", documents?.FY2ITReturnFilePath)
            };
            if (dealer.InSpic)
                required.Add(("SPIC Specimen Signature", documents?.SpecimanFilePath));
            if (dealer.InGreenStar)
                required.Add(("Greenstar Specimen Signature", documents?.GreenstarSpecimanFilePath));
            var missing = Names(required.ToArray());
            if (RequiresFinancialYears(dealer))
            {
                if ((documents?.FY1 ?? 0) <= 0) missing.Add("Financial Year for IT Returns for Last Year");
                if ((documents?.FY2 ?? 0) <= 0) missing.Add("Financial Year for IT Returns for Last 2nd Year");
            }
            return missing;
        }

        /// <summary>One entry per asset with missing documents, e.g. "Land 'North plot': Property Document".</summary>
        public static List<string> Missing(IEnumerable<DealerAssetLand> lands, IEnumerable<DealerAssetBuilding> buildings) =>
            lands.Select(l => Describe("Land", l.LandName, Missing(l)))
                .Concat(buildings.Select(b => Describe("Building", b.BuildingName, Missing(b))))
                .OfType<string>()
                .ToList();

        private static string? Describe(string kind, string? name, List<string> missing) =>
            missing.Count == 0
                ? null
                : $"{kind}{(string.IsNullOrWhiteSpace(name) ? "" : $" '{name}'")}: {string.Join(", ", missing)}";

        private static List<string> Names(params (string Name, string? Path)[] documents) =>
            documents.Where(d => string.IsNullOrWhiteSpace(d.Path)).Select(d => d.Name).ToList();
    }
}
