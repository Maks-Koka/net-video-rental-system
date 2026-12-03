# Лаб. 07 — Resilience, власні метрики та health checks

Платформа з Лаб. 05–06 отримала:
- політики стійкості (Polly v8 через `Microsoft.Extensions.Http.Resilience`) — окремі для кожного клієнта Aggregator;
- бізнес-метрики в кожному сервісі, видимі в Aspire Dashboard;
- розгорнуті health checks: SQL Server, MongoDB, Redis і gRPC-залежності, з розділенням на liveness, readiness і startup.

## 1. Що де лежить

| Що | Де |
|---|---|
| Standard Resilience Handler для всіх `HttpClient` (зокрема gRPC-клієнтів) | `Lab05-Aspire-Platform/src/VideoRental.Platform.ServiceDefaults/Extensions.cs` (`ConfigureHttpClientDefaults`) |
| Власні політики клієнтів Aggregator і таблиця обґрунтування | `Platform.Aggregator/Resilience/ResiliencePolicies.cs` |
| Health-ендпоінти `/health/live`, `/health/ready`, `/health/startup`, `/health`, `/alive` з JSON-деталями | `ServiceDefaults/HealthChecks/HealthEndpoints.cs` |
| gRPC Health Checking Protocol у кожному сервісі | `ServiceDefaults/Grpc/GrpcServiceDefaults.cs` (`AddGrpcHealthChecks`) + `app.MapGrpcHealthChecksService()` |
| Health checks сервісів (БД + Redis) | `…Rentals.Api/HealthChecks/`, `…Catalog.Api/HealthChecks/`, `…Reviews.WebApi/HealthChecks/` |
| Health checks gRPC-залежностей Aggregator | `Platform.Aggregator/HealthChecks/GrpcDependencyHealthCheck.cs` |
| Спільний набір бізнес-метрик REST-операцій (MVC-фільтр) | `ServiceDefaults/Metrics/BusinessMetrics.cs` |
| Gauge прострочених оренд | `…Rentals.Api/Metrics/OverdueRentalsGauge.cs` |
| Метрики Aggregator | `Platform.Aggregator/Metrics/AggregatorMetrics.cs` |
| Реєстрація Meter-ів в OpenTelemetry | `ServiceDefaults/PlatformMeters.cs`, `Extensions.cs` |
| `WithHttpHealthCheck("/health/ready")` для ресурсів | `Platform.AppHost/Program.cs` |

## 2. Resilience

### 2.1. Типова політика (усі клієнти платформи)

`ConfigureHttpClientDefaults` → `AddStandardResilienceHandler`. Це п'ять стратегій, від зовнішньої до внутрішньої:

1. rate limiter;
2. загальний таймаут;
3. retry;
4. circuit breaker;
5. таймаут однієї спроби.

Значення змінено так:

| Параметр | Значення | Чому |
|---|---|---|
| Таймаут спроби / загальний | 3 с / 10 с | Типове значення 30 с завелике. Запит до зупиненого сервісу тримав би Gateway, і той віддав би 504 замість часткової відповіді. |
| Retry | 2 повтори від 200 мс, експоненційно, з jitter | Jitter не дає всім клієнтам одночасно повторити запит (thundering herd). |
| `DisableForUnsafeHttpMethods()` | POST/PUT/DELETE не повторюються | Повтор POST міг би, наприклад, створити оренду двічі. |
| `SamplingDuration` | 10 с | Вимога валідації: вікно ≥ 2 × таймаут спроби. |

### 2.2. Власні політики клієнтів Aggregator

Для кожного клієнта спершу викликається `RemoveAllResilienceHandlers()`, щоб обробники не нашаровувались, потім `AddStandardResilienceHandler().Configure(...)`.

| Клієнт | Роль у відповіді | Retry | Таймаут спроби / загальний | Circuit breaker (частка збоїв, мін. запитів, вікно, розмикання) |
|---|---|---|---|---|
| catalog-api | **критичний**: без фільмів картка не має сенсу | 5, від 100 мс | 3 с / 20 с | 30 %, 10, 30 с, 15 с — чутливий, щоб сервіс швидко міг відновитися |
| rentals-api | **критичний**: корінь агрегації оренди | 3, від 100 мс | 3 с / 15 с | 50 %, 10, 30 с, 15 с |
| reviews-api | **некритичний**: без відгуків відповідь просто часткова | 1, 100 мс | 2 с / 5 с | 70 %, 10, 20 с, 10 с — толерантний, швидко здається |

