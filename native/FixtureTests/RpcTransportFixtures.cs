using System.Net;
using BTCPayServer.Plugins.Maza.Services;

internal static class RpcTransportFixtures
{
    private static readonly Uri FixtureUri = new("http://fixture.invalid/");

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("RPC transport fixture assertion failed");
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json) };

    private static HttpResponseMessage Healthy() => Json("""{"result":42,"error":null,"id":"2"}""");

    private static void FailsThenHealthy(Exception failure, string expectedMessage)
    {
        using var handler = new FakeHandler((_, _, call) =>
            call == 1 ? Task.FromException<HttpResponseMessage>(failure) : Task.FromResult(Healthy()));
        using var http = new HttpClient(handler);
        using var rpc = new MazaRpcClient(FixtureUri, null, null, http);

        try
        {
            _ = rpc.GetBlockCountAsync(default).GetAwaiter().GetResult();
            throw new Exception("Expected RPC failure, not successful evidence");
        }
        catch (MazaRpcException ex)
        {
            Check(ex.Message.Contains(expectedMessage, StringComparison.Ordinal));
            Check(ex.Code is null && ex.InnerException is not null);
        }
        Check(handler.Calls == 1); // No silent retry of an RPC operation.
        Check(rpc.GetBlockCountAsync(default).GetAwaiter().GetResult() == 42);
        Check(handler.Calls == 2);
    }

    internal static void TimeoutThenHealthy()
    {
        using var handler = new FakeHandler(async (_, token, call) =>
        {
            if (call == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Healthy();
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(250) };
        using var rpc = new MazaRpcClient(FixtureUri, null, null, http);
        try
        {
            _ = rpc.GetBlockCountAsync(default).GetAwaiter().GetResult();
            throw new Exception("Expected timeout, not successful evidence");
        }
        catch (MazaRpcException ex)
        {
            Check(ex.Message.Contains("request timed out", StringComparison.Ordinal));
            Check(ex.InnerException is OperationCanceledException && ex.Code is null);
        }
        Check(handler.Calls == 1);
        Check(rpc.GetBlockCountAsync(default).GetAwaiter().GetResult() == 42);
        Check(handler.Calls == 2);
    }

    internal static void UnavailableThenHealthy() =>
        FailsThenHealthy(new HttpRequestException("synthetic transport failure"), "transport unavailable");

    internal static void CallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new FakeHandler((_, token, _) =>
        {
            cts.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        });
        using var http = new HttpClient(handler);
        using var rpc = new MazaRpcClient(FixtureUri, null, null, http);
        try
        {
            _ = rpc.GetBlockCountAsync(cts.Token).GetAwaiter().GetResult();
            throw new Exception("Expected caller cancellation");
        }
        catch (OperationCanceledException)
        {
            Check(cts.IsCancellationRequested);
        }
        Check(handler.Calls == 1);
    }

    internal static void RpcError()
    {
        using var handler = new FakeHandler((_, _, _) => Task.FromResult(
            Json("""{"result":null,"error":{"code":-5,"message":"fixture not found"},"id":"1"}""",
                HttpStatusCode.InternalServerError)));
        using var http = new HttpClient(handler);
        using var rpc = new MazaRpcClient(FixtureUri, null, null, http);
        try
        {
            _ = rpc.GetBlockCountAsync(default).GetAwaiter().GetResult();
            throw new Exception("Expected JSON RPC error");
        }
        catch (MazaRpcException ex)
        {
            Check(ex.Code == -5 && ex.Message == "fixture not found");
        }
        Check(handler.Calls == 1);
    }

    private sealed class FakeHandler(
        Func<HttpRequestMessage, CancellationToken, int, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token, ++Calls);
    }
}
