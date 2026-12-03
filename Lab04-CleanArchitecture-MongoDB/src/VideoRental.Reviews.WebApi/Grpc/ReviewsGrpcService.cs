using FluentValidation;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using MediatR;
using VideoRental.Reviews.Application.Reviews.Queries;
using VideoRental.Reviews.Grpc;

namespace VideoRental.Reviews.WebApi.Grpc;

/* =============================================================================
   gRPC-сервіс відгуків (Лаб. 06, Частина 4.2) — адаптер над Application.

   Як і REST-контролер, він лише надсилає запити MediatR: валідація
   (ValidationBehavior), логування й кеш (CachedReviewQueries) працюють для
   gRPC автоматично. ValidationException -> INVALID_ARGUMENT.
   ============================================================================= */

public sealed class ReviewsGrpcService(ISender mediator) : ReviewsService.ReviewsServiceBase
{
    private const int MaxMovies = 100;

    public override async Task<ReviewsReply> GetForMovies(GetForMoviesRequest request, ServerCallContext context)
    {
        var ids = Validate(request.MovieIds);
        var limit = request.LimitPerMovie <= 0 ? 5 : Math.Min(request.LimitPerMovie, 50);

        var reply = new ReviewsReply();

        try
        {
            foreach (var movieId in ids)
            {
                var page = await mediator.Send(
                    new GetReviewsListQuery(movieId, null, 1, limit), context.CancellationToken);

                reply.Reviews.AddRange(page.Items.Select(r =>
                {
                    var review = new Review
                    {
                        Id = r.Id, MovieId = r.MovieId, MovieTitle = r.MovieTitle,
                        ReviewerName = r.Reviewer.DisplayName, Rating = r.Rating,
                        Text = r.Text ?? "", CommentsCount = r.CommentsCount,
                        CreatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc))
                    };
                    if (r.Reviewer.CustomerId is { } customerId)
                        review.ReviewerCustomerId = customerId;
                    return review;
                }));
            }
        }
        catch (ValidationException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }

        return reply;
    }

    public override async Task<RatingsReply> GetRatings(GetRatingsRequest request, ServerCallContext context)
    {
        var wanted = request.MovieIds.Count == 0 ? null : Validate(request.MovieIds).ToHashSet();

        var ratings = await mediator.Send(new GetMovieRatingsQuery(), context.CancellationToken);

        var reply = new RatingsReply();
        reply.Ratings.AddRange(ratings
            .Where(r => wanted is null || wanted.Contains(r.MovieId))
            .Select(r => new MovieRating
            {
                MovieId = r.MovieId, MovieTitle = r.MovieTitle, ReviewsCount = r.ReviewsCount,
                AverageRating = r.AverageRating, MinRating = r.MinRating, MaxRating = r.MaxRating
            }));

        return reply;
    }

    private static List<long> Validate(IEnumerable<long> movieIds)
    {
        var ids = movieIds.Distinct().ToList();

        if (ids.Count > MaxMovies)
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"At most {MaxMovies} movie ids per request"));

        if (ids.Any(id => id <= 0))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Movie ids must be positive"));

        return ids;
    }
}
