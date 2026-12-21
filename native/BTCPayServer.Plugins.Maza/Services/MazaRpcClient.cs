using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace BTCPayServer.Plugins.Maza.Services;

public class MazaRpcException : Exception
{
    public int? Code { get; }
    public MazaRpcException(string message, int? code = null, Exception? innerException = null)
        : base(message, innerException) => Code = code;
}

/// <summary>
/// Minimal JSON-RPC 1.0 client for a Maza daemon (mazad).
/// Reads only; no wallet signing is done from BTCPay.
/// </summary>
public class MazaRpcClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _uri;
    private readonly bool _ownsHttp;
    private readonly string? _authorization;
    private int _nextId;

    public MazaRpcClient(Uri uri, string? user, string? password, HttpClient? http = null, string? walletName = null)
    {
        if (!string.IsNullOrEmpty(walletName))
        {
            // Bitcoin-family wallet RPC: POST /wallet/<name>
            var builder = new UriBuilder(uri);
            builder.Path = builder.Path.TrimEnd('/') + "/wallet/" + Uri.EscapeDataString(walletName);
            uri = builder.Uri;
        }
        _uri = uri;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        if (!string.IsNullOrEmpty(user) && password is not null)
        {
            _authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        }
    }

    public async Task<JsonElement> CallRawAsync(string method, object?[] parameters, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "1.0",
            ["id"] = id.ToString(),
            ["method"] = method,
            ["params"] = parameters
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, _uri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (_authorization is not null)
        {
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(_authorization);
        }
        string body;
        int statusCode;
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout cancels its own request, not the hosted service.
            // Treat it as unavailable evidence; do not terminate the polling loop.
            throw new MazaRpcException($"RPC {method}: request timed out", innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            // An unavailable peer is not negative chain evidence. Let scan callers
            // distinguish RPC failure from an empty successful response.
            throw new MazaRpcException($"RPC {method}: transport unavailable", innerException: ex);
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new MazaRpcException($"RPC {method}: HTTP {statusCode}, non-JSON body: {ex.Message}");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null)
            {
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : error.GetRawText();
                int? code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : null;
                throw new MazaRpcException(message ?? $"{method} failed", code);
            }
            if (!root.TryGetProperty("result", out var result))
            {
                throw new MazaRpcException($"{method} returned no result (HTTP {statusCode})");
            }
            return result.Clone();
        }
    }

    public async Task<long> GetBlockCountAsync(CancellationToken ct = default)
        => (await CallRawAsync("getblockcount", [], ct)).GetInt64();

    public async Task<string> GetBlockHashAsync(long height, CancellationToken ct = default)
        => (await CallRawAsync("getblockhash", [height], ct)).GetString() ?? throw new MazaRpcException("getblockhash: null");

    public async Task<JsonElement> GetBlockAsync(string hash, int verbosity = 1, CancellationToken ct = default)
        => await CallRawAsync("getblock", [hash, verbosity], ct);

    public async Task<JsonElement> GetBlockHeaderAsync(string hash, CancellationToken ct = default)
        => await CallRawAsync("getblockheader", [hash, true], ct);

    public async Task<JsonElement> GetRawTransactionAsync(string txid, CancellationToken ct = default)
        => await CallRawAsync("getrawtransaction", [txid, 1], ct);

    public async Task<JsonElement> GetBlockchainInfoAsync(CancellationToken ct = default)
        => await CallRawAsync("getblockchaininfo", [], ct);

    public async Task<string> GetNewAddressAsync(string? account = null, CancellationToken ct = default)
        => (await CallRawAsync("getnewaddress", account is null ? [] : [account], ct)).GetString()
           ?? throw new MazaRpcException("getnewaddress: null");

    public async Task<bool> ValidateAddressAsync(string address, CancellationToken ct = default)
    {
        var r = await CallRawAsync("validateaddress", [address], ct);
        return r.ValueKind is JsonValueKind.Object && r.TryGetProperty("isvalid", out var v) && v.ValueKind is JsonValueKind.True;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
