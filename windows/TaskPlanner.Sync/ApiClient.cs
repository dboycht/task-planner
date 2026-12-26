using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TaskPlanner.Sync;

public sealed class ApiClient : IDisposable
{
    private const int MaxRedirects = 5;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public string? Token { get; set; }

    public ApiClient(string serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new ArgumentException("服务器地址不能为空", nameof(serverUrl));
        var normalized = serverUrl.Trim().TrimEnd('/') + "/";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("服务器地址必须是 http:// 或 https:// 开头的绝对地址", nameof(serverUrl));
        }
        if (!IsAllowedServerUri(uri))
        {
            throw new ArgumentException("非本机服务器必须使用 HTTPS（仅本机回环地址允许 http://）", nameof(serverUrl));
        }
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        _http = new HttpClient(handler) { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<LoginResult> LoginAsync(string account, string password, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["account"] = account,
            ["password"] = password,
        };
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
        using var response = await SendAsync(HttpMethod.Post, "v1/login", payload, withAuth: false, ct: ct);
        var result = await ReadAsync<LoginResult>(response, ct);
        Token = result.Token;
        return result;
    }

    public async Task<LoginResult> RefreshSessionAsync(string refreshToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new ArgumentException("刷新令牌不能为空", nameof(refreshToken));
        }
        var body = new Dictionary<string, object?>
        {
            ["refreshToken"] = refreshToken,
        };
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
        using var response = await SendAsync(
            HttpMethod.Post, "v1/session/refresh", payload, withAuth: false, ct: ct);
        return await ReadAsync<LoginResult>(response, ct);
    }

    public async Task<ChangePage> GetChangesAsync(long after, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"v1/changes?after={after}", null, ct: ct);
        return await ReadAsync<ChangePage>(response, ct);
    }

    public async Task<TaskDto> GetTaskAsync(string id, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"v1/tasks/{Uri.EscapeDataString(id)}", null, ct: ct);
        return await ReadAsync<TaskDto>(response, ct);
    }

    public async Task<TaskDto> PutTaskAsync(
        string id,
        string operationId,
        long baseVersion,
        IReadOnlyDictionary<string, object?> patch,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["operationId"] = operationId,
            ["baseVersion"] = baseVersion,
            ["patch"] = patch,
        };
        return await PutTaskJsonAsync(id, JsonSerializer.Serialize(body, JsonOptions), ct);
    }

    public async Task<TaskDto> DeleteTaskAsync(
        string id,
        string operationId,
        long baseVersion,
        CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["operationId"] = operationId,
            ["baseVersion"] = baseVersion,
        };
        return await DeleteTaskJsonAsync(id, JsonSerializer.Serialize(body, JsonOptions), ct);
    }

    public async Task<TaskDto> PutTaskJsonAsync(string id, string requestJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(requestJson))
        {
            throw new ArgumentException("请求内容不能为空", nameof(requestJson));
        }
        var payload = Encoding.UTF8.GetBytes(requestJson);
        using var response = await SendAsync(HttpMethod.Put, $"v1/tasks/{Uri.EscapeDataString(id)}", payload, ct: ct);
        return await ReadAsync<TaskDto>(response, ct);
    }

    public async Task<TaskDto> DeleteTaskJsonAsync(string id, string requestJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(requestJson))
        {
            throw new ArgumentException("请求内容不能为空", nameof(requestJson));
        }
        var payload = Encoding.UTF8.GetBytes(requestJson);
        using var response = await SendAsync(HttpMethod.Delete, $"v1/tasks/{Uri.EscapeDataString(id)}", payload, ct: ct);
        return await ReadAsync<TaskDto>(response, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        byte[]? payload,
        bool withAuth = true,
        CancellationToken ct = default)
    {
        var currentMethod = method;
        var currentUri = new Uri(_http.BaseAddress!, path);
        for (var redirects = 0; ; redirects++)
        {
            if (!IsAllowedServerUri(currentUri))
            {
                throw new ApiException(0, "insecure_http");
            }
            using var request = new HttpRequestMessage(currentMethod, currentUri);
            if (payload is not null)
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                request.Content = content;
            }
            if (withAuth && !string.IsNullOrEmpty(Token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            }

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            if (!IsRedirect(response.StatusCode))
            {
                return response;
            }

            var status = response.StatusCode;
            var location = response.Headers.Location;
            if (location is null)
            {
                return response;
            }
            if (redirects >= MaxRedirects)
            {
                response.Dispose();
                throw new ApiException(0, "too_many_redirects");
            }

            Uri target;
            try
            {
                target = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            }
            catch (UriFormatException)
            {
                response.Dispose();
                throw new ApiException(0, "invalid_redirect");
            }
            try
            {
                ValidateRedirect(currentUri, target);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();

            if (status == HttpStatusCode.SeeOther
                || ((status == HttpStatusCode.MovedPermanently || status == HttpStatusCode.Found)
                    && currentMethod == HttpMethod.Post))
            {
                currentMethod = HttpMethod.Get;
                payload = null;
            }
            currentUri = target;
        }
    }

    private static bool IsRedirect(HttpStatusCode status) => status is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool IsAllowedServerUri(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }
        return uri.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(uri.Host);
    }

    private static bool IsLoopbackHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
    }

    private static void ValidateRedirect(Uri current, Uri target)
    {
        if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
        {
            throw new ApiException(0, "redirect_not_allowed");
        }
        if (!IsAllowedServerUri(target))
        {
            throw new ApiException(0, "insecure_redirect");
        }
        if (current.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp)
        {
            throw new ApiException(0, "insecure_redirect");
        }
        if (!string.Equals(current.Host, target.Host, StringComparison.OrdinalIgnoreCase)
            || current.Port != target.Port)
        {
            throw new ApiException(0, "redirect_not_allowed");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode)
        {
            var value = JsonSerializer.Deserialize<T>(text, JsonOptions);
            return value ?? throw new ApiException((int)response.StatusCode, "invalid_response");
        }

        var errorCode = "http_error";
        TaskDto? current = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    errorCode = error.GetString() ?? errorCode;
                }
                if (root.TryGetProperty("current", out var currentElement)
                    && currentElement.ValueKind == JsonValueKind.Object)
                {
                    current = JsonSerializer.Deserialize<TaskDto>(currentElement.GetRawText(), JsonOptions);
                }
            }
        }
        catch (JsonException)
        {
            // Keep the generic error code when the body is not JSON.
        }

        throw new ApiException((int)response.StatusCode, errorCode, current);
    }

    public void Dispose() => _http.Dispose();
}
