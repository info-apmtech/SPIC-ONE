namespace SpicAPI.Services;

/// <summary>
/// General crop-care information keyed to a model class label.
/// These are NOT image-observed symptoms or a validated diagnosis.
/// No pesticide, fungicide, product or dosing advice is supplied.
/// </summary>
public static class PlantDiseaseRecommendations
{
    public static (string[] Symptoms, string[] Causes, string[] Recommendations, string[] Prevention)
        Get(string disease)
    {
        var name = (disease ?? "").ToLowerInvariant().Replace('_', ' ').Trim();

        if (name == "healthy")
            return (
                [], [],
                ["Continue routine crop monitoring and maintain appropriate irrigation and nutrition."],
                ["Keep tools clean and inspect plants regularly for changes."]);

        if (name.Contains("early blight"))
            return (
                ["Typical signs may include brown target-like leaf lesions and nearby yellowing."],
                ["A fungal leaf disease may be involved; prolonged leaf wetness can favor infection."],
                ["Inspect upper and lower leaves and nearby plants for similar lesions.",
                 "Avoid overhead watering and remove severely affected debris following local advice.",
                 "Confirm with an agricultural expert before selecting any plant-protection treatment."],
                ["Improve airflow and plant spacing where practical.",
                 "Remove infected crop residues and rotate crops when appropriate."]);

        if (name.Contains("late blight"))
            return (
                ["Typical signs may include irregular water-soaked lesions that turn brown."],
                ["Late blight can be associated with Phytophthora and extended cool, wet conditions."],
                ["Inspect the whole crop promptly, especially during damp weather.",
                 "Avoid moving potentially infected plant material between plots.",
                 "Seek prompt local agricultural guidance for confirmation and management."],
                ["Reduce prolonged leaf wetness where possible.",
                 "Monitor local crop disease alerts and practice field hygiene."]);

        if (name.Contains("bacterial spot"))
            return (
                ["Typical signs may include small dark spots, sometimes with yellowed surrounding tissue."],
                ["A bacterial infection may spread through splashing water and contaminated material."],
                ["Inspect surrounding plants and avoid working with wet foliage.",
                 "Sanitize pruning tools and seek expert confirmation before treatment."],
                ["Use clean planting material.", "Avoid overhead irrigation where practical."]);

        if (name.Contains("septoria"))
            return (
                ["Typical signs may include small round leaf spots with darker margins."],
                ["Septoria leaf spot is associated with fungal infection favored by moisture."],
                ["Inspect lower foliage for new lesions.",
                 "Remove affected debris carefully and ask an expert to confirm the problem."],
                ["Avoid prolonged wet foliage.", "Improve ventilation and remove infected crop residues."]);

        if (name.Contains("leaf mold"))
            return (
                ["Typical signs may include yellow patches on upper leaf surfaces and mold-like growth underneath."],
                ["High humidity and poor airflow can contribute to leaf mold."],
                ["Check undersides of affected leaves.",
                 "Reduce excessive humidity and obtain expert confirmation before treatment."],
                ["Increase ventilation and avoid prolonged leaf wetness."]);

        if (name.Contains("spider mite"))
            return (
                ["Typical signs may include fine leaf stippling, bronzing or webbing."],
                ["Feeding by spider mites may be involved."],
                ["Inspect leaf undersides with a magnifier for live mites.",
                 "Identify the pest before considering a control product."],
                ["Monitor plants regularly and avoid unnecessary broad-spectrum sprays."]);

        if (name.Contains("target spot"))
            return (
                ["Typical signs may include brown concentric or target-like lesions."],
                ["A fungal leaf disease may be involved, especially under humid conditions."],
                ["Inspect affected foliage and photograph progression.",
                 "Seek local confirmation before choosing treatment."],
                ["Improve airflow and remove infected debris."]);

        if (name.Contains("yellowleaf") || name.Contains("yellow leaf") || name.Contains("curl virus"))
            return (
                ["Typical signs may include leaf curling, yellowing and stunted growth."],
                ["A viral disease transmitted by insect vectors may be involved."],
                ["Inspect for whiteflies and review nearby plants.",
                 "Seek local extension advice; pesticides do not cure established virus infection."],
                ["Use healthy transplants and monitor insect vectors."]);

        if (name.Contains("mosaic virus"))
            return (
                ["Typical signs may include mottled or mosaic-like light and dark green patches."],
                ["A plant virus may be involved; spread may occur through contaminated plant material or handling."],
                ["Avoid moving potentially infected plant material and seek diagnostic confirmation.",
                 "Disinfect tools used on affected plants."],
                ["Use healthy planting material and good tool hygiene."]);

        return GetUnknown();
    }

    public static (string[] Symptoms, string[] Causes, string[] Recommendations, string[] Prevention)
        GetUnknown() => (
            [], [],
            ["Take clear photos of both leaf surfaces and the entire plant.",
             "Avoid applying crop-protection chemicals based only on a low-confidence image prediction.",
             "Consult a local agricultural expert for confirmation."],
            ["Monitor neighboring plants and maintain suitable watering and field hygiene."]);
}
