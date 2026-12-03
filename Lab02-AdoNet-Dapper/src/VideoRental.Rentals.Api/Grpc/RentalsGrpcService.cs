using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using VideoRental.Rentals.Bll.Abstractions;
using VideoRental.Rentals.Bll.Dtos;
using VideoRental.Rentals.Domain.Exceptions;
using VideoRental.Rentals.Grpc;

namespace VideoRental.Rentals.Api.Grpc;

/* =============================================================================
   gRPC-сервіс оренд (Лаб. 06, Частина 4.2) — адаптер над BLL Лаб. 02.

   Сервіси BLL ті самі, що й у REST-контролерів (з кешем-декоратором), тому
   картки фільмів і клієнтів для gRPC теж беруться з L1/L2.
   Доменні винятки -> RpcException з відповідним статусом.
   ============================================================================= */

public sealed class RentalsGrpcService(
    IRentalService rentals,
    ICustomerService customers,
    IMovieService movies) : RentalsService.RentalsServiceBase
{
    public override Task<RentalReply> GetRental(GetRentalRequest request, ServerCallContext context) =>
        HandleAsync(request.Id, "Rental", async () =>
            ToReply(await rentals.GetByIdAsync(request.Id, context.CancellationToken)));

    public override Task<CustomerReply> GetCustomer(GetCustomerRequest request, ServerCallContext context) =>
        HandleAsync(request.Id, "Customer", async () =>
        {
            var c = await customers.GetByIdAsync(request.Id, context.CancellationToken);
            return new CustomerReply
            {
                Id = c.Id, MembershipNumber = c.MembershipNumber, FullName = c.FullName,
                Email = c.Email, IsBlocked = c.IsBlocked
            };
        });

    public override Task<MovieProjectionReply> GetMovieProjection(
        GetMovieProjectionRequest request, ServerCallContext context) =>
        HandleAsync(request.MovieId, "MovieId", async () =>
        {
            var m = await movies.GetByIdAsync(request.MovieId, context.CancellationToken);
            return new MovieProjectionReply
            {
                Id = m.Id, Title = m.Title, Director = m.Director,
                DailyRate = (double)m.DailyRate, DiscsAvailable = m.DiscsAvailable,
                SyncedAt = Utc(m.SyncedAt)
            };
        });

    /// <summary>Валідація id та перетворення доменних винятків на gRPC-статуси.</summary>
    private static async Task<T> HandleAsync<T>(long id, string field, Func<Task<T>> action)
    {
        if (id <= 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"{field} id must be positive"));

        try
        {
            return await action();
        }
        catch (NotFoundException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
        catch (ValidationException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
        catch (BusinessConflictException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
    }

    private static RentalReply ToReply(RentalDto r)
    {
        var reply = new RentalReply
        {
            Id = r.Id,
            CustomerId = r.CustomerId,
            Status = r.Status,
            RentalDate = Utc(r.RentalDate),
            DueDate = r.DueDate.ToString("yyyy-MM-dd"),
            LateFeeAmount = (double)r.LateFeeAmount
        };

        if (r.PickedUpAt is { } picked) reply.PickedUpAt = Utc(picked);
        if (r.ReturnedAt is { } returned) reply.ReturnedAt = Utc(returned);

        reply.Items.AddRange(r.Items.Select(i => new RentalItem
        {
            MovieId = i.MovieId, MovieTitle = i.MovieTitle, MovieDirector = i.MovieDirector,
            DailyRate = (double)i.DailyRate, Units = i.Units, DailyCharge = (double)i.DailyCharge
        }));

        return reply;
    }

    // Timestamp вимагає Kind = Utc; значення з БД приходять як Unspecified (UTC за угодою)
    private static Timestamp Utc(DateTime value) =>
        Timestamp.FromDateTime(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
