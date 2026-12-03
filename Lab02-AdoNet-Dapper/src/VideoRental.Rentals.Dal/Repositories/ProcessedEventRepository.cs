using Dapper;
using Microsoft.Data.SqlClient;
using VideoRental.Rentals.Dal.Abstractions;
using VideoRental.Rentals.Dal.Infrastructure;

namespace VideoRental.Rentals.Dal.Repositories;

/// <summary>
/// Журнал оброблених інтеграційних подій (Лаб. 08, Частина 5.3).
/// </summary>
/// <remarks>
/// <c>TryAddAsync</c> — звичайний INSERT у поточній транзакції Unit of Work.
/// Порушення PRIMARY KEY (2627) або унікального індексу (2601) означає, що
/// подію з цим EventId уже оброблено: метод повертає <c>false</c>, а обробник
/// відкочує транзакцію й пропускає подію. Перевірка «спершу SELECT, потім
/// INSERT» тут не годиться: два паралельні споживачі пройшли б її обидва.
/// </remarks>
public sealed class ProcessedEventRepository(SqlConnection connection, Func<SqlTransaction?> currentTransaction)
    : RepositoryBase(connection, currentTransaction), IProcessedEventRepository
{
    public async Task<bool> TryAddAsync(Guid eventId, string eventType, string consumer, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO dbo.ProcessedEvents (EventId, EventType, Consumer)
            VALUES (@EventId, @EventType, @Consumer);
            """;

        await EnsureOpenAsync(ct);
        try
        {
            await Connection.ExecuteAsync(new CommandDefinition(sql,
                new { EventId = eventId, EventType = eventType, Consumer = consumer },
                Transaction, cancellationToken: ct));
            return true;
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            return false;   // уже оброблено
        }
    }
}