Пояснення до значень:
- **`MinimumThroughput = 10` замість 100.** На навчальному стенді мало трафіку: з порогом 100 запобіжник не спрацював би ніколи.
- **Події політик логуються:** `OnRetry` (Warning), `OnOpened` (Error), `OnHalfOpened` (Warning), `OnClosed` (Information). У Dashboard їх видно у вкладці Structured logs, категорія `VideoRental.Platform.Aggregator.Resilience.<service>`.
- **Метрики Polly** (`resilience.polly.strategy.events` та інші) збирає Meter `Polly`, підключений через `AddMeter`.

### 2.3. Повтори для gRPC

Помилки gRPC (`Unavailable` та інші) приходять як статус у трейлерах HTTP-відповіді з кодом 200. Тому HTTP-обробник Polly їх не бачить. До того ж gRPC-виклик — це POST, і HTTP-повтори для нього вимкнено.

Для gRPC-клієнтів повтори задано у `ServiceConfig` каналу:
- `RetryPolicy` спрацьовує на `Unavailable` і `ResourceExhausted`;
- `MaxAttempts = min(повтори + 1, 5)` — gRPC не дозволяє більше 5 спроб;
- затримка експоненційна.

HTTP-рівень лишає таймаути й circuit breaker. Так повтори не перемножуються на двох рівнях.

### 2.4. Часткові відмови

`AggregationService.TrackAsync` перехоплює:
- мережеві винятки;
- `ExecutionRejectedException` (розімкнений запобіжник, таймаут Polly);
- `RpcException` зі статусами `Unavailable`, `DeadlineExceeded`, `ResourceExhausted`, `Internal`, `Unknown`, `Cancelled`.

Gateway при цьому повертає **200** з масивом `warnings`, а не 500.

## 3. Власні метрики

Усі Meter-и зареєстровано в OpenTelemetry (`PlatformMeters.Business`). Екземпляри створюються як Singleton через `IMeterFactory`. Теги мають низьку кардинальність: ідентифікатори сутностей тегами не є.

| Meter | Інструмент | Тип | Теги |
|---|---|---|---|
| `Rentals.Api`, `Catalog.Api`, `Reviews.Api` | `<svc>.operation.duration` (мс) | Histogram | `operation` (Controller.Action), `status` (success \| failure) |
| | `<svc>.operations` | Counter | `operation`, `status_code` |
| | `<svc>.entities.created` | Counter | `entity`: успішні POST із відповіддю 201 |
| | `<svc>.in_flight` | ObservableGauge | — |
| `Rentals.Api` | `rentals.overdue` | ObservableGauge | значення бере зі знімка, який фоновий сервіс оновлює раз на 30 с (callback не звертається до БД) |
| `Aggregator.Api` | `aggregator.requests` | Counter | `aggregation`, `result` (full \| partial \| not_found \| failed), `source` (live \| cache) |
| | `aggregator.partial_responses` | Counter | `service`: який сервіс «випав» із відповіді |
| | `aggregator.operation.duration` (мс) | Histogram | `aggregation`, `status` |
| | `aggregator.in_flight` | ObservableGauge | — |
| `*.Cache` (Лаб. 06) | `cache.hits`, `cache.misses`, `cache.hit_ratio`… | Counter / Gauge | `cache.level` |

Інші правила:
- Тривалість записується **і для невдалих виконань** (виняток або код ≥ 400).
- Межі кошиків гістограм `*.operation.duration` задано через `AddView`: 1, 5, 10, 25, 50, 100, 250, 500, 1000, 2500 і 5000 мс.

## 4. Health checks

