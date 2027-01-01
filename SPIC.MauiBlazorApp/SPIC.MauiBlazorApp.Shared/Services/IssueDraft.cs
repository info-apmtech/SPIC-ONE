using System.Net.Http.Headers;
using System.Net.Http.Json;
using SPIC.Core.DTOs;

namespace SPIC.MauiBlazorApp.Shared.Services
{
    /// <summary>What the two "report an issue" forms collect, and how it is posted.</summary>
    public sealed class IssueDraft
    {
        public sealed record Image(string Name, string ContentType, byte[] Bytes)
        {
            public string DataUrl => $"data:{ContentType};base64,{Convert.ToBase64String(Bytes)}";
        }

        public string Module { get; set; } = "";
        public string Description { get; set; } = "";
        public List<Image> Images { get; } = new();

        public void Clear()
        {
            Module = "";
            Description = "";
            Images.Clear();
        }

        /// <summary>The multipart body both endpoints read; <paramref name="extra"/> adds the public form's fields.</summary>
        public MultipartFormDataContent ToContent(params (string Name, string Value)[] extra)
        {
            var content = new MultipartFormDataContent
            {
                { new StringContent(Module), "module" },
                { new StringContent(Description), "description" }
            };
            foreach (var (name, value) in extra)
                content.Add(new StringContent(value), name);
            foreach (var image in Images)
            {
                var file = new ByteArrayContent(image.Bytes);
                if (MediaTypeHeaderValue.TryParse(image.ContentType, out var type)) file.Headers.ContentType = type;
                content.Add(file, "files", image.Name);
            }
            return content;
        }

        /// <summary>The API's own words for a failed call, else a plain fallback.</summary>
        public static async Task<string> ErrorAsync(HttpResponseMessage response, string fallback = "Something went wrong. Please try again.")
        {
            try
            {
                var error = await response.Content.ReadFromJsonAsync<IssueErrorDto>();
                return string.IsNullOrWhiteSpace(error?.Message) ? fallback : error.Message;
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                return fallback;
            }
        }
    }
}
