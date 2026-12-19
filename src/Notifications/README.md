# Notifications Service

A standalone .NET 10 notification service backed by PostgreSQL, EF Core, SignalR, and OpenTelemetry. It accepts events from internal producers, persists a per-user inbox, and delivers notifications asynchronously through pluggable channels using a transactional outbox.

## Endpoints

| Endpoint | Auth | Purpose |
| --- | --- | --- |
| `POST /internal/notifications` | `X-Api-Key` | Producer endpoint. Validates, deduplicates, stores the notification, and queues outbox deliveries. |
| `GET /notifications` | JWT Bearer | Returns the authenticated user's paginated inbox (`page`, `pageSize`). |
| `GET /notifications/unread-count` | JWT Bearer | Returns the authenticated user's unread count. |
| `PATCH /notifications/{id:guid}/read` | JWT Bearer | Marks one notification as read for the current user. |
| `POST /notifications/read-all` | JWT Bearer | Marks all unread notifications as read for the current user. |
| `/hubs/notifications` | JWT (`access_token` query or Bearer) | SignalR hub pushing `ReceiveNotification` events to connected users. |
| `GET /health`, `GET /health/live` | Anonymous | Readiness (PostgreSQL check) and liveness probes. |

---

## Architecture

The service is intentionally a single project organized by **feature and capability slices** rather than a 4-project layered architecture:

```text
Notifications.API/
├── Features/
│   ├── NotificationEndpoints.cs   Route and hub registration
│   ├── Push/                      POST /internal/notifications, request/validator, factories
│   └── Inbox/                     Consumer read/list/unread endpoints and response DTOs
├── Delivery/
│   ├── Channels/                  IDeliveryChannel contract, DeliveryPolicy, DeliveryResult
│   │   └── SignalR/               SignalRDeliveryChannel, NotificationsHub, NameIdUserIdProvider
│   └── Worker/                    DeliveryWorker, DeliveryWorkerOptions, DeliverySignal, DeliveryProcessor
├── Data/
│   ├── Entities/                  Notification, UserNotification, NotificationDelivery, DeliveryStatus
│   ├── Configurations/            EF Core mappings, indexes, and DB check constraints
│   ├── Migrations/                EF Core PostgreSQL migrations
│   └── NotificationsDbContext.cs
└── Common/                        ApiKeyEndpointFilter, ValidationFilter, ClaimsPrincipalExtensions
```

### Data Model

- **`notifications`**: Shared payload (`Source`, `EventId`, `Type`, `Title`, `Body`, `Data`, `CreatedAt`). Unique index on `(source, event_id)` enforces producer idempotency.
- **`user_notifications`**: One row per `(NotificationId, RecipientId)` holding `ReadAt` and a denormalized `CreatedAt` so a user's inbox sorts without joining first.
- **`notification_deliveries`**: The outbox table. One row per `(NotificationId, Channel)` tracking `Status` (`Pending`, `Delivered`, `Failed`, `Expired`), `Attempts`, `NextAttemptAt`, `ExpiresAt`, `ProcessedAt`, and `LastError`. A PostgreSQL check constraint (`ck_notification_deliveries_processed_at_matches_status`) guarantees final statuses always have `processed_at` populated and `Pending` rows never do.

---

## How Deliveries Work

```text
Producer ──► POST /internal/notifications (X-Api-Key)
               │
               │ single DB transaction (SaveChangesAsync)
               ├──► notifications + user_notifications (inbox)
               └──► notification_deliveries (1 Pending row per IDeliveryChannel)
               │
               ▼
         DeliverySignal.Notify()  ──► wakes local DeliveryWorker immediately
                                      (PollInterval remains as safety net)
               │
               ▼
         DeliveryWorker (BackgroundService)
               └── opens fresh DI scope per batch
                     └── DeliveryProcessor.ProcessBatchAsync(...)
                           ├── 1. Claim due rows with UPDATE ... FOR UPDATE SKIP LOCKED
                           ├── 2. Push next_attempt_at forward by LeaseDuration (lease)
                           ├── 3. Deliver via matching IDeliveryChannel
                           └── 4. Save outcome per row (Delivered / RetryLater / Failed / Expired)
```

