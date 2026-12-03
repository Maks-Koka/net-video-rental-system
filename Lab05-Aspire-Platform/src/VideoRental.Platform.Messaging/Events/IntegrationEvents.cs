namespace VideoRental.Platform.Messaging.Events;

/* =============================================================================
   Інтеграційні події (Лаб. 08, Частина 2.1).

   • record-и: незмінні, порівнюються за значенням;
   • назви в минулому часі — це ФАКТИ, що вже сталися в Каталозі;
   • EventId (Guid) — ключ ідемпотентності споживачів (таблиця/колекція
     ProcessedEvents); CorrelationId — наскрізне бізнес-трасування (Лаб. 05);
   • OccurredAt — час зміни в джерелі: споживач не перезаписує новіші дані
     подією, що прийшла пізніше (out-of-order);
   • САМОДОСТАТНІСТЬ: кожна подія несе повний знімок полів, які копіюють
     споживачі (назва, режисер, штрихкод, ціна), тож Оренди й Відгуки не
     звертаються до Каталогу по додаткові дані.

   Предметна область — відеопрокат, тому «товар» з умови тут — фільм:
     ProductPriceChanged -> MovieDailyRateChangedEvent (ціна доби оренди),
     ProductRenamed      -> MovieRenamedEvent.

   Версіонування схеми: SchemaVersion у заголовку x-schema-version. Нові поля
   лише ДОДАЮТЬСЯ (nullable / зі значенням за замовчуванням), наявні не
   перейменовуються і не видаляються — старі споживачі їх просто ігнорують.
   ============================================================================= */

public abstract record IntegrationEvent
{
    public Guid EventId { get; init; } = Guid.NewGuid();
    public DateTime OccurredAt { get; init; } = DateTime.UtcNow;
    public string? CorrelationId { get; init; }

    /// <summary>Версія схеми події — для зворотної сумісності.</summary>
    public int SchemaVersion { get; init; } = 1;
}

/// <summary>Знімок фільму, який тримають у себе споживачі.</summary>
public interface IMovieSnapshot
{
    long MovieId { get; }
    string Title { get; }
    string Director { get; }
    string Barcode { get; }
    decimal DailyRate { get; }
}

/// <summary>Новий фільм у Каталозі — споживачі створюють локальну копію.</summary>
public sealed record MovieCreatedEvent(
    long MovieId, string Title, string Director, string Barcode, decimal DailyRate)
    : IntegrationEvent, IMovieSnapshot;

/// <summary>Змінилася ціна доби оренди (аналог ProductPriceChangedIntegrationEvent з eShop).</summary>
public sealed record MovieDailyRateChangedEvent(
    long MovieId, string Title, string Director, string Barcode,
    decimal OldDailyRate, decimal NewDailyRate)
    : IntegrationEvent, IMovieSnapshot
{
    decimal IMovieSnapshot.DailyRate => NewDailyRate;
}

/// <summary>Фільм перейменовано.</summary>
public sealed record MovieRenamedEvent(
    long MovieId, string OldTitle, string NewTitle, string Director, string Barcode, decimal DailyRate)
    : IntegrationEvent, IMovieSnapshot
{
    string IMovieSnapshot.Title => NewTitle;
}

/// <summary>Фільм видалено з Каталогу (м'яке видалення).</summary>
public sealed record MovieDeletedEvent(long MovieId, string Title) : IntegrationEvent;
