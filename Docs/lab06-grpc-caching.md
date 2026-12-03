# Лаб. 06 — gRPC-виклики та дворівневе кешування (Memory + Redis)

Платформа з Лаб. 05 отримала кешування L1 (`IMemoryCache`) → L2 (Redis) → БД
в усіх трьох мікросервісах, gRPC-API в кожному з них і Aggregator, який
опитує сервіси через gRPC паралельно та кешує зібрані відповіді в Redis.

## 1. Що де лежить

| Що | Де |
|---|---|
| Redis у AppHost (`AddRedis().WithDataVolume()`, `WithReference(redis).WaitFor(redis)`) | `Lab05-Aspire-Platform/src/VideoRental.Platform.AppHost/Program.cs` |
| gRPC-endpoint HTTP/2 (`WithHttpEndpoint(name: "grpc", env: "GRPC_PORT")`) | там само + `ServiceDefaults/Grpc/GrpcServiceDefaults.cs` |
| Серверний interceptor логування gRPC | `ServiceDefaults/Grpc/GrpcLoggingInterceptor.cs` |
| Meter-и кешу в OpenTelemetry (`AddMeter`) | `ServiceDefaults/PlatformMeters.cs`, `Extensions.cs` |
| **Каталог**: L1/L2-кеш, ключі, політики TTL, метрики, прогрівання | `Lab03-EfCore/src/VideoRental.Catalog.Bll/Caching/` |
| Каталог: `.proto` і gRPC-сервіс | `VideoRental.Catalog.Api/Protos/catalog.proto`, `Grpc/CatalogGrpcService.cs` |
| Каталог: статистика кешу в health check | `VideoRental.Catalog.Api/HealthChecks/CacheStatisticsHealthCheck.cs` |
| **Оренди**: кеш (копія фільмів, клієнти), `.proto`, gRPC | `Lab02-AdoNet-Dapper/src/VideoRental.Rentals.Bll/Caching/`, `…Rentals.Api/Protos`, `…/Grpc` |
| **Відгуки**: кеш сторони читання CQRS + behavior інвалідації, `.proto`, gRPC | `Lab04-…/VideoRental.Reviews.Application/Caching/`, `…WebApi/Protos`, `…/Grpc` |
| **Aggregator**: gRPC-клієнти, паралельні виклики, Redis-кеш відповідей | `Platform.Aggregator/Clients/GrpcClients.cs`, `Services/AggregationService.cs`, `Caching/CachedAggregationService.cs` |
| Тести кешу | `Lab03-EfCore/tests/VideoRental.Catalog.Tests/TwoLevelCacheTests.cs` |
| Скрипт порівняння HTTP vs gRPC | `Lab05-Aspire-Platform/tests/compare-transport.py` |

## 2. Кешування

### 2.1. Дворівневий кеш (`TwoLevelCache`)

```
запит -> L1 IMemoryCache --hit--> відповідь
            | miss
            v
         L2 Redis (IDistributedCache) --hit--> записати в L1 -> відповідь
            | miss
            v
         БД -> записати в L2 -> записати в L1 -> відповідь
```

* **L1** — `AddMemoryCache` з `SizeLimit` (10 000 у Каталозі, 5 000 в інших),
  `CompactionPercentage = 0.2`, кожен запис має `Size`, `Priority`,
  `AbsoluteExpiration` і (для карток) `SlidingExpiration`. Витіснення
  (`Capacity`/`Expired`) рахується метрикою `cache.evictions`.
* **L2** — `builder.AddRedisDistributedCache("redis")` (Aspire-інтеграція:
  рядок підключення `ConnectionStrings:redis`, повторні підключення,
  health check і трасування Redis). DTO серіалізуються `System.Text.Json`,
  значення > 4 КБ стискаються GZip.
* **TTL L1 завжди коротший за TTL L2** — конструктор `CacheEntrySettings`
  відхиляє протилежне (є тест).
* **Graceful degradation**: збій Redis ловиться (`RedisException`,
  таймаут), логується Warning, запит іде в БД, а L2 вимикається на 30 с,
  щоб наступні запити не чекали таймауту.

### 2.2. Що кешується і з яким TTL

