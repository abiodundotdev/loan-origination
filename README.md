# loan-origination

A **loan origination and credit decision microservice** in C# on .NET 10. It takes a loan application, runs it through a versioned lending policy, prices it by risk, checks affordability, counter-offers a smaller loan when the request is too large, stores a full audit trail of why, and publishes the decision to **Kafka** through a **transactional outbox**. It also consumes loan status changes from the servicing system, so settled loans stop counting against a customer's exposure.

## What happens to an application

```mermaid
sequenceDiagram
    participant C as Client (app / partner)
    participant API as POST /applications
    participant E as DecisionEngine
    participant DB as PostgreSQL
    participant D as OutboxDispatcher
    participant K as Kafka

    C->>API: application + Idempotency-Key
    API->>DB: key seen before? return the stored decision
    API->>DB: begin; lock the applicant; read open exposure
    API->>E: Decide(applicant, request)
    E-->>API: outcome, offer, every rule result, policy version
    API->>DB: one transaction: application row + outbox row
    API-->>C: 201 decision
    loop every second
        D->>DB: pending outbox rows (due for retry)
        D->>K: publish to loan.decisions (key = applicant id, event-id header)
        D->>DB: mark dispatched, or record the error and back off
    end
```

## The decision

Every rule runs, even after one has failed, so the stored decision explains *all* the reasons (what a complaint handler or regulator asks for), not just the first.

| Rule | Decline when | Refer when |
|---|---|---|
| `kyc` | identity not verified | |
| `age` | below the minimum age | |
| `limits` | amount or tenor outside the product | |
| `bureau` | score below 550 | no bureau record (thin file), or score 550 to 619 |
| `exposure` | open exposure plus this loan above the limit | |
| `affordability` | debt-to-income above 40% and no smaller loan fits | debt-to-income above 40% but a smaller loan fits (counter-offer) |

**Risk-based pricing.** The annual rate comes from the bureau score band (750+: 18%, 680+: 24%, 620+: 30%, below: 36%).

**Affordability.** The monthly instalment is the standard reducing-balance formula `P * r / (1 - (1 + r)^-n)`. Debt-to-income counts existing monthly debt plus the new instalment.

**Counter-offers.** If the request breaks the debt-to-income limit, the engine inverts the instalment formula to find the largest principal that fits the applicant's remaining budget, rounded down to a whole thousand, and offers that instead of declining.

**Outcomes:** `Approved`, `CounterOffered`, `Referred` (manual review, with a provisional offer) or `Declined`.

**Versioned policy.** Limits live in `CreditPolicy` (bound from configuration) and every decision stores the policy version that produced it, so decisions stay explainable after the policy changes.

## Design decisions

**Transactional outbox.** Writing the decision and then publishing to the broker in two steps can lose events (crash in between) or announce decisions that were rolled back. Here the decision row and an `outbox_messages` row commit in one transaction. `OutboxDispatcher`, a hosted `BackgroundService`, publishes pending rows in order and marks them dispatched. If the broker is down, the decision still succeeds and the event goes out later.

**Retries with back-off, then park.** A failed publish records the error and waits 2, 4, 8 ... seconds before the next try (`NextAttemptAt`). After 8 attempts the message is parked for an operator instead of blocking the queue.

**At-least-once, duplicate-safe.** Each message carries a stable `event-id` header, and the producer is idempotent (`acks=all`, `enable.idempotence`), so consumers can de-duplicate on the id. Messages for one applicant keep their order: if one fails, later messages for the same key wait.

**Idempotent API.** `POST /applications` requires an `Idempotency-Key` header (unique index). A client retrying after a timeout gets the original decision back, never a second application.

**Rules as small classes.** Each rule implements `IDecisionRule` and is registered in DI, so adding a rule means adding one class and one test, without touching the engine.

## API

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/applications` | Submit an application (header `Idempotency-Key`); returns the decision |
| `GET` | `/applications/{id}` | Stored decision with its offer and rule results |
| `GET` | `/health/live`, `/health/ready` | Liveness; readiness (database and Kafka) |
| `GET` | `/openapi/v1.json` | OpenAPI document |

```bash
curl -X POST localhost:8080/applications \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: 7c1f0e' \
  -d '{"applicant":{"applicantId":"cus-42","monthlyIncome":400000,"existingMonthlyDebt":30000,"bureauScore":705,"kycVerified":true,"ageYears":31,"openExposure":0},
       "loan":{"amount":900000,"tenorMonths":12,"currency":"NGN"}}'
