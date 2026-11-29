using System.Net;
using System.Text;
using System.Text.Json;
using BrewForge.Application.Abstractions;
using BrewForge.Infrastructure.Forecasting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BrewForge.Api.Tests.Forecasting;

public sealed class RemoteForecastModelTests
{
    private sealed class Stub(Func<string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Url, string? Key, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.ToString(), request.Headers.GetValues("X-API-Key").Single(), body));
            return answer(body);
        }
    }

    private static RemoteForecastModel Client(Stub stub, string baseUrl = "https://models.test:80") =>
        new(new HttpClient(stub), Options.Create(new ModelApiOptions { BaseUrl = baseUrl, Key = "test-key" }),
            new ModelApiState(TimeProvider.System), NullLogger<RemoteForecastModel>.Instance);

    private static HttpResponseMessage EveryRowOk(string body)
    {
        using var request = JsonDocument.Parse(body);
        var rows = Enumerable.Range(0, request.RootElement.GetProperty("items").GetArrayLength())
            .Select(i => i == 1
                ? (object)new { index = i, ok = false, error = "unknown" }
                : new { index = i, ok = true, spoilagePct = 2.5 });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { modelVersion = "v", results = rows }),
                Encoding.UTF8, "application/json"),
        };
    }

    private static SpoilageInput Drink() =>
        new("PL01", [new ShelfIngredient("ING-ICE", 2), new ShelfIngredient("ING-MILK", 4)], 3, 0.9);

    [Fact]
    public async Task Sends_the_key_leaves_ice_out_and_splits_large_batches()
    {
        using var stub = new Stub(EveryRowOk);

        var result = await Client(stub).PredictSpoilagePctAsync(
            Enumerable.Repeat(Drink(), 1500).ToList(), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(1500, result.Values.Count);
        Assert.Equal(2.5, result.Values[0]);
        Assert.Null(result.Values[1]);
        Assert.Null(result.Values[1001]);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("https://models.test:80/v1/spoilage", stub.Requests[0].Url);
        Assert.Equal("test-key", stub.Requests[0].Key);
        Assert.Contains("ING-MILK", stub.Requests[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("ING-ICE", stub.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_server_gives_no_answer_and_is_left_alone_for_a_while()
    {
        using var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var client = Client(stub);

        Assert.Null(await client.PredictSpoilagePctAsync([Drink()], CancellationToken.None));
        Assert.Null(await client.PredictSpoilagePctAsync([Drink()], CancellationToken.None));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Reads_what_the_server_is_running()
    {
        const string answer = """
            {"version":"v","trainedAt":"2026-11-29T00:00:00+00:00","dataSource":"SIMULATED sales",
             "metrics":{"demand":{"phelaTest":{"model":{"r2":0.9,"mapePct":24.7},"ceiling":{"r2":0.91}}},
                        "spoilage":{"phelaTest":{"model":{"r2":0.81,"mapePct":2.6},"ceiling":{"r2":0.84}}}}}
            """;
        using var stub = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(answer, Encoding.UTF8, "application/json"),
        });

        var info = await Client(stub).GetInfoAsync(CancellationToken.None);

        Assert.NotNull(info);
        Assert.True(info.SimulatedTrainingData);
        Assert.Equal(["demand", "spoilage"], info.Metrics.Select(m => m.Name));
        Assert.Equal(0.84, info.Metrics[1].CeilingR2);
        Assert.Equal("https://models.test:80/v1/models", stub.Requests[0].Url);
        Assert.Equal("test-key", stub.Requests[0].Key);
    }

    [Fact]
    public async Task Without_an_address_nothing_is_sent()
    {
        using var stub = new Stub(EveryRowOk);

        Assert.Null(await Client(stub, "").PredictSpoilagePctAsync([Drink()], CancellationToken.None));
        Assert.Empty(stub.Requests);
    }
}
