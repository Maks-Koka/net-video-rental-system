# Лаб. 08 — Асинхронна подієва архітектура з RabbitMQ

Каталог (Лаб. 03) після кожної зміни фільму публікує інтеграційну подію в RabbitMQ. За нею два інші сервіси оновлюють свої копії даних, як це визначає політика дублювання з Лаб. 01:

- **Сервіс оренд** (Лаб. 02) оновлює таблицю `dbo.Movies` — свою копію довідника фільмів;
- **Сервіс відгуків** (Лаб. 04) оновлює поле `movieTitle` у всіх відгуках про фільм.

Предметна область — відеопрокат, тому «товар» з умови тут означає фільм, а «ціна товару» — ціну доби оренди (`DailyRate`). Сервіс оренд виконує роль сервісу замовлень з умови.

## 1. Що де лежить

| Що | Де |
|---|---|
| RabbitMQ в AppHost (`AddRabbitMQ("messaging").WithDataVolume().WithManagementPlugin(15672)`, `WithReference` / `WaitFor`) | `Lab05-Aspire-Platform/src/VideoRental.Platform.AppHost/Program.cs` |
| Спільна бібліотека обміну подіями | `Lab05-Aspire-Platform/src/VideoRental.Platform.Messaging/` |
| ↳ інтеграційні події (record-и з `EventId`, `CorrelationId`, `OccurredAt`, `SchemaVersion`) | `Events/IntegrationEvents.cs` |
| ↳ `IEventPublisher` / `RabbitMqEventPublisher` | `Publishing/RabbitMqEventPublisher.cs` |
| ↳ `EventConsumer` (BackgroundService, ручний ack, повтори, DLQ) | `Consuming/EventConsumer.cs` |
| ↳ топологія: exchanges, черги, bindings, DLX | `Topology.cs` |
| ↳ передача контексту трасування (W3C `traceparent`) | `TracePropagation.cs` |
| ↳ формат JSON | `JsonDefaults.cs` |
| ↳ метрики, зокрема глибина DLQ | `MessagingMetrics.cs` |
| ↳ `AddRabbitMQClient` (Aspire) і реєстрація споживачів | `MessagingExtensions.cs` |
| Каталог: публікація подій **після** збереження змін | `Lab03-EfCore/src/VideoRental.Catalog.Api/Messaging/PublishingMovieService.cs` |
| Оренди: обробник подій, таблиця `ProcessedEvents` | `Lab02-…/VideoRental.Rentals.Api/Messaging/CatalogEventHandlers.cs`, `…/Infrastructure/Sql/lab08-event-replication.sql`, `…Rentals.Dal/Repositories/ProcessedEventRepository.cs` |
| Відгуки: обробники `MovieRenamed` і `MovieDeleted`, колекція `processed_events` | `Lab04-…/VideoRental.Reviews.WebApi/Messaging/MovieRenamedHandler.cs` |
| `Platform.Messaging` в OpenTelemetry (`AddSource`, `AddMeter`) | `ServiceDefaults/Extensions.cs` |
| Тести | `Lab05-Aspire-Platform/tests/VideoRental.Platform.Tests/MessagingTests.cs` |

## 2. Брокер і підключення

- **RabbitMQ запускає AppHost.** Дані лежать у томі `video-rental-platform-rabbitmq`, тому durable-черги й persistent-повідомлення переживають перезапуск. Management UI доступний на http://localhost:15672: користувач `guest`, пароль — параметр `messaging-password` у user secrets AppHost.
- **Клієнт — `Aspire.RabbitMQ.Client.v7`**, тобто Aspire-інтеграція для RabbitMQ.Client 7.1.2 з асинхронним API на `IChannel`. Звичайний пакет `Aspire.RabbitMQ.Client` 9.x працює лише з RabbitMQ.Client 6.
- **Що дає `builder.AddRabbitMQClient("messaging")`:**
  - один `IConnection` на застосунок (singleton);
  - health check, якому додано тег `ready`, тож він потрапляє в `/health/ready` (Лаб. 07);
  - телеметрію клієнта.
- **Відновлення після рестарту брокера** вмикають `AutomaticRecoveryEnabled` і `TopologyRecoveryEnabled`.

## 3. Топологія

```
Каталог ──publish──> [catalog-events] (topic, durable)
                         │ movie.*                         │ movie.renamed, movie.deleted
                         ▼                                 ▼
               rentals.catalog-sync                 reviews.catalog-sync        (durable, x-dead-letter-exchange)
                         │ nack(requeue:false)             │
                         ▼                                 ▼
               [catalog-events.dlx] (direct; routing key = ім'я черги)
                         ▼                                 ▼
               rentals.catalog-sync.dlq             reviews.catalog-sync.dlq
```

