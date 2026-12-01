using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SpicAPI.Services;

/// <summary>
/// Offline, non-inference guidance for predictions ALREADY accepted by existing ONNX services.
/// Never assigns a disease from a fruit-defect label, a low-confidence candidate, or user crop alone.
/// No API key, network calls, additional model, or DI registration.
/// </summary>
public static class OfflineDiseaseGuidance
{
    private sealed record Advice(string Description, string[] Symptoms, string[] Causes, string[] Actions,
        string[] Cultural, string[] Prevention);

    private static readonly Dictionary<string, Advice> Diseases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["early blight"] = new(
            "Early blight is commonly associated with Alternaria fungi. A matching leaf-model class is only a preliminary assessment.",
            ["Dark brown leaf spots, sometimes with concentric rings", "Older leaves may yellow and dry"],
            ["Alternaria infection is one possible cause of this leaf pattern"],
            ["Inspect older leaves and nearby plants", "Seek local crop advice before selecting any treatment"],
            ["Remove heavily damaged fallen debris where appropriate", "Improve plant spacing and avoid prolonged leaf wetness"],
            ["Use healthy planting material and rotate crops where practical"]),
        ["late blight"] = new(
            "Late blight may be associated with Phytophthora infestans and can spread rapidly in suitable weather; laboratory confirmation is important.",
            ["Water-soaked brown or dark lesions", "Rapidly expanding leaf damage, sometimes with pale growth beneath leaves"],
            ["Phytophthora infection is a possible cause"],
            ["Check surrounding plants promptly and contact local extension services", "Avoid moving suspect infected plant material"],
            ["Reduce prolonged leaf wetness", "Manage affected material according to local advice"],
            ["Monitor susceptible crops during cool, humid weather"]),
        ["bacterial spot"] = new(
            "Bacterial spot can cause small dark lesions on leaves and sometimes fruits; the image alone cannot confirm its causal bacterium.",
            ["Small dark or water-soaked leaf spots", "Yellowing or coalescing leaf lesions"],
            ["Bacterial infection is one possible explanation"],
            ["Inspect fruit and foliage together", "Consult agricultural extension for crop-specific management"],
            ["Avoid handling wet plants where feasible", "Clean equipment and avoid splash dispersal"],
            ["Use clean seed or transplants and monitor wet-weather spread"]),
        ["septoria leaf spot"] = new(
            "Septoria leaf spot commonly causes numerous small lesions on older tomato foliage; verify against other spotting disorders.",
            ["Many small leaf spots with dark borders", "Older foliage may yellow"],
            ["Septoria fungal infection is a possibility"],
            ["Check lower foliage and document symptom progression"],
            ["Improve airflow and manage crop debris", "Avoid unnecessary overhead wetting"],
            ["Practice sanitation and crop rotation where feasible"]),
        ["leaf mold"] = new(
            "Leaf mold is a potential cause of leaf spotting in humid tomato production; a photo is preliminary evidence only.",
            ["Yellowish upper-leaf patches", "Olive or grey growth on leaf undersides in humid conditions"],
            ["Leaf mold fungus may be involved"],
            ["Inspect leaf undersides and humidity conditions"],
            ["Improve ventilation and reduce humidity when possible"],
            ["Remove infected debris appropriately and monitor greenhouse humidity"]),
        ["target spot"] = new(
            "Target spot describes a leaf-lesion pattern that requires crop-specific assessment to establish its cause.",
            ["Dark lesions, sometimes with concentric zoning"],
            ["Fungal or other leaf-spot disorders may resemble this pattern"],
            ["Inspect multiple leaves and seek expert confirmation"],
            ["Reduce leaf wetness and remove badly affected debris when advised"],
            ["Monitor spread and maintain crop hygiene"]),
        ["powdery mildew"] = new(
            "Powdery mildew produces superficial pale fungal growth on susceptible plants; confirm crop compatibility.",
            ["White powder-like patches", "Leaf distortion or yellowing"],
            ["Powdery mildew fungi may be involved"],
            ["Examine both leaf surfaces and surrounding plants"],
            ["Improve airflow and avoid excessive canopy crowding"],
            ["Monitor susceptible plants regularly"]),
        ["downy mildew"] = new(
            "Downy mildew is associated with oomycetes and can resemble other leaf spotting conditions.",
            ["Angular or pale spots", "Grey or purplish growth on leaf undersides in moist conditions"],
            ["Downy mildew is one possible cause"],
            ["Inspect the underside of symptomatic leaves", "Seek extension guidance for crop-specific diagnosis"],
            ["Limit prolonged leaf wetness and improve airflow"],
            ["Monitor during humid weather"]),
        ["yellow leaf curl virus"] = new(
            "Yellow leaf curl-like symptoms can be associated with viral infection, nutrient issues or other stressors.",
            ["Leaf curling and yellowing", "Reduced or stunted new growth"],
            ["Virus transmission by whiteflies is one possibility"],
            ["Inspect for whiteflies and compare young growth across plants", "Seek local diagnosis before interventions"],
            ["Manage vector pressure using locally recommended integrated pest management"],
            ["Use healthy transplants and inspect incoming plant material"]),
        ["mosaic virus"] = new(
            "Mosaic patterns can reflect viral infection but also other disorders. Image classification alone is not confirmation.",
            ["Patchy light and dark green mottling", "Distortion of young leaves"],
            ["Viral infection is one possible cause"],
            ["Inspect new growth and seek expert confirmation"],
            ["Avoid transferring sap between plants; clean tools"],
            ["Use healthy planting stock and appropriate sanitation"]),
        ["spider mites"] = new(
            "Spider mites are pests rather than a plant disease; inspect the undersides of leaves for mites and webbing.",
            ["Fine speckling", "Possible fine webbing"],
            ["Mite feeding damage may be present"],
            ["Check leaf undersides with magnification"],
            ["Use locally recommended integrated pest management"],
            ["Monitor pest populations and natural enemies"])
    };

    private static string Normalize(string text) =>
        Regex.Replace((text ?? "").ToLowerInvariant().Replace('_', ' ').Replace('-', ' '), @"\s+", " ").Trim();

    public static void Enrich(DownloadedAgricultureOnnxService.Prediction p)
    {
        if (p is null) throw new ArgumentNullException(nameof(p));
        // A model's leaf prediction must already have been accepted by the calling classifier.
        bool acceptedLeaf = p.Category.Equals("leaf", StringComparison.OrdinalIgnoreCase)
            && p.DiseaseAssessmentStatus.Contains("Preliminary model prediction", StringComparison.OrdinalIgnoreCase)
            && p.ScoreAvailable && !string.IsNullOrWhiteSpace(p.KnownCrop)
            && !string.IsNullOrWhiteSpace(p.AffectedDisease)
            && !p.AffectedDisease.Contains("Unable to determine", StringComparison.OrdinalIgnoreCase);
        if (acceptedLeaf)
        {
            var disease = Normalize(p.AffectedDisease);
            if (disease.Contains("healthy") || disease.Contains("no disease predicted"))
            {
                p.DiseaseDescription = "The supported leaf model selected a healthy class; this is not proof that the plant is disease-free.";
                p.DiseaseSeverity = "Not established from a model score";
                p.RecommendedActions = ["Check other plant parts and re-image new or suspicious symptoms."];
                p.TreatmentPrecautions = ["Do not apply pesticides based solely on a model's healthy class."];
                return;
            }
            // Match exact or characteristic suffix such as Tomato___Tomato_Yellow_Leaf_Curl_Virus.
            var advice = Diseases.FirstOrDefault(x => disease.Contains(x.Key, StringComparison.OrdinalIgnoreCase)).Value;
            if (advice is not null)
            {
                p.DiseaseDescription = advice.Description;
                p.ObservedSymptoms = advice.Symptoms;
                p.PossibleCauses = advice.Causes;
                p.RecommendedActions = advice.Actions;
                p.OrganicCulturalOptions = advice.Cultural;
                p.PreventionAdvice = advice.Prevention;
            }
            else
            {
                p.DiseaseDescription = "The ONNX leaf model selected the displayed condition for the supplied crop. Specific management advice requires a crop-validated disease catalog and local verification.";
                p.ObservedSymptoms = ["Compare the visible leaf signs against a regional plant-pathology reference."];
                p.RecommendedActions = ["Photograph the upper and lower leaf surfaces.", "Seek crop-specific agricultural extension guidance before treatment."];
            }
            p.DiseaseSeverity = "Not reliably assessed from this single image";
            p.DiagnosticConfidenceNote = "Model score is not a calibrated probability of disease. Confirm the actual crop and condition.";
            p.TreatmentPrecautions = ["Do not select fungicides, insecticides or bactericides from an image prediction alone.",
                "Use only locally registered crop-specific treatments and observe label instructions and pre-harvest intervals."];
            p.ExpertAdvice = "Seek local agricultural extension or plant-pathology advice if symptoms spread or losses increase.";
            return;
        }

        if (!p.Category.Equals("fruit", StringComparison.OrdinalIgnoreCase)) return;
        var labels = (p.FruitObservations?.Count > 0 ? p.FruitObservations : p.Detections)
            .Select(d => Normalize(d.Label)).Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool visibleDefect = labels.Overlaps(["rot", "scab", "blotch", "bruise"]);
        if (!visibleDefect)
        {
            p.DiseaseDescription = "No disease was established by the available fruit-defect detector. A fresh_fruit class or absence of boxes does not prove the fruit is healthy.";
            return;
        }
        var possibilities = new List<string>();
        if (labels.Contains("rot")) possibilities.Add("Visual rot-like regions can arise from fungal or bacterial decay or noninfectious damage; the cause is not identified.");
        if (labels.Contains("scab")) possibilities.Add("Scab-like marks can result from several infectious or environmental conditions; inspect the fruit and crop history.");
        if (labels.Contains("blotch")) possibilities.Add("Blotch-like discoloration can reflect multiple causes including physiological stress or infection.");
        if (labels.Contains("bruise")) possibilities.Add("Bruise-like marks are often associated with handling or impact injury, not necessarily disease.");
        p.DiseaseDescription = "The fruit model detected visual defect categories, but does not identify a pathogen or crop disease. The following are possible explanations, not diagnoses.";
        p.PossibleCauses = possibilities.ToArray();
        p.ObservedSymptoms = labels.Where(x => x != "fresh fruit").Select(x => "Model-labelled visual region: " + x).ToArray();
        p.RecommendedActions = ["Inspect and photograph each defect closely, including a cut surface only where safe and appropriate.",
            "Separate fruit showing spreading decay from sound produce; document storage and handling conditions.",
            "Seek local diagnosis before deciding on any crop treatment."];
        p.OrganicCulturalOptions = ["Keep harvest containers clean and minimize fruit bruising.", "Avoid prolonged surface wetness and improve airflow during storage where appropriate."];
        p.PreventionAdvice = ["Record variety, harvest date, weather, handling, and storage conditions.", "Monitor whether defects spread within the batch."];
        p.TreatmentPrecautions = ["Do not infer a specific disease or spray a pesticide based on rot/scab/blotch/bruise detector labels.",
            "Follow locally registered crop-specific labels and pre-harvest intervals if an expert later recommends treatment."];
        p.ExpertAdvice = "For spreading damage or losses, request an agricultural extension or diagnostic laboratory assessment.";
        p.DiseaseSeverity = "Not assessed by this model";
    }
}