1. **Transactional outbox**: `PushNotificationEndpoint` writes the notification, recipient rows, and outbox rows in a single `SaveChangesAsync`. The endpoint never calls SignalR or any external channel directly, so a downstream outage cannot fail a `POST /internal/notifications` call.
2. **Immediate wake-up + polling fallback**: After `SaveChangesAsync` succeeds, the endpoint calls `DeliverySignal.Notify()`. `DeliveryWorker` wakes immediately instead of waiting for `PollInterval` (default 2s). If a batch is full (`claimed >= BatchSize`), the worker loops straight into the next batch. If a batch fails with an exception (e.g., DB outage), the worker sleeps `ErrorDelay` via `Task.Delay` so incoming requests cannot shorten error backoff.
3. **Leasing with `FOR UPDATE SKIP LOCKED`**: `DeliveryProcessor.ClaimAsync` runs a single `UPDATE ... WHERE id IN (SELECT ... FOR UPDATE SKIP LOCKED) RETURNING id` statement that pushes `next_attempt_at` forward by `LeaseDuration` (default 2 minutes). Row locks are held only for that statement; the lease prevents other worker instances from picking up the same row while it is in flight. If a worker crashes mid-delivery, the row automatically becomes due again when the lease expires (at-least-once delivery).
4. **Channel filtering**: `ClaimAsync` filters by `channel = ANY(@registeredChannels)`, so an instance only claims rows for channels it actually registers.
5. **Outcomes and retries**:
   - Expired (`ExpiresAt <= now`): marked `Expired` without calling the channel.
   - `DeliveryResult.Delivered`: marked `Delivered`.
   - `DeliveryResult.GiveUp(error)`: marked `Failed` immediately without retrying.
   - `DeliveryResult.RetryLater(error, retryAfter)` (or an unhandled channel exception): increments `Attempts`, records `LastError`, and either marks `Failed` when `Attempts >= channel.Policy.MaxAttempts` or schedules `NextAttemptAt` using `retryAfter` or exponential backoff (5s, 10s, 20s, ... capped at 10m).
6. **Per-row failure isolation**: `DeliveryProcessor` calls `SaveChangesAsync` after each delivery row. If saving one row fails (e.g., the notification was deleted mid-delivery), only that entity is detached (`EntityState.Detached`) so the rest of the batch still saves.

---

## Architectural Decisions and Why

| Decision | Why | Trade-off / Future Note |
| --- | --- | --- |
| **Single project with vertical slices** | ~30 focused files with Postgres-specific SQL (`SKIP LOCKED`). A 4-layer Clean Architecture split would add repository/mapper boilerplate without real decoupling. | If web and worker ever need independent scaling, split by host (`Notifications.API` + `Notifications.Worker` sharing `Notifications.Core`), not by technical layer. |
| **PostgreSQL outbox instead of RabbitMQ / Hangfire** | Zero extra infrastructure to run or maintain; exact fit for per-channel TTL, `RetryAfter`, and single-transaction writes alongside the inbox. | If the system grows into multi-service pub/sub or needs a dead-letter replay UI, consider a broker or library like MassTransit/Wolverine. |
| **`DeliverySignal` backed by `SemaphoreSlim(0, 1)`** | Coalesces bursts into 1 pending wake-up so signals during a running batch are never lost (unlike C# `event`), and `WaitAsync(timeout, ct)` returns `false` on idle timeout without throwing `OperationCanceledException` every 2s (unlike `Channel` + `CancelAfter`). | Local to one process. Other instances still pick up work via `PollInterval`. |
| **Idempotency via `(Source, EventId)`** | Producers can safely retry pushes after network timeouts. Pre-check handles normal duplicates; catching Postgres unique violation (`23505`) handles concurrent races. | Duplicate events return `200 OK` and do not queue deliveries or notify the worker. |
| **One outbox row per `(NotificationId, Channel)`** | Keeps fan-out tiny and matches SignalR's `Clients.Users(recipientIds)`. | Adding per-recipient channels (Email, Push) or per-user channel opt-outs later will require splitting delivery rows per recipient or handling partial failures inside the channel. |
| **SignalR returns `Delivered` immediately** | SignalR push is best-effort for currently online users; offline users read from `GET /notifications`. | Horizontal scaling across multiple `Notifications.API` replicas requires a SignalR backplane (e.g., Redis) so a worker on instance A can reach sockets on instance B. |
| **`X-Api-Key` with `FixedTimeEquals`** | Keeps `/internal/notifications` separate from user JWTs while preventing timing attacks and short-circuiting unauthenticated calls before request validation. | Must be paired with HTTPS/private networking in production. |

---

## Configuration

Required settings (validated on startup via `.ValidateOnStart()` where applicable):

- `ConnectionStrings:NotificationsConnection` — PostgreSQL connection string
- `Jwt:Key`, `Jwt:Issuer`, `Jwt:Audience` — JWT validation for consumer endpoints and SignalR
- `InternalAuth:ApiKey` — shared secret checked by `X-Api-Key` on `POST /internal/notifications`
- `Cors:AllowedOrigins` — allowed frontend origins (defaults to `localhost:4200`)
- `DeliveryWorker` (optional; defaults shown):
  - `BatchSize`: `50`
  - `PollInterval`: `00:00:02`
  - `LeaseDuration`: `00:02:00`
  - `ErrorDelay`: `00:00:10`

## Running and Testing

- **Local stack**: `docker compose up` starts PostgreSQL (`notifications-db`), `notifications-api` (`http://localhost:5014`), and the Aspire OpenTelemetry dashboard (`http://localhost:18888`).
- **Manual testing**: Use `src/Notifications/Notifications.API/Notifications.API.http` or open `tools/notifications-tester.html` to connect over SignalR and push test events.
- **Automated tests**: `test/integration/Notifications.API.Test` contains unit tests (no Docker) and real PostgreSQL Testcontainers integration tests covering endpoints, `DeliveryProcessor` concurrency/leasing, and end-to-end `DeliveryWorker` execution.