| Routing key | Подія | Хто отримує |
|---|---|---|
| `movie.created` | `MovieCreatedEvent` | Оренди |
| `movie.daily_rate_changed` | `MovieDailyRateChangedEvent` (аналог `ProductPriceChanged`) | Оренди |
| `movie.renamed` | `MovieRenamedEvent` | Оренди, Відгуки |
| `movie.deleted` | `MovieDeletedEvent` | Оренди, Відгуки |

- **Як працює fan-out.** Одна подія `movie.renamed` потрапляє в обидві черги, і кожен сервіс обробляє її незалежно. Кілька екземплярів одного сервісу читають одну чергу як competing consumers.
- **Чому DLX типу direct, а не fanout.** З fanout відхилене повідомлення Оренд потрапило б і в DLQ Відгуків. Тут кожна черга має власну DLQ: аргумент `x-dead-letter-routing-key` дорівнює імені черги.
- **Хто оголошує топологію.** Її оголошує код під час старту (`Topology.DeclareConsumerQueueAsync`): consumer оголошує свою чергу, а publisher — exchange-і.

## 4. Події та публікація

- **Події — незмінні `record`-и.** Кожна містить `EventId` (ключ ідемпотентності), `OccurredAt` (час зміни в Каталозі), `CorrelationId` (Лаб. 05) і `SchemaVersion`.
- **Події самодостатні.** Кожна несе повний знімок полів, які копіюють споживачі: назву, режисера, штрихкод і ціну. Звертатися до Каталогу по додаткові дані не потрібно.
- **Порядок у `PublishingMovieService`:**
  1. внутрішній сервіс виконує `SaveChangesAsync`;
  2. лише після цього публікується подія.

  Якщо збереження впало, подія не публікується.
- **Властивості повідомлення:**
  - `Persistent`, `ContentType = application/json`;
  - `MessageId = EventId`, `Type` = назва події;
  - заголовки `x-correlation-id`, `x-schema-version`, `x-occurred-at` і `traceparent`.
- **Тіло — JSON** (System.Text.Json, camelCase, enum-и рядками).
- **Publisher confirms увімкнено.** `BasicPublishAsync` завершується лише тоді, коли брокер прийняв повідомлення.
- **Обмеження без outbox.** Якщо брокер недоступний, зміна в БД уже збережена, і запит не падає. Publisher записує в лог подію з повним JSON (рівень Error), щоб її можна було відтворити вручну. Повну гарантію доставки дав би Transactional Outbox, але в цій роботі він необов'язковий.

## 5. Споживачі

`EventConsumer` — це `BackgroundService`:
- на старті створює канал, оголошує топологію, задає `BasicQos(prefetch 10)` і викликає `BasicConsumeAsync(autoAck: false)`;
- обробник вибирає за `BasicProperties.Type`;
- кожне повідомлення обробляє у власному DI-scope.

| Результат обробки | Дія |
|---|---|
| успіх або дублікат | `BasicAckAsync` |
| некоректний JSON, невідомий тип, невалідні бізнес-дані (`PermanentEventException`) | `BasicNackAsync(requeue: false)` → DLX → DLQ, **без повторів** |
| тимчасовий збій (БД недоступна, таймаут) | копія з `x-retry-count + 1` публікується в **ту саму чергу** (default exchange), оригінал отримує ack; затримки 1 с, 2 с, 4 с |
| вичерпано 3 повтори | `BasicNackAsync(requeue: false)` → DLQ; RabbitMQ додає заголовок `x-death` |

- **Чому не `BasicNack(requeue: true)`.** Повернене так повідомлення приходить без змін, лічильник у заголовку не збільшити, і повтори стали б нескінченними.
- **Чому повтор іде через default exchange.** Публікація копії назад у `catalog-events` продублювала б подію іншим сервісам.

### Ідемпотентність і out-of-order

| Сервіс | Як це зроблено |
|---|---|
| Оренди (SQL Server) | Одна транзакція: `INSERT` у `dbo.ProcessedEvents`, потім `MERGE` у `dbo.Movies`. Якщо `INSERT` порушує PRIMARY KEY (помилка 2627), подія — дублікат: rollback і лог `Duplicate event … skipped`. `MERGE` має умову `CatalogChangedAt <= OccurredAt`, тож запізніла подія не перезаписує новіші дані. `DiscsAvailable` (власні дані Оренд) не змінюється. Ціни в оформлених орендах (`RentalItems.DailyCharge`) не змінюються, бо це знімок на момент оренди. Після commit кеш копії фільму (Лаб. 06) інвалідовано. |
| Відгуки (MongoDB) | Порядок такий: перевірка `processed_events` (`_id = EventId`) → `UpdateMany` з умовою `movieTitleChangedAt < OccurredAt` → вставка `EventId`. Окремий MongoDB без replica set не має транзакцій, тому ідемпотентним зроблено саме оновлення: повторне застосування тієї самої події нічого не змінює. Команда йде через MediatR, тож кеш читання інвалідується автоматично. |