| Сервіс | Ключ | L1 | L2 | Чому |
|---|---|---|---|---|
| Каталог | `catalog:movie:{id}` | sliding 1 хв, стеля 2 хв | 10 хв | картку читають постійно, змінюється рідко |
| Каталог | `catalog:genres:all`, `catalog:directors:all` | 5 хв | 1 год | довідники, майже не змінюються |
| Каталог | `catalog:movies:list:v{ver}:{hash}` | 30 с | 2 хв | сторінки списку, масова інвалідація версією |
| Оренди | `rentals:movie:{id}` | sliding 1 хв, стеля 2 хв | 10 хв | локальна копія довідника |
| Оренди | `rentals:customer:{id}` | 30 с | 2 хв | **персональні дані — лише короткий TTL** |
| Оренди | самі оренди | — | — | статус змінюється постійно — не кешуються |
| Відгуки | `reviews:ratings:all` | 1 хв | 5 хв | найдорожчий запит ($group по колекції) |
| Відгуки | `reviews:review:{id}`, `reviews:list:v{ver}:…` | 2 хв / 30 с | 10 / 2 хв | читання відгуків |
| Aggregator | `aggregator:rental:{id}:full`, `aggregator:movie:{id}:card` | — | **30 с** | коротший за TTL сервісів; часткові відповіді не кешуються |

### 2.3. Інвалідація

Інвалідація синхронна — після успішного запису і до відповіді клієнту:

* Каталог — декоратор `CachedMovieService`: PUT/POST/DELETE, зміна залишку,
  диски, жанри → видаляється `catalog:movie:{id}` + збільшується версія
  списків + за потреби `catalog:genres:stats`;
* Оренди — синхронізація фільму, блокування/видалення клієнта, а також
  видача/повернення/скасування оренди (змінюють `DiscsAvailable`);
* Відгуки — `CacheInvalidationBehavior` (MediatR) після **кожної** команди.

Кожна інвалідація логується: `Cache invalidated {CacheKeys}, reason {Reason}`.

### 2.4. Прогрівання

`CacheWarmupService` (BackgroundService у Каталозі) після старту і далі кожні
4 хв завантажує жанри, режисерів, статистику жанрів і першу сторінку каталогу.

## 3. gRPC

* Контракти proto3 з `package`, `csharp_namespace`, коментарями, `optional`
  для «невідомого» року, `google.protobuf.Timestamp` для дат.
* У сервісах `<Protobuf … GrpcServices="Server" />`, в Aggregator ті самі
  файли з `GrpcServices="Client"`.
* gRPC-сервіси — адаптери над BLL/MediatR (той самий кеш, що й у REST),
  валідація вхідних даних, `NotFound` / `InvalidArgument` /
  `FailedPrecondition` замість `Unknown`.
* **HTTP/2.** Платформа працює без TLS (профіль `http`), а без TLS Kestrel
  не узгоджує HTTP/2 через ALPN. Тому кожен сервіс має окремий endpoint
  `grpc` лише з HTTP/2; Aggregator звертається до нього за адресою
  `http://_grpc.catalog-api` (service discovery іменованого endpoint-а).

### 3.1. Aggregator

* `AddGrpcClient<…Client>` для кожного сервісу, адреса за логічним іменем.
* Клієнти реалізують ті самі `IRentalsClient` / `ICatalogClient` /
  `IReviewsClient`, тож `AggregationService` лишився з паралельними
  викликами `Task.WhenAll`, `CancellationToken` у кожному виклику і
  частковими відповідями; тепер він також перехоплює `RpcException`
  (`Unavailable`, `DeadlineExceeded`, `ResourceExhausted`).
* `CorrelationIdHandler` з ServiceDefaults діє й для gRPC-клієнтів: вони
  створюються тією самою фабрикою HttpClient, тож `X-Correlation-Id` іде в
  метадані кожного gRPC-виклику.
* `CachedAggregationService` перевіряє Redis **до** gRPC-викликів.
  `Cache-Control: no-cache` пропускає кеш (для вимірювань).

## 4. Обсервабіліті

* Трасування: клієнтські gRPC-виклики — `AddHttpClientInstrumentation`
  (+ джерело `Grpc.Net.Client`), серверні — `AddAspNetCoreInstrumentation` з
  увімкненими атрибутами `rpc.*`; spans клієнта й сервера в одному trace.
