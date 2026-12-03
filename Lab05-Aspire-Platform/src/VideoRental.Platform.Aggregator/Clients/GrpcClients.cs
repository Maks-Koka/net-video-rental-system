using Grpc.Core;
using VideoRental.Platform.Aggregator.Dtos;
using CatalogGrpc = VideoRental.Catalog.Grpc;
using RentalsGrpc = VideoRental.Rentals.Grpc;
using ReviewsGrpc = VideoRental.Reviews.Grpc;

namespace VideoRental.Platform.Aggregator.Clients;

/* =============================================================================
   gRPC-клієнти Агрегатора (Лаб. 06, Частина 5.1).

   Реалізують ТІ САМІ інтерфейси IRentalsClient / ICatalogClient /
   IReviewsClient, що й HTTP-клієнти Лаб. 05. Тому AggregationService
   (паралельні виклики, часткові відмови) і його модульні тести не
   змінились, а транспорт перемикається одним параметром конфігурації
   Aggregator:Transport = Grpc | Http — так і виміряно порівняння HTTP vs gRPC.

   Типізовані клієнти (CatalogService.CatalogServiceClient тощо) згенеровано з
   тих самих .proto, що й сервери (GrpcServices="Client"), і зареєстровано
   через AddGrpcClient з адресою за логічним іменем: "http://_grpc.catalog-api".

   Виграш gRPC тут не лише в бінарному protobuf і мультиплексуванні HTTP/2:
   «кілька фільмів» і «відгуки на кілька фільмів» — це ОДИН gRPC-виклик
   (GetMoviesByIds, GetForMovies), тоді як REST-клієнт робив запит на кожен id.

   NOT_FOUND -> null («даних немає»), як 404 у HTTP-клієнтів. Інші статуси
   (Unavailable, DeadlineExceeded) летять далі — їх перетворює на
   попередження AggregationService.
   ============================================================================= */

public sealed class GrpcRentalsClient(RentalsGrpc.RentalsService.RentalsServiceClient client) : IRentalsClient
{
    public async Task<RentalDto?> GetRentalAsync(long id, CancellationToken ct)
    {
        var r = await GrpcCall.OrNullAsync(() =>
            client.GetRentalAsync(new RentalsGrpc.GetRentalRequest { Id = id }, cancellationToken: ct).ResponseAsync);

        return r is null ? null : new RentalDto(
            r.Id, r.CustomerId, r.Status,
            r.RentalDate.ToDateTime(),
            DateOnly.Parse(r.DueDate),
            r.PickedUpAt?.ToDateTime(),
            r.ReturnedAt?.ToDateTime(),
            (decimal)r.LateFeeAmount,
            r.Items.Select(i => new RentalItemDto(
                i.MovieId, i.MovieTitle, i.MovieDirector,
                (decimal)i.DailyRate, i.Units, (decimal)i.DailyCharge)).ToList());
    }

    public async Task<CustomerDto?> GetCustomerAsync(long id, CancellationToken ct)
    {
        var c = await GrpcCall.OrNullAsync(() =>
            client.GetCustomerAsync(new RentalsGrpc.GetCustomerRequest { Id = id }, cancellationToken: ct).ResponseAsync);

        return c is null ? null : new CustomerDto(c.Id, c.MembershipNumber, c.FullName, c.Email, c.IsBlocked);
    }

    public async Task<RentalsMovieDto?> GetMovieProjectionAsync(long movieId, CancellationToken ct)
    {
        var m = await GrpcCall.OrNullAsync(() =>
            client.GetMovieProjectionAsync(
                new RentalsGrpc.GetMovieProjectionRequest { MovieId = movieId }, cancellationToken: ct).ResponseAsync);

        return m is null ? null : new RentalsMovieDto(
            m.Id, m.Title, m.Director, (decimal)m.DailyRate, m.DiscsAvailable, m.SyncedAt.ToDateTime());
    }
}

public sealed class GrpcCatalogClient(CatalogGrpc.CatalogService.CatalogServiceClient client) : ICatalogClient
{
    public async Task<MovieDto?> GetMovieAsync(long id, CancellationToken ct)
    {
        var m = await GrpcCall.OrNullAsync(() =>
            client.GetMovieAsync(new CatalogGrpc.GetMovieRequest { Id = id }, cancellationToken: ct).ResponseAsync);

        return m is null ? null : Map(m);
    }

    /// <summary>Один виклик на весь список id (REST-клієнт робив N запитів).</summary>
    public async Task<IReadOnlyList<MovieDto>> GetMoviesAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var request = new CatalogGrpc.GetMoviesByIdsRequest();
        request.Ids.AddRange(ids);

        var reply = await client.GetMoviesByIdsAsync(request, cancellationToken: ct);
        return reply.Movies.Select(Map).ToList();
    }

    private static MovieDto Map(CatalogGrpc.MovieReply m) => new(
        m.Id, m.Title, m.Barcode, (decimal)m.DailyRate, m.AvailableDiscs,
        m.HasReleaseYear ? m.ReleaseYear : null,
        m.DirectorName, m.Genres.ToList());
}

public sealed class GrpcReviewsClient(ReviewsGrpc.ReviewsService.ReviewsServiceClient client) : IReviewsClient
{
    public Task<IReadOnlyList<ReviewDto>> GetForMovieAsync(long movieId, int limit, CancellationToken ct) =>
        GetForMoviesAsync([movieId], limit, ct);

    /// <summary>Один виклик на всі фільми оренди.</summary>
    public async Task<IReadOnlyList<ReviewDto>> GetForMoviesAsync(
        IEnumerable<long> movieIds, int limitPerMovie, CancellationToken ct)
    {
        var request = new ReviewsGrpc.GetForMoviesRequest { LimitPerMovie = limitPerMovie };
        request.MovieIds.AddRange(movieIds);

        var reply = await client.GetForMoviesAsync(request, cancellationToken: ct);

        return reply.Reviews.Select(r => new ReviewDto(
            r.Id, r.MovieId, r.MovieTitle,
            new ReviewerDto(r.HasReviewerCustomerId ? r.ReviewerCustomerId : null, r.ReviewerName),
            r.Rating, string.IsNullOrEmpty(r.Text) ? null : r.Text,
            r.CommentsCount, r.CreatedAt.ToDateTime())).ToList();
    }

    public async Task<IReadOnlyList<MovieRatingDto>> GetRatingsAsync(IEnumerable<long> movieIds, CancellationToken ct)
    {
        var request = new ReviewsGrpc.GetRatingsRequest();
        request.MovieIds.AddRange(movieIds);

        var reply = await client.GetRatingsAsync(request, cancellationToken: ct);

        return reply.Ratings.Select(r => new MovieRatingDto(
            r.MovieId, r.MovieTitle, r.ReviewsCount, r.AverageRating, r.MinRating, r.MaxRating)).ToList();
    }
}

internal static class GrpcCall
{
    /// <summary>NOT_FOUND -> null; решта статусів — виняток для обробки вище.</summary>
    public static async Task<T?> OrNullAsync<T>(Func<Task<T>> call) where T : class
    {
        try
        {
            return await call();
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }
}