## 6. Трасування

Span-и одного trace:

```
PUT /api/movies/{id} (catalog-api)
  └─ catalog-events publish            (Producer, Platform.Messaging)
       ├─ rentals.catalog-sync process (Consumer, rentals-api)
       │    └─ SQL: INSERT ProcessedEvents, MERGE Movies
       └─ reviews.catalog-sync process (Consumer, reviews-api)
            └─ MongoDB: find processed_events, update reviews, insert
```

- **Publisher** записує контекст `Activity` у заголовок `traceparent` через пропагатор OpenTelemetry.
- **Consumer** читає його з заголовків (значення приходять як `byte[]`) і робить батьківським для свого span-а.
- **Теги span-ів:** `messaging.system`, `messaging.destination.name`, `messaging.message.id`, `messaging.message.type`, `correlation.id`.
- **Логи** споживача пишуться в scope з `EventId`, `EventType`, `CorrelationId` і `Queue`, тому в Dashboard їх можна відфільтрувати.

## 7. Метрики та логування

Meter `Platform.Messaging`:
- `messaging.events.published` (тег `result`);
- `messaging.events.consumed` (тег `result`: processed | duplicate | retried | dead_lettered);
- `messaging.process.duration`;
- `messaging.dlq.depth` — gauge глибини кожної DLQ, оновлюється раз на 15 с. Якщо DLQ непорожня, раз на 15 с у лог пишеться Warning.

Усі винятки логуються зі stack trace і бізнес-контекстом: тип події, `EventId`, `MovieId`, черга, номер спроби.

## 8. Перевірка

Тести: Rentals 42, Catalog 82, Reviews 72, Platform 44 (з них 6 нових `MessagingTests`) — **усі проходять**.

Перевірка наживо (AppHost, RabbitMQ 4.4 і Management API):

| Сценарій | Результат |
|---|---|
| Топологія | Є exchange `catalog-events` (topic) і `catalog-events.dlx` (direct). Черги `rentals.catalog-sync` і `reviews.catalog-sync` durable, мають `x-dead-letter-exchange` і по одному consumer-у. Bindings: `movie.*` → rentals; `movie.renamed`, `movie.deleted` → reviews. Обидві DLQ на місці. |
| `PUT /api/movies/2` (назва + ціна 4.0 → 4.5) | За **0,68 с** копія в Орендах має нову назву й ціну 4.5, а `movieTitle` у відгуках оновлено. `RentalItems.DailyRate` в оформленій оренді лишився **4.00**. |
| Та сама подія двічі (однаковий `EventId`) | Дані змінено один раз. У `dbo.ProcessedEvents` для цього `EventId` один рядок, друга доставка пропущена. |
| Некоректний JSON через Management API | Повідомлення потрапило в `rentals.catalog-sync.dlq` і `reviews.catalog-sync.dlq` (по 1). `x-death`: `reason = rejected`. |


## 9. Знімки екрана для здачі

1. **Management UI** (http://localhost:15672):
   - вкладка *Exchanges*: `catalog-events` і `catalog-events.dlx`;
   - вкладка *Queues*: `rentals.catalog-sync`, `reviews.catalog-sync` і обидві `.dlq`;
   - bindings exchange-а `catalog-events`.
2. **Зміна ціни та назви.** Виконайте `PUT http://<catalog-api>/api/movies/2` з тілом `{"title": "…", "dailyRate": …}`. Потім `GET` копії в rentals-api (`/api/movies/2`) і відгуків (`/api/reviews?movieId=2`).
3. **Aspire Dashboard → Traces.** Trace запиту `PUT /api/movies/{id}`: publish → process в rentals-api і reviews-api → SQL / MongoDB.
4. **Дублікат.** У Management UI → `catalog-events` → *Publish message* двічі надішліть ту саму подію з тим самим `message_id` / `eventId`. У Structured logs з'явиться `Duplicate event … skipped`.
5. **DLQ.** Через *Publish message* надішліть некоректний JSON (`type = MovieRenamedEvent`). Повідомлення з'явиться в `reviews.catalog-sync.dlq` і `rentals.catalog-sync.dlq`, у заголовку `x-death` буде `reason = rejected`.
6. **Обробка після перезапуску.**
   - зупиніть `rentals-api` у Dashboard (Stop);
   - змініть кілька цін — повідомлення накопичуються в `rentals.catalog-sync` (стовпець *Ready*);
   - запустіть `rentals-api` (Start) — черга спорожніє, копії оновляться.
7. **Повтори.** Зупиніть контейнер SQL Server на час обробки. У логах rentals-api з'являться `Transient failure … retry 1/3`, `2/3`, `3/3`, потім повідомлення піде в DLQ.
