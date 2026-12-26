using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Helpers;

/// <summary>
/// Everything the page sends to or gets from Api/. The code for it is generated at build time: finding out at run time
/// how the first answers have to be read took a browser without JIT compiler, like an iPhone at an http:// address, almost two seconds.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, IncludeFields = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(AppSettingsResponse))]
[JsonSerializable(typeof(Clip))]
[JsonSerializable(typeof(ClipPagedResponse))]
[JsonSerializable(typeof(DateTime[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(ExportRequest))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(List<ExportItem>))]
[JsonSerializable(typeof(PrepareEventResponse))]
[JsonSerializable(typeof(SaveAppSettingsRequest))]
[JsonSerializable(typeof(SaveAppSettingsResponse))]
[JsonSerializable(typeof(TeslaConnectionStatus))]
[JsonSerializable(typeof(UpdateCheckResult))]
internal sealed partial class ApiJson : JsonSerializerContext
{
    public static JsonTypeInfo<T> Of<T>()
        => (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T)) ?? throw new NotSupportedException($"{typeof(T)} is missing in {nameof(ApiJson)}.");
}

public static class HttpClientJsonHelper
{
    public static async Task<TValue> GetJsonAsync<TValue>(
        this HttpClient client,
        [StringSyntax(StringSyntaxAttribute.Uri)] string requestUri,
        CancellationToken cancellationToken = default)
    {
        using var response = await client.GetAsync(requestUri, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.ReadJsonAsync<TValue>(cancellationToken);
    }

    public static Task<HttpResponseMessage> PostJsonAsync<TValue>(
        this HttpClient client,
        [StringSyntax(StringSyntaxAttribute.Uri)] string requestUri,
        TValue value)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, ApiJson.Of<TValue>()));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json", "utf-8");
        return client.PostAsync(requestUri, content);
    }

    public static async Task<TValue> ReadJsonAsync<TValue>(this HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        var json = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return json.Length == 0 ? default : JsonSerializer.Deserialize(json, ApiJson.Of<TValue>()); // ASP.NET sends nothing for null
    }

    /// <summary>The reason a request was refused, for the user. Error pages are not worth showing.</summary>
    public static async Task<string> ReadErrorAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return string.IsNullOrWhiteSpace(text) || text.StartsWith('<')
            ? $"The server answered with an error ({(int)response.StatusCode})."
            : text;
    }
}
