using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezConnect.Models;

namespace KerkenezConnect.Services.Rclone
{
    public sealed class RcloneRcException : Exception
    {
        public HttpStatusCode StatusCode { get; }
        public string ResponseBody { get; }

        public RcloneRcException(HttpStatusCode statusCode, string responseBody)
            : base($"rclone RC returned {(int)statusCode} ({statusCode}): {responseBody}")
        {
            StatusCode = statusCode;
            ResponseBody = responseBody;
        }
    }

    /// <summary>
    /// Minimal loopback-only HTTP client for rclone-kc.exe RC endpoints (zero NuGet deps, source-gen JSON).
    /// Handles plain-text 401 and 404 responses cleanly.
    /// </summary>
    public sealed class RcloneRcClient : IDisposable
    {
        private readonly HttpClient _http;
        private bool _disposed;

        public Uri BaseUri { get; }

        public RcloneRcClient(int port, string username, string password, HttpMessageHandler? handlerOverride = null)
        {
            if (port is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            BaseUri = new Uri($"http://127.0.0.1:{port}/");

            _http = handlerOverride != null
                ? new HttpClient(handlerOverride, disposeHandler: false)
                : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true);

            _http.BaseAddress = BaseUri;
            _http.Timeout = TimeSpan.FromSeconds(30);

            string token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        public async Task<string> ObscureAsync(string clearText, CancellationToken ct = default)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(
                new RcloneRcObscureRequest { Clear = clearText },
                ConnectJsonContext.Default.RcloneRcObscureRequest);
            string json = await PostRawAsync("core/obscure", body, ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneRcObscureResponse);
            return parsed?.Obscured ?? throw new InvalidOperationException("core/obscure returned empty obscured value.");
        }

        public async Task<RcloneRcKcInfoResponse> GetKcInfoAsync(CancellationToken ct = default)
        {
            string json = await PostRawAsync("kc/info", EmptyJsonObject, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneRcKcInfoResponse)
                ?? throw new InvalidOperationException("kc/info returned empty payload.");
        }

        public async Task<RcloneRcServeStartResponse> StartServeAsync(byte[] canonicalJsonBody, CancellationToken ct = default)
        {
            string json = await PostRawAsync("serve/start", canonicalJsonBody, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneRcServeStartResponse)
                ?? throw new InvalidOperationException("serve/start returned empty payload.");
        }

        public Task<string> StopServeAsync(byte[] jsonBody, CancellationToken ct = default)
            => PostRawAsync("serve/stop", jsonBody, ct);

        public Task<string> StartCopyAsync(byte[] jsonBody, CancellationToken ct = default)
            => PostRawAsync("sync/copy", jsonBody, ct);

        public Task<string> StartSyncAsync(byte[] jsonBody, CancellationToken ct = default)
            => PostRawAsync("sync/sync", jsonBody, ct);

        public async Task<RcloneRcListResponse> ListOperationsAsync(byte[] jsonBody, CancellationToken ct = default)
        {
            string json = await PostRawAsync("operations/list", jsonBody, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneRcListResponse) ?? new RcloneRcListResponse();
        }

        public Task<string> CheckOperationsAsync(byte[] jsonBody, CancellationToken ct = default)
            => PostRawAsync("operations/check", jsonBody, ct);

        public async Task<RcloneRcStatsResponse> GetStatsAsync(byte[]? jsonBody = null, CancellationToken ct = default)
        {
            string json = await PostRawAsync("core/stats", jsonBody ?? EmptyJsonObject, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneRcStatsResponse) ?? new RcloneRcStatsResponse();
        }

        public Task<string> SetBandwidthLimitAsync(string rate, CancellationToken ct = default)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(
                new RcloneRcBwLimitRequest { Rate = string.IsNullOrWhiteSpace(rate) ? "off" : rate },
                ConnectJsonContext.Default.RcloneRcBwLimitRequest);
            return PostRawAsync("core/bwlimit", body, ct);
        }

        public async Task<RcloneRcJobStatusResponse> GetJobStatusAsync(long jobId, CancellationToken ct = default)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(
                new RcloneRcJobStopRequest { Jobid = jobId },
                ConnectJsonContext.Default.RcloneRcJobStopRequest);
            string json = await PostRawAsync("job/status", body, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, ConnectJsonContext.Default.RcloneRcJobStatusResponse) ?? new RcloneRcJobStatusResponse();
        }

        public Task<string> StopJobAsync(long jobId, CancellationToken ct = default)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(
                new RcloneRcJobStopRequest { Jobid = jobId },
                ConnectJsonContext.Default.RcloneRcJobStopRequest);
            return PostRawAsync("job/stop", body, ct);
        }

        public Task<string> QuitAsync(CancellationToken ct = default)
            => PostRawAsync("core/quit", EmptyJsonObject, ct);

        public async Task<string> PostRawAsync(string endpoint, byte[] utf8JsonBody, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var content = new ByteArrayContent(utf8JsonBody);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var resp = await _http.PostAsync(endpoint.TrimStart('/'), content, ct).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new RcloneRcException(resp.StatusCode, text);
            }
            return text;
        }

        private static readonly byte[] EmptyJsonObject = Encoding.UTF8.GetBytes("{}");

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }
}
