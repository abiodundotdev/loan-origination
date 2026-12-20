using System.Net;
using System.Net.Http.Json;
using LoanOrigination.Api.Endpoints;
using LoanOrigination.Api.Infrastructure;
using LoanOrigination.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace LoanOrigination.Tests;

public sealed record SentEvent(string Topic, string Key, string Payload, Guid EventId, string Type, IReadOnlyDictionary<string, string>? Headers);

/// <summary>Captures produced events; can be told to fail to exercise retries.</summary>
public sealed class FakeProducer : IEventProducer
{
    public System.Collections.Concurrent.ConcurrentQueue<SentEvent> Sent { get; } = new();
    public bool Fail { get; set; }
    public Task ProduceAsync(string topic, string key, string payload, Guid eventId, string eventType, CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        if (Fail) throw new InvalidOperationException("broker unavailable");
        Sent.Enqueue(new(topic, key, payload, eventId, eventType, extraHeaders));
        return Task.CompletedTask;
    }
}

public sealed class LoansApiFactory : WebApplicationFactory<Program>
{
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero));
    public FakeProducer Publisher { get; } = new();
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"loans-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Database:Provider", "Sqlite");
        builder.UseSetting("ConnectionStrings:Loans", $"Data Source={_db}");
        builder.UseSetting("Outbox:Enabled", "false"); // tests drive the dispatcher directly
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(Clock);
            s.RemoveAll<IEventProducer>(); s.AddSingleton<IEventProducer>(Publisher);
        });
    }
}

public class ApiAndOutboxTests(LoansApiFactory factory) : IClassFixture<LoansApiFactory>
{
    private readonly HttpClient _http = factory.CreateClient();

    private static ApplicationRequest Request(string id = "app-7") =>
        new(new ApplicantProfile(id, 400_000m, 0m, 700, true, 35, 0m), new LoanRequest(300_000m, 6, "ngn"));

    private async Task<HttpResponseMessage> Post(ApplicationRequest body, string key)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, "/applications") { Content = JsonContent.Create(body) };
        msg.Headers.Add("Idempotency-Key", key);
        return await _http.SendAsync(msg);
    }

    [Fact]
    public async Task Decision_is_stored_with_its_audit_trail_and_an_outbox_event()
    {
        var res = await Post(Request(), "key-1");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = (await res.Content.ReadFromJsonAsync<ApplicationResponse>())!;
        Assert.Equal("Approved", body.Outcome);
        Assert.Equal(6, body.Rules.Count);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LoansDbContext>();
        var outbox = await db.Outbox.SingleAsync(m => m.Payload.Contains(body.Id.ToString()));
        Assert.Equal("loan.approved", outbox.Type);
        Assert.Null(outbox.DispatchedAt);
    }

    [Fact]
    public async Task Retried_request_with_the_same_key_returns_the_first_decision()
    {
        var first = (await (await Post(Request("app-8"), "key-2")).Content.ReadFromJsonAsync<ApplicationResponse>())!;
        var retry = await Post(Request("app-8"), "key-2");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(first.Id, (await retry.Content.ReadFromJsonAsync<ApplicationResponse>())!.Id);
    }

    [Fact]
    public async Task Missing_idempotency_key_is_rejected()
    {
        var res = await _http.PostAsJsonAsync("/applications", Request());
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Dispatcher_publishes_retries_with_backoff_and_marks_messages_sent()
    {
        await Post(Request("app-9"), "key-3");
        var dispatcher = factory.Services.GetRequiredService<OutboxDispatcher>();

        factory.Publisher.Fail = true;
        await dispatcher.DispatchPendingAsync(default);
        Assert.Equal(0, await dispatcher.DispatchPendingAsync(default)); // still inside the back-off window

        factory.Publisher.Fail = false;
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await dispatcher.DispatchPendingAsync(default) >= 1);
        var sent = Assert.Single(factory.Publisher.Sent, m => m.Payload.Contains("app-9"));
        Assert.Equal("loan.decisions", sent.Topic);
        Assert.Equal("app-9", sent.Key);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LoansDbContext>();
        Assert.Empty(await db.Outbox.Where(m => m.DispatchedAt == null).ToListAsync());
    }

    [Fact]
    public async Task Parallel_applications_from_one_applicant_never_exceed_the_exposure_limit()
    {
        // Limit 5,000,000. Eight 2,000,000 applications arrive at once: only two fit (4,000,000).
        var body = new ApplicationRequest(new ApplicantProfile("app-race", 900_000m, 0m, 760, true, 40, 0m), new LoanRequest(2_000_000m, 24, "NGN"));
        var tasks = Enumerable.Range(0, 8).Select(i => Post(body, $"race-{i}")).ToList();
        var outcomes = new List<string>();
        foreach (var t in tasks) outcomes.Add((await (await t).Content.ReadFromJsonAsync<ApplicationResponse>())!.Outcome);
        Assert.Equal(2, outcomes.Count(o => o == "Approved"));
        Assert.Equal(6, outcomes.Count(o => o == "Declined"));
    }

    [Fact]
    public async Task Settled_loan_frees_exposure_through_the_kafka_handler()
    {
        var body = new ApplicationRequest(new ApplicantProfile("app-settle", 900_000m, 0m, 760, true, 40, 3_000_000m), new LoanRequest(2_000_000m, 24, "NGN"));
        var first = (await (await Post(body, "settle-1")).Content.ReadFromJsonAsync<ApplicationResponse>())!;
        Assert.Equal("Approved", first.Outcome);
        Assert.Equal("Declined", (await (await Post(body, "settle-2")).Content.ReadFromJsonAsync<ApplicationResponse>())!.Outcome);

        var payload = $$"""{"loanId":"{{Guid.NewGuid()}}","applicationId":"{{first.Id}}","status":"Settled"}""";
        var worker = factory.Services.GetRequiredService<KafkaConsumerWorker<LoanStatusHandler>>();
        Assert.Equal(ProcessOutcome.Handled, await worker.ProcessAsync("loan.status-changed", "loan-1", payload, null, default));
        Assert.Equal(ProcessOutcome.Handled, await worker.ProcessAsync("loan.status-changed", "loan-1", payload, null, default)); // redelivery
        Assert.Equal("Approved", (await (await Post(body, "settle-3")).Content.ReadFromJsonAsync<ApplicationResponse>())!.Outcome);
    }

    [Fact]
    public async Task Malformed_messages_go_to_the_dead_letter_topic_without_retries()
    {
        var worker = factory.Services.GetRequiredService<KafkaConsumerWorker<LoanStatusHandler>>();
        Assert.Equal(ProcessOutcome.DeadLettered, await worker.ProcessAsync("loan.status-changed", "k", "{not json", null, default));
        var dlt = Assert.Single(factory.Publisher.Sent, e => e.Topic == "loan.status-changed.DLT");
        Assert.Contains("JsonException", dlt.Headers!["error"]);
        Assert.Equal("1", dlt.Headers!["attempts"]);
    }

    [Fact]
    public async Task Liveness_and_readiness_endpoints()
    {
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/health/ready")).StatusCode);
    }
}