* Логи: `GrpcLoggingInterceptor` — `GrpcMethod`, `GrpcPeer`, `GrpcStatus`,
  `ElapsedMs` окремими властивостями; операції кешу — `CacheKey`,
  `CacheLevel`, `Reason`.
* Метрики (Meter `Catalog.Cache`, `Rentals.Cache`, `Reviews.Cache`,
  `Aggregator.Cache`): `cache.hits` / `cache.misses` з тегом `cache.level`
  (L1/L2), `cache.hit_ratio`, `cache.invalidations`, `cache.evictions`,
  `cache.errors`, `cache.operation.duration`, `cache.l1.entries`, `cache.l1.size`.

## 5. Перевірки

| Перевірка | Результат |
|---|---|
| Збірка всієї платформи | ✅ без помилок і попереджень |
| Unit-тести Лаб. 02–05 | ✅ 42 + 82 (з них 6 нових тестів кешу) + 72 + 38 |
| Агрегація оренди через gRPC (`meta.transport = "Grpc"`) | ✅ усі виклики `ok`, без попереджень |
| Повторний запит агрегації | ✅ `meta.fromCache = true`, gRPC-виклики не виконувались |
| Зупинено контейнер Redis | ✅ 200 OK; перший запит повільніший (таймаут підключення), далі — без Redis на рівні БД |
| Друге читання тієї самої картки / PUT → GET | ✅ unit-тести `Second_read_is_served_from_L1_without_database`, `Update_through_decorator_invalidates_card` |

### 5.1. HTTP (Лаб. 05) vs gRPC — тривалість агрегації

`python tests/compare-transport.py <мітка> 30` — 3 оренди × 30 повторів
з `Cache-Control: no-cache`, після прогрівання; значення `meta.totalMs`,
виміряне самим Aggregator. Платформа на одному ноутбуці (localhost).

| Транспорт | Запитів | Середнє | Медіана | p90 | p99 |
|---|---|---|---|---|---|
| HTTP/1.1 + JSON (Лаб. 05) | 90 | 10.7 мс | 10 мс | 13 мс | 15 мс |
| gRPC (HTTP/2 + protobuf) | 90 | 13.7 мс | 13 мс | 16 мс | 20 мс |

**Висновок (чесно):** на локальному стенді gRPC виявився на ~3 мс
*повільнішим*. Причини:

* усі сервіси на localhost: мережевої затримки, яку економить
  мультиплексування HTTP/2, практично немає, а повідомлення в кілька сотень
  байтів — серіалізація JSON проти protobuf тут непомітна;
* дані вже лежать у кеші сервісів, тож час визначають накладні витрати
  виклику, а у gRPC їх більше: канал HTTP/2, трейлери, interceptor логування;
* batch-методи (`GetMoviesByIds`, `GetForMovies`) на сервері обробляють id
  послідовно (DbContext/scope не потокобезпечні), тоді як HTTP-клієнт
  Лаб. 05 робив N паралельних запитів.

Перевага gRPC проявляється при реальній мережі між вузлами, більших
повідомленнях і великій кількості паралельних викликів: одне HTTP/2-з'єднання
замість пулу з'єднань і в 3–10 разів менший обсяг даних. Сама кількість
мережевих викликів на одну агрегацію оренди зменшилась: замість окремого
запиту на кожен фільм і на відгуки кожного фільму — по одному
`GetMoviesByIds` і `GetForMovies`.

## 6. Що зробити для здачі (знімки екрана)

1. `dotnet run --project Lab05-Aspire-Platform/src/VideoRental.Platform.AppHost --launch-profile http`
   → Dashboard: `redis` у статусі **Running**.
2. Двічі `GET http://localhost:5001/api/movies/1` → у Traces другого запиту
   немає SQL-span.
3. `GET http://localhost:5001/api/aggregator/rentals/1/full` з
   `Cache-Control: no-cache` → у Traces видно gRPC-spans
   (`/videorental.catalog.v1.CatalogService/GetMoviesByIds` тощо).
4. Metrics → `Catalog.Cache` → `cache.hits` з фільтром `cache.level`.
5. Перевірка сумісності `.proto`: змінити номер поля лише в
   `catalog.proto` сервера (наприклад, `title = 2` → `title = 20`),
   перезапустити Каталог — Aggregator отримає порожню назву; повернути номер.
