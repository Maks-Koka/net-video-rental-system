using System.Diagnostics;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;

namespace VideoRental.Platform.ServiceDefaults;

/* =============================================================================
   Серверний interceptor логування gRPC (Лаб. 06, Частина 6.2).

   Один клас на всі gRPC-сервіси платформи — підключається в AddGrpcDefaults().
   Логи СТРУКТУРОВАНІ: метод, peer, статус і тривалість — окремі властивості,
   тому в Structured logs Aspire Dashboard за ними можна фільтрувати
   (наприклад, GrpcStatus = NotFound).

     OK             -> Information
     RpcException   -> Warning (очікувана помилка: NotFound, InvalidArgument)
     інший виняток  -> Error зі stack trace (gRPC віддасть клієнту Unknown)

   CorrelationId потрапляє в метадані вхідного виклику з заголовка
   X-Correlation-Id (gRPC-метадані = HTTP/2-заголовки), а CorrelationIdMiddleware
   кладе його в LogContext — тож кожен запис нижче вже містить CorrelationId.
   ============================================================================= */

public sealed class GrpcLoggingInterceptor(ILogger<GrpcLoggingInterceptor> logger) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        var sw = Stopwatch.StartNew();
        var correlationId = context.RequestHeaders.GetValue(CorrelationId.HeaderName.ToLowerInvariant());

        // атрибути бізнес-контексту на span серверного виклику (Частина 6.1)
        Activity.Current?.SetTag("rpc.correlation_id", correlationId);

        try
        {
            var response = await continuation(request, context);

            logger.LogInformation(
                "gRPC {GrpcMethod} from {GrpcPeer}: {GrpcStatus} in {ElapsedMs} ms",
                context.Method, context.Peer, StatusCode.OK, sw.ElapsedMilliseconds);

            return response;
        }
        catch (RpcException ex)
        {
            logger.LogWarning(ex,
                "gRPC {GrpcMethod} from {GrpcPeer}: {GrpcStatus} in {ElapsedMs} ms — {GrpcDetail}",
                context.Method, context.Peer, ex.StatusCode, sw.ElapsedMilliseconds, ex.Status.Detail);

            Activity.Current?.SetTag("rpc.grpc.status_text", ex.StatusCode.ToString());
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "gRPC {GrpcMethod} from {GrpcPeer}: unhandled {ExceptionType} after {ElapsedMs} ms",
                context.Method, context.Peer, ex.GetType().Name, sw.ElapsedMilliseconds);
            throw;
        }
    }
}
