using Grpc.Core;
using VideoRental.Catalog.Bll.Abstractions;
using VideoRental.Catalog.Bll.Dtos;
using VideoRental.Catalog.Domain.Exceptions;
using VideoRental.Catalog.Grpc;

namespace VideoRental.Catalog.Api.Grpc;

/* =============================================================================
   gRPC-сервіс Каталогу (Лаб. 06, Частина 4.2).

   Це лише АДАПТЕР над бізнес-логікою Лаб. 03 — так само, як REST-контролер:
     • вхідний запит валідується (id > 0, розмір пакета);
     • виклик іде в IMovieService, тобто через CachedMovieService ->
       кеш L1/L2 працює для gRPC без жодного додаткового коду (Частина 4.4);
     • доменні DTO перетворюються на protobuf-повідомлення;
     • доменні винятки стають RpcException з ПРАВИЛЬНИМ статусом:
         EntityNotFoundException -> NOT_FOUND
         ValidationException     -> INVALID_ARGUMENT
         DomainException         -> FAILED_PRECONDITION
       а не загальним Unknown / Internal.
   ============================================================================= */

public sealed class CatalogGrpcService(IMovieService movies, ILogger<CatalogGrpcService> logger)
    : CatalogService.CatalogServiceBase
{
    private const int MaxBatchSize = 100;

    public override async Task<MovieReply> GetMovie(GetMovieRequest request, ServerCallContext context)
    {
        if (request.Id <= 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Id must be positive"));

        try
        {
            var dto = await movies.GetByIdAsync(request.Id, context.CancellationToken);
            return ToReply(dto);
        }
        catch (EntityNotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
        catch (ValidationException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
        catch (DomainException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
    }

    public override async Task<MoviesReply> GetMoviesByIds(GetMoviesByIdsRequest request, ServerCallContext context)
    {
        var ids = request.Ids.Distinct().ToList();

        if (ids.Count == 0)
            return new MoviesReply();

        if (ids.Count > MaxBatchSize)
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                $"At most {MaxBatchSize} ids per request, got {ids.Count}"));

        if (ids.Any(id => id <= 0))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "All ids must be positive"));

        var reply = new MoviesReply();

        // Кожна картка береться з кешу (L1 -> L2 -> БД). DbContext не
        // потокобезпечний, тому промахи читаються ПОСЛІДОВНО в межах scope;
        // гарячі картки при цьому віддаються з пам'яті за мікросекунди.
        foreach (var id in ids)
        {
            try
            {
                reply.Movies.Add(ToReply(await movies.GetByIdAsync(id, context.CancellationToken)));
            }
            catch (EntityNotFoundException)
            {
                logger.LogDebug("gRPC GetMoviesByIds: movie {MovieId} not found — skipped", id);
            }
        }

        return reply;
    }

    private static MovieReply ToReply(MovieDto m)
    {
        var reply = new MovieReply
        {
            Id = m.Id,
            Title = m.Title,
            Barcode = m.Barcode,
            DailyRate = (double)m.DailyRate,
            AvailableDiscs = m.AvailableDiscs,
            DirectorId = m.DirectorId,
            DirectorName = m.DirectorName
        };

        if (m.ReleaseYear is { } year)
            reply.ReleaseYear = year;

        reply.Genres.AddRange(m.Genres);
        return reply;
    }
}
