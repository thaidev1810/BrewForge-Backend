using System.Globalization;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using BrewForge.Application.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BrewForge.Infrastructure.Forecasting;

public sealed class ModelApiOptions
{
    public const string Section = "ModelApi";

    /// <summary>Address of the model server. Empty switches the models off.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>The key the model server asks for. A secret.</summary>
    public string Key { get; set; } = "";

    /// <summary>
    /// SHA-256 fingerprint of the certificate of a server that has no domain name
    /// and therefore signs its own. When set, exactly that certificate is accepted
    /// and no other. Leave empty for a certificate from a public authority.
    /// </summary>
    public string CertificateSha256 { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 5;
}

/// <summary>
/// Remembers a failed call for a short while, so that an unreachable model
/// server delays one request and not every request after it.
/// </summary>
public sealed class ModelApiState(TimeProvider clock)
{
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(30);

    private long _pausedUntilTicks;

    public bool IsPaused => clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _pausedUntilTicks);

    public void ReportFailure() => Interlocked.Exchange(ref _pausedUntilTicks, (clock.GetUtcNow() + Pause).UtcTicks);
}

public sealed class RemoteForecastModel(
    HttpClient http,
    IOptions<ModelApiOptions> options,
    ModelApiState state,
    ILogger<RemoteForecastModel> logger) : IForecastModel
{
    /// <summary>The most rows the model server takes in one request.</summary>
    public const int MaxRowsPerRequest = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(options.Value.BaseUrl) && !string.IsNullOrWhiteSpace(options.Value.Key);

    public async Task<ForecastModelInfo?> GetInfoAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured || state.IsPaused) return null;

        try
        {
            using var request = Request(HttpMethod.Get, "v1/models");
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = body.RootElement;

            var metrics = new[] { "demand", "spoilage" }.Select(name =>
            {
                var test = root.GetProperty("metrics").GetProperty(name).GetProperty("phelaTest");
                return new ForecastModelMetric(
                    name,
                    test.GetProperty("model").GetProperty("r2").GetDouble(),
                    test.GetProperty("ceiling").GetProperty("r2").GetDouble(),
                    test.GetProperty("model").GetProperty("mapePct").GetDouble());
            }).ToList();

            return new ForecastModelInfo(
                root.GetProperty("version").GetString() ?? "",
                root.GetProperty("trainedAt").GetString() ?? "",
                (root.GetProperty("dataSource").GetString() ?? "")
                    .StartsWith("SIMULATED", StringComparison.OrdinalIgnoreCase),
                metrics);
        }
        catch (Exception exception) when (IsServerFailure(exception, cancellationToken))
        {
            ReportFailure(exception, "v1/models");
            return null;
        }
    }

    public Task<ForecastResult?> PredictSpoilagePctAsync(IReadOnlyList<SpoilageInput> inputs,
        CancellationToken cancellationToken) =>
        SendAsync("v1/spoilage", "spoilagePct", inputs, input =>
        {
            // The server leaves ice and water out itself. Given nothing else, it
            // falls back to what it knows about the recipe.
            var ingredients = input.Ingredients
                .Where(i => i.ShelfLifeHours > 0 && !ForecastIngredients.IsIceOrWater(i.Code))
                .Select(i => new { code = i.Code, shelfLifeHours = i.ShelfLifeHours })
                .ToList();
            return new
            {
                recipeCode = input.RecipeCode,
                ingredients = ingredients.Count > 0 ? ingredients : null,
                batchPrepCount = input.BatchPrepCount,
                certifiedStaffRatio = Math.Clamp(input.CertifiedStaffRatio, 0.0, 1.0),
            };
        }, cancellationToken);

    public Task<ForecastResult?> PredictCupsAsync(IReadOnlyList<DemandInput> inputs,
        CancellationToken cancellationToken) =>
        SendAsync("v1/demand", "predictedCups", inputs, input => new
        {
            recipeCode = input.RecipeCode,
            date = input.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            trafficIndex = input.TrafficIndex,
            certifiedStaffRatio = Math.Clamp(input.CertifiedStaffRatio, 0.0, 1.0),
        }, cancellationToken);

    private async Task<ForecastResult?> SendAsync<TInput>(string path, string valueName,
        IReadOnlyList<TInput> inputs, Func<TInput, object> toRow, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0 || !IsConfigured || state.IsPaused) return null;

        try
        {
            var values = new double?[inputs.Count];
            var version = "";
            var offset = 0;
            foreach (var chunk in inputs.Chunk(MaxRowsPerRequest))
            {
                using var request = Request(HttpMethod.Post, path);
                request.Content = JsonContent.Create(new { items = chunk.Select(toRow).ToArray() }, options: Json);

                using var response = await http.SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

                version = body.RootElement.GetProperty("modelVersion").GetString() ?? "";
                foreach (var row in body.RootElement.GetProperty("results").EnumerateArray())
                {
                    var index = row.GetProperty("index").GetInt32();
                    if (index >= 0 && index < chunk.Length && row.GetProperty("ok").GetBoolean())
                    {
                        values[offset + index] = row.GetProperty(valueName).GetDouble();
                    }
                }
                offset += chunk.Length;
            }

            logger.LogInformation("Model server {Path}: {Answered} of {Rows} rows, model {Version}",
                path, values.Count(v => v.HasValue), values.Length, version);
            return new ForecastResult(version, values);
        }
        catch (Exception exception) when (IsServerFailure(exception, cancellationToken))
        {
            ReportFailure(exception, path);
            return null;
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var baseUrl = new Uri(options.Value.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var request = new HttpRequestMessage(method, new Uri(baseUrl, path));
        request.Headers.Add("X-API-Key", options.Value.Key);
        return request;
    }

    private static bool IsServerFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or JsonException or UriFormatException
            or KeyNotFoundException or InvalidOperationException or FormatException
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private void ReportFailure(Exception exception, string path)
    {
        state.ReportFailure();
        logger.LogWarning(exception,
            "Model server {Path} did not answer. Using the built-in estimate for the next {Seconds} s",
            path, ModelApiState.Pause.TotalSeconds);
    }

    /// <summary>The HTTP handler, which pins the certificate when a fingerprint is configured.</summary>
    public static SocketsHttpHandler CreateHandler(ModelApiOptions settings)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

        var fingerprint = settings.CertificateSha256.Replace(":", "", StringComparison.Ordinal).Trim();
        if (fingerprint.Length == 0) return handler;

        // A wrong value stops here with a clear error instead of silently trusting anything.
        var expected = Convert.FromHexString(fingerprint);
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null &&
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.GetRawCertData()), expected),
        };
        return handler;
    }
}
