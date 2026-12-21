using System.Diagnostics;
using System.Text.Json;

namespace GPUDash;

internal sealed record ModelSample(string Name, string? Quantization, long? ContextLength,
    long? SizeBytes, long? VramBytes, DateTimeOffset? ExpiresAt = null);

internal sealed class OllamaTelemetry(HttpClient client)
{
    public async Task<TelemetryResult<IReadOnlyList<ModelSample>>> ReadModelsAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await client.GetAsync("http://127.0.0.1:11434/api/ps", cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return TelemetryResult<IReadOnlyList<ModelSample>>.Success(ParseModels(document.RootElement), timer.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TelemetryResult<IReadOnlyList<ModelSample>>.Failure("Ollama request timed out.", timer.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or FormatException)
        {
            return TelemetryResult<IReadOnlyList<ModelSample>>.Failure(ex.Message, timer.Elapsed.TotalMilliseconds);
        }
    }

    internal static IReadOnlyList<ModelSample> ParseModels(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("Ollama returned an invalid model list.");
        }

        var result = new List<ModelSample>();
        foreach (var model in models.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object || String(model, "name") is not { Length: > 0 } name)
            {
                throw new FormatException("Ollama returned a model without a name.");
            }
            string? quantization = null;
            if (model.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                quantization = String(details, "quantization_level");
            }
            result.Add(new ModelSample(name, quantization, Integer(model, "context_length"),
                Integer(model, "size"), Integer(model, "size_vram"), Date(model, "expires_at")));
        }
        return result;
    }

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Integer(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static DateTimeOffset? Date(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var date) ? date : null;
}
