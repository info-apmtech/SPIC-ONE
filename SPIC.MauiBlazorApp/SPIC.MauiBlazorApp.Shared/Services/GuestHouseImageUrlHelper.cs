using System.Net.Http;

namespace SPIC.MauiBlazorApp.Shared.Services;

/// <summary>
/// Shared authenticated image URL and placeholder helper for Guest House customer pages
/// (MyBookings, BookingDetails). Ensures protected API image URLs normalize slashes/prefixes,
/// carry the active bearer token once hydrated, and fall back cleanly to the gallery image
/// instead of rendering broken-image icons.
/// </summary>
public static class GuestHouseImageUrlHelper
{
    public const string FallbackImage =
        "_content/SPIC.MauiBlazorApp.Shared/Images/Gallery/image20.jpg";

    public static string? ResolveToken(LoginState loginState, HttpClient http)
    {
        var token = !string.IsNullOrWhiteSpace(loginState.Token)
            ? loginState.Token
            : http.DefaultRequestHeaders.Authorization?.Parameter;

        if (string.IsNullOrWhiteSpace(token))
            return null;

        return token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? token["Bearer ".Length..].Trim()
            : token.Trim();
    }

    public static bool HasToken(LoginState loginState, HttpClient http) =>
        !string.IsNullOrWhiteSpace(ResolveToken(loginState, http));

    public static string GetImageUrl(string? path, HttpClient http, LoginState loginState)
    {
        if (string.IsNullOrWhiteSpace(path)) return FallbackImage;

        var normalized = path.Trim().Replace('\\', '/');
        if (normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        if (normalized.StartsWith("_content/", StringComparison.OrdinalIgnoreCase))
            return normalized;
        if (normalized.StartsWith("/_content/", StringComparison.OrdinalIgnoreCase))
            return normalized.TrimStart('/');
        if (normalized.StartsWith("~/_content/", StringComparison.OrdinalIgnoreCase))
            return normalized[2..];

        var stripped = normalized.TrimStart('~', '/');
        if (stripped.StartsWith("Images/", StringComparison.OrdinalIgnoreCase))
            return $"_content/SPIC.MauiBlazorApp.Shared/{stripped}";

        var token = ResolveToken(loginState, http);
        if (string.IsNullOrWhiteSpace(token))
            return FallbackImage;

        var baseUrl = http.BaseAddress?.ToString().TrimEnd('/') ?? "";
        var relative = string.Join("/",
            stripped.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
        if (string.IsNullOrWhiteSpace(relative))
            return FallbackImage;

        return $"{baseUrl}/api/GuestHouseBooking/image/{relative}?access_token={Uri.EscapeDataString(token)}";
    }
}