| Ендпоінт | Які перевірки | Призначення |
|---|---|---|
| `/health/live`, `/alive` | лише `self` | Процес живий. Зовнішні залежності сюди не входять, інакше недоступна БД перезапускала б контейнер. |
| `/health/ready` | тег `ready`: БД, Redis, gRPC-залежності | Чи можна слати трафік. Саме цей ендпоінт опитує AppHost через `WithHttpHealthCheck`. |
| `/health/startup` | теги `startup` і `live` | Сервіс стартував, сховище досяжне. |
| `/health` | усі перевірки | Повний звіт для діагностики. |

| Сервіс | Перевірка | Статус при збої | Таймаут |
|---|---|---|---|
| rentals-api / catalog-api | `rentals-db` / `catalog-db` (SQL Server) | Unhealthy | 5 с |
| reviews-api | `reviews-db` (MongoDB ping) | Unhealthy | 5 с |
| усі сервіси й Aggregator | `redis-cache` | **Degraded**: кеш необов'язковий, сервіс працює напряму з БД | 3 с |
| Aggregator | `catalog-api`, `rentals-api` (grpc.health.v1, дедлайн 2 с) | Unhealthy (критичні) | 3 с |
| Aggregator | `reviews-api` | **Degraded** (некритичний) | 3 с |

Інші правила:
- **Формат відповіді:** JSON зі статусом, тривалістю, описом і помилкою кожної перевірки.
- **Коди відповіді:** Degraded → 200, Unhealthy → 503.
- **Вбудований health check Aspire для Redis** (він давав би Unhealthy) вимкнено через `DisableHealthChecks`. Замість нього працює власний `redis-cache`.
- **Таймаути клієнта Redis** скорочено (Connect 2 с, Sync/Async 1 с, `AbortOnConnectFail = false`). У Лаб. 06 перший запит після зупинки Redis тривав ~11,8 с.
- **Health-клієнти gRPC** не мають resilience-обробника: перевірка стану не повинна ховати збій за повторами.

## 5. Перевірка

Тести: Rentals 42, Catalog 82, Reviews 72, Platform 38 — **усі 234 проходять**.

Перевірка наживо (`dotnet run --project Lab05-Aspire-Platform/src/VideoRental.Platform.AppHost`) — результати нижче.

| Сценарій | Результат |
|---|---|
| Усе запущено | `/health/ready` в усіх сервісах і Aggregator: **200 Healthy**. Пройдено перевірки `rentals-db`, `catalog-db`, `redis-cache`, а також gRPC `catalog-api`, `rentals-api`, `reviews-api`. |
| reviews-api зупинено | `GET /api/aggregator/rentals/1/full` → **200 за 2,3 с**: часткова відповідь із `warnings`. `/health/ready` Aggregator → **200 Degraded**. |
| Redis зупинено | `/health/ready` Каталогу → **200 Degraded** (`catalog-db: Healthy`, `redis-cache: Degraded`). Картка фільму в Aggregator → **200 за 2,1 с** (у Лаб. 06 було ~11,8 с). |

Під час перевірки знайдено й виправлено помилку. Коли reviews-api зупинено, gRPC-клієнт загортав виняток resilience-конвеєра в `RpcException(Internal)`. Цей статус не перехоплювався, тому Gateway віддавав 500. Тепер такі статуси обробляються як недоступність сервісу.

Примітка: кожен сервіс слухає два порти. HTTP/1.1-ендпоінт обслуговує REST і health. Ендпоінт `grpc` приймає лише HTTP/2, тому запит HTTP/1.1 на нього отримує 400.

## 6. Знімки екрана для здачі (Aspire Dashboard)

1. **Resources:** усі ресурси в стані Healthy (стовпець *State* / *Health*).
2. **Metrics → aggregator** і Meter `Aggregator.Api`: графіки `aggregator.requests` і `aggregator.operation.duration`.
3. **Metrics → rentals-api** і Meter `Rentals.Api`: `rentals.overdue` та `rentals.operation.duration`.
4. **Відгуки зупинено** (кнопка Stop у reviews-api):
   - запит `GET http://localhost:5001/api/aggregator/rentals/1/full` повертає 200 і `warnings`;
   - у Structured logs aggregator видно `Retry … reviews-api` та `Circuit to reviews-api OPENED`;
   - ресурс aggregator стає Degraded.
5. **Redis зупинено:** `/health/ready` сервісу показує `redis-cache: Degraded`, відповідь 200.
