using Azure.Monitor.OpenTelemetry.Exporter;
using LoanOrigination.Api.Endpoints;
using LoanOrigination.Api.Infrastructure;
using LoanOrigination.Domain;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

var cs = builder.Configuration.GetConnectionString("Loans") ?? "Host=localhost;Database=loans;Username=loans;Password=loans";
builder.Services.AddDbContext<LoansDbContext>(o =>
{
    if (builder.Configuration["Database:Provider"] == "Sqlite") o.UseSqlite(cs); else o.UseNpgsql(cs);
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(builder.Configuration.GetSection("CreditPolicy").Get<CreditPolicy>() ?? new CreditPolicy());
foreach (var rule in new[] { typeof(KycRule), typeof(AgeRule), typeof(LoanLimitsRule), typeof(BureauScoreRule), typeof(ExposureRule) })
    builder.Services.AddSingleton(typeof(IDecisionRule), rule);
builder.Services.AddSingleton<DecisionEngine>();
builder.Services.AddSingleton<LoanMetrics>();

builder.Services.AddSingleton<ApplicantLock>();
builder.Services.AddKafkaMessaging(builder.Configuration);
builder.Services.AddKafkaConsumer<LoanStatusHandler>(builder.Configuration, builder.Configuration["Kafka:Topics:LoanStatus"] ?? "loan.status-changed");
builder.Services.AddServiceBusTransport<LoanStatusHandler>(builder.Configuration, "loan.status-changed"); // Azure Service Bus when configured
builder.Services.AddSingleton<OutboxDispatcher>();
if (builder.Configuration["Outbox:Enabled"] != "false")
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());

builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<LoansDbContext>("database", tags: ["ready"]);
// Telemetry: traces (HTTP in and out, Kafka publish and consume), metrics (HTTP, .NET runtime, business counters)
// and logs, all over OTLP to the collector. Logs are JSON on stdout too, with trace ids for correlation.
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);
builder.Logging.AddOpenTelemetry(o => { o.IncludeFormattedMessage = true; o.IncludeScopes = true; });
// Application Insights: set APPLICATIONINSIGHTS_CONNECTION_STRING and traces, metrics and logs are exported there too.
var appInsights = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("loan-origination", serviceVersion: "1.0.0"))
    .WithTracing(t => { t.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource(KafkaTelemetry.SourceName).AddSource("Azure.Messaging.ServiceBus.*").AddOtlpExporter(); if (!string.IsNullOrWhiteSpace(appInsights)) t.AddAzureMonitorTraceExporter(o => o.ConnectionString = appInsights); })
    .WithMetrics(m => { m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentation().AddMeter(LoanMetrics.MeterName).AddOtlpExporter(); if (!string.IsNullOrWhiteSpace(appInsights)) m.AddAzureMonitorMetricExporter(o => o.ConnectionString = appInsights); })
    .WithLogging(l => { l.AddOtlpExporter(); if (!string.IsNullOrWhiteSpace(appInsights)) l.AddAzureMonitorLogExporter(o => o.ConnectionString = appInsights); });

var app = builder.Build();
app.UseExceptionHandler();
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<LoansDbContext>().Database.EnsureCreated();

app.MapOpenApi();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });  // process is up
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") }); // database and Kafka reachable
app.MapApplicationEndpoints();
app.Run();

public partial class Program;
