using System;
using System.Collections.Generic;
using SpicAPI.Services;

namespace SpicAPI.Services;

/// <summary>
/// Curated educational text for model-supported disease classes. This is NOT a
/// classifier. Do not use this catalog to turn a low-confidence candidate into a diagnosis.
/// Add exact crop/disease keys only after agronomy review.
/// </summary>
public static class DiseaseDetailCatalog
{
    private sealed record Entry(string Description, string[] Symptoms, string[] Causes,
        string[] Management, string[] Prevention);

    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tomato|early blight"] = new(
            "Early blight is commonly associated with Alternaria species. Similar markings may have other causes.",
            ["Dark brown lesions on older leaves, often with concentric rings", "Yellowing around lesions", "Leaves may dry and drop"],
            ["Fungal infection under favorable warm, humid conditions", "Infected crop debris and splash dispersal"],
            ["Inspect multiple plants and confirm the diagnosis with local agricultural extension support", "Remove badly affected debris following local guidance", "Use only locally approved plant-protection products according to their label if an expert recommends treatment"],
            ["Improve air movement and avoid prolonged leaf wetness where practical", "Rotate crops and use clean planting materials"]),
        ["tomato|late blight"] = new(
            "Late blight is associated with Phytophthora infestans and can spread rapidly under cool, moist conditions.",
            ["Water-soaked or dark lesions on leaves", "Rapid browning of foliage", "Possible dark lesions on stems or fruit"],
            ["Oomycete infection", "Prolonged leaf wetness and favorable weather"],
            ["Seek prompt local agricultural advice, especially if lesions spread rapidly", "Isolate or remove badly affected material as locally recommended", "Use only regionally approved control products with professional guidance"],
            ["Use healthy planting material", "Monitor fields during wet weather", "Reduce unnecessary leaf wetness"]),
        ["potato|early blight"] = new(
            "Early blight in potato is commonly associated with Alternaria species.",
            ["Brown lesions with concentric rings on leaves", "Yellowing and loss of older foliage"],
            ["Fungal infection in favorable weather", "Infected plant residues"],
            ["Verify symptoms with an extension officer", "Remove infected debris under local agronomic guidance"],
            ["Crop rotation", "Healthy planting material", "Field sanitation"]),
        ["potato|late blight"] = new(
            "Late blight of potato is caused by Phytophthora infestans; visual appearance alone does not prove this diagnosis.",
            ["Dark, water-soaked leaf lesions", "Rapid foliar collapse in conducive conditions"],
            ["Oomycete infection", "Cool, wet conditions"],
            ["Request prompt local disease confirmation", "Follow regionally approved management recommendations"],
            ["Healthy seed tubers", "Frequent scouting during wet weather"]),
        ["rice|brown spot"] = new(
            "Rice brown spot is commonly associated with Bipolaris oryzae; grain discoloration can have multiple causes.",
            ["Brown lesions on leaves", "Dark or discolored spots may occur on grains", "Variable grain discoloration"],
            ["Fungal infection", "Crop stress and environmental conditions may contribute"],
            ["Examine grains and plants separately; confirm with a plant pathology laboratory if necessary", "Check grain drying, moisture and storage condition"],
            ["Use healthy seed", "Follow local balanced nutrient and field-management guidance", "Dry and store harvested grain appropriately"]),
        ["corn maize|common rust"] = new(
            "Common rust of maize is associated with Puccinia sorghi.",
            ["Reddish-brown raised pustules on leaves", "Pustules may break open"],
            ["Fungal spores spread by wind"],
            ["Confirm typical rust pustules before intervention", "Consult local agronomists for management options"],
            ["Scout susceptible varieties", "Follow locally recommended resistant varieties and crop practices"])
    };

    public static void Enrich(DownloadedAgricultureOnnxService.Prediction prediction)
    {
        var accepted = prediction.DiseaseAssessmentStatus.Contains("Preliminary model prediction", StringComparison.OrdinalIgnoreCase);
        var healthy = prediction.AffectedDisease.StartsWith("No disease predicted", StringComparison.OrdinalIgnoreCase);
        var validDisease = accepted && !healthy &&
            !prediction.AffectedDisease.StartsWith("Unable", StringComparison.OrdinalIgnoreCase) &&
            !prediction.AffectedDisease.StartsWith("Not", StringComparison.OrdinalIgnoreCase);

        // General agronomic guidance is educational and deliberately non-chemical.
        // Never imply that the image itself proves bacterial/fungal etiology.
        prediction.OrganicCulturalOptions =
        [
            "Avoid moving visibly damaged produce or plant material into healthy batches until inspected.",
            "Keep tools and harvesting containers clean; avoid damaging healthy leaves and fruit.",
            "Improve airflow and reduce prolonged leaf wetness where practical for the crop."
        ];
        prediction.TreatmentPrecautions =
        [
            "Do not apply fungicides, bactericides or other pesticides based solely on this image assessment.",
            "Only use products approved for the identified crop, disease and jurisdiction; follow label directions and pre-harvest intervals.",
            "Seek local extension advice before treatment if the crop, disease or severity remains uncertain."
        ];
        prediction.ExpertAdvice = "Seek local agricultural extension or plant-pathology advice if damage spreads, losses increase, or the diagnosis is uncertain.";

        // This catalog contains reference symptoms, NOT symptoms inferred from pixels.
        prediction.DiseaseSeverity = "Not assessed from this image";
        prediction.DiagnosticConfidenceNote = prediction.ScoreAvailable
            ? "Model class score is not a calibrated probability or clinical confirmation."
            : "No disease-class confidence score is available.";

        if (healthy && accepted)
        {
            prediction.DiseaseDescription = "The selected model predicted its healthy class; this does not rule out unseen disease.";
            prediction.RecommendedActions = ["Inspect additional representative plants or samples if symptoms are visible."];
            prediction.PreventionAdvice = ["Continue routine scouting and crop hygiene."];
            return;
        }

        if (!validDisease)
        {
            prediction.DiseaseDescription = "A specific disease has not been identified by a compatible, accepted model prediction.";
            prediction.ObservedSymptoms = [];
            prediction.PossibleCauses = [];
            prediction.RecommendedActions =
                ["Choose the correct image category (leaf, fruit, or harvested grain).",
                 "Capture a clear close-up of the affected area and a second image showing the whole plant or sample.",
                 "Consult local agricultural extension or a plant pathology laboratory for diagnosis before treatment."];
            prediction.PreventionAdvice =
                ["Keep sample details such as crop, variety, location, growing stage and recent weather."];
            return;
        }

        var crop = Normalize(prediction.KnownCrop);
        var disease = Normalize(prediction.AffectedDisease);
        if (Entries.TryGetValue(crop + "|" + disease, out var item))
        {
            prediction.DiseaseDescription = item.Description;
            prediction.ObservedSymptoms = item.Symptoms;
            prediction.PossibleCauses = item.Causes;
            prediction.RecommendedActions = item.Management;
            prediction.PreventionAdvice = item.Prevention;
        }
        else
        {
            prediction.DiseaseDescription = "Preliminary model class: " + prediction.AffectedDisease + ". No crop-specific reviewed disease guidance is available for this class.";
            prediction.ObservedSymptoms = [];
            prediction.PossibleCauses = [];
            prediction.RecommendedActions =
                ["Compare the image and crop with a trusted agricultural reference or local extension officer.",
                 "Do not apply a pesticide solely based on this prediction."];
            prediction.PreventionAdvice = ["Continue regular scouting and follow local crop-management recommendations."];
        }
    }

    private static string Normalize(string input)
    {
        string value = input.Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        value = System.Text.RegularExpressions.Regex.Replace(value, @"\s+", " ");
        return value switch
        {
            "paddy" or "paddy rice" => "rice",
            "maize" or "corn" or "corn (maize)" => "corn maize",
            "bell pepper" or "capsicum" => "pepper bell",
            _ => value
        };
    }
}