```

## Configuration

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStrings:Loans` | local PostgreSQL | database |
| `Kafka:BootstrapServers` | empty (log only, no consumer) | Kafka brokers |
| `Kafka:Topics:Decisions` | `loan.decisions` | topic for decision events |
| `Kafka:Topics:LoanStatus` | `loan.status-changed` | topic consumed for settled loans |
| `Kafka:SecurityProtocol`, `SaslMechanism`, `SaslUsername`, `SaslPassword` | empty | managed Kafka (Confluent Cloud, or Azure Event Hubs' Kafka endpoint with `SaslSsl` and `Plain`) |
| `CreditPolicy:*` | see `appsettings.json` | lending limits and policy version |


## Kafka

| Topic | Direction | Key | Events |
|---|---|---|---|
| `loan.decisions` | produced (outbox) | applicant id | `loan.approved`, `loan.counteroffered`, `loan.referred`, `loan.declined` |
| `loan.status-changed` | consumed | loan id | from the servicing system; `Settled` or `WrittenOff` closes the application's offer |
| `loan.status-changed.DLT` | produced on failure | loan id | malformed messages, or messages that failed 5 times |

The Kafka layer (`Infrastructure/Kafka.cs`) is shared by every consumer in the service:
- **Commit after processing.** Offsets are committed only after the handler finishes (at-least-once), and handlers are idempotent.
- **Retry, then dead-letter.** Transient errors are retried with exponential back-off. Malformed messages, `NonRetryableMessageException`, or five failed attempts send the message to `<topic>.DLT` with `error`, `original-topic` and `attempts` headers, so one bad message never blocks its partition.
- **One scope per message.** Each message gets its own DI scope (its own `DbContext`) and its own consumer span.
- **Clean rebalancing.** Partitions are assigned with the cooperative-sticky strategy, and the consumer leaves its group cleanly on shutdown, so rolling deployments rebalance quickly.
- **Tracing across services.** The W3C `traceparent` header is written on publish and read on consume, so one trace follows an application from the HTTP request through Kafka into other services.

## Concurrency control

| Race | Protection |
|---|---|
| Two applications from one applicant arrive together and both pass the exposure check | **Mutual exclusion per applicant.** The decision runs in a transaction that first takes `pg_advisory_xact_lock(hashtextextended(applicant_id, 0))`. That lock holds across every replica and is released on commit. Exposure (other lenders' figure plus this lender's open offers) is read under the lock. |
| The same request retried, or sent twice at once | Unique `Idempotency-Key`; the key is checked again after the lock is taken. |
| A settled-loan event redelivered | Closing an already closed application is a no-op. |

On SQLite (tests and single-instance local runs) `ApplicantLock` falls back to an in-process lock per applicant with the same behaviour for one process.

## Observability

| Signal | How |
|---|---|
| Traces | OpenTelemetry, exported over OTLP to the collector and on to Jaeger. ASP.NET Core, HttpClient, EF Core and Kafka produce/consume spans; the W3C trace context is written to Kafka message headers and read back by consumers, so one trace follows a message across services. |
| Metrics | System.Diagnostics.Metrics meters exported over OTLP: ASP.NET Core, runtime and the business counters listed above, available in Prometheus through the collector. |
| Logs | Structured JSON console logs with trace and span ids (scopes included). |
| Health | `/health/live` and `/health/ready` (database and Kafka checks), used by the Kubernetes probes. |
| Application Insights | Set `APPLICATIONINSIGHTS_CONNECTION_STRING` and traces, metrics and logs are also exported to Azure Monitor. |
| Dashboards and alerts | Grafana dashboard and Prometheus SLO burn-rate alerts (see SLOs, alerting and on-call). |

## Azure

The service runs on Kafka by default and on **Azure Service Bus** when configured: the same handlers, outbox and idempotency rules, a different broker. `deploy/azure` holds the **Terraform** for a full Azure environment.

| Piece | Azure resource | Notes |
|---|---|---|
| Messaging | Azure Service Bus (Standard) topics and subscriptions | Duplicate detection on every topic (MessageId = event id, so an outbox re-publish is dropped); subscriptions dead-letter after 5 deliveries |
| Compute | AKS with workload identity, zone-spread autoscaling node pool | The pod signs in to Service Bus with a managed identity; local auth is disabled, so there are no connection strings to leak |
| Database | Azure Database for PostgreSQL Flexible Server 16 | Private access only, 14-day backups |
| Telemetry | Application Insights (workspace-based) on Log Analytics | Traces, metrics and logs exported through the Azure Monitor OpenTelemetry exporter |

How the transport switch works (`src/LoanOrigination.Api/Infrastructure/ServiceBus.cs`):
- `ServiceBus:FullyQualifiedNamespace` (Azure, managed identity through `DefaultAzureCredential`) or `ServiceBus:ConnectionString` (local emulator) turns Service Bus on; with neither set, Kafka stays in charge.
- Publishing: `ServiceBusEventProducer` sets MessageId to the event id and the partition key to the aggregate id, so one aggregate's messages stay in order.
- Consuming: peek-lock with explicit settlement. A handled message is completed; an unreadable or invalid one is dead-lettered at once with the reason; a transient failure (database down, timeout) is abandoned, so Service Bus redelivers it and dead-letters it after `MaxDeliveryCount`.
- Tests cover each settlement outcome and the switch itself (`ServiceBusTransportTests`).

Deploy:

```bash
cd deploy/azure
terraform init
terraform apply -var subscription_id=<id> -var postgres_password=<secret>
# then: annotate deploy/azure/service-account.yaml with the workload_identity_client_id output and set
# ServiceBus__FullyQualifiedNamespace and APPLICATIONINSIGHTS_CONNECTION_STRING on the deployment
```

## SLOs, alerting and on-call

| SLO | Target | Alert |
|---|---|---|
| Availability | 99.9% of requests succeed (non-5xx) over 30 days | `ErrorBudgetFastBurn` pages when the error budget burns 14.4x too fast over 1 hour and 5 minutes; `ErrorBudgetSlowBurn` opens a ticket at 6x over 6 hours and 30 minutes |
| Latency | 95% of requests within 500 ms | `LatencyP95High` after 10 minutes above |

- Rules: `deploy/observability/alerts.yml` (multi-window burn-rate alerts, as in the Google SRE workbook), loaded by Prometheus in Docker Compose.
- Dashboard: **Grafana** at http://localhost:3000 after `docker compose up`, provisioned from `deploy/observability/grafana` (request rate, 5xx ratio against the budget, p95 latency by route, business events).
- Runbook: [`docs/runbook.md`](docs/runbook.md) gives the first steps for each alert, how to find a failing request's trace, how to roll back and how to replay dead-lettered messages safely.

## Production readiness

- **Graceful shutdown:** in-flight requests and messages finish before the process stops; consumers commit and leave the group cleanly.
- **Containers:** multi-stage Dockerfile, non-root user, read-only root filesystem, all Linux capabilities dropped.
- **Kubernetes:** Deployment with liveness and readiness probes, resource requests and limits, a PodDisruptionBudget, and a HorizontalPodAutoscaler (`deploy/k8s`).
- **Configuration:** everything environment-specific comes from environment variables or a Secret; nothing sensitive is committed.
- **Database migrations:** EF Core model with explicit precision, unique indexes and concurrency tokens.
- **Infrastructure as code:** Terraform for Azure in `deploy/azure`, checked with `terraform fmt` and `terraform validate` in CI.
- **CI:** build and test on every push and pull request, Docker image build, CodeQL code scanning, and Dependabot for dependency, Action and base-image updates.
- **Repository hygiene:** `SECURITY.md`, `CHANGELOG.md`, `Makefile`, `.editorconfig`, `.dockerignore`, MIT licence.

## Run it

```bash
make up        # or: docker compose up --build
```

| Service | Address |
|---|---|
| This service | http://localhost:8080 (OpenAPI at `/openapi/v1.json`) |
| Kafka (from the host) | localhost:9094 |
| Kafka UI | http://localhost:8090 |
| Jaeger (traces) | http://localhost:16686 |
| Prometheus (metrics) | http://localhost:9090 |

Compose also starts PostgreSQL where the service needs it, creates the Kafka topics with 6 partitions each, and runs an OpenTelemetry collector.

```bash
dotnet test
```

## Tests

- **Decision engine:** approval and pricing, all reasons recorded on a decline, counter-offers that really fit the 40% limit, over-indebted declines, thin-file and borderline referrals, exposure and product limits, and the instalment formula against its inverse.
- **API and outbox:** decision plus outbox row in one write, idempotent retries, the required header, and the dispatcher's failure, back-off and success path (topic and key checked), using `FakeTimeProvider` and a fake producer.
- **Concurrency:** eight parallel 2,000,000 applications from one applicant against a 5,000,000 exposure limit: exactly two approved.
- **Kafka consumer:** a settled-loan event frees exposure (redelivery is harmless); a malformed message goes straight to the dead-letter topic with the error header.
- **Health:** liveness and readiness endpoints.

## Project layout

```
src/LoanOrigination.Domain    policy, rules, decision engine, amortisation (no dependencies)
src/LoanOrigination.Api       endpoints, EF Core, applicant lock, outbox dispatcher, Kafka producer and consumer, metrics
tests/LoanOrigination.Tests   xUnit tests
deploy/k8s                    Deployment, Service, HorizontalPodAutoscaler, PodDisruptionBudget
deploy/observability          OpenTelemetry Collector and Prometheus config
.github/workflows             build, test with coverage, Docker build, CodeQL
```

## Licence

MIT
