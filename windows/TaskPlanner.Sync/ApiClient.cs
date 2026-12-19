using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TaskPlanner.Sync;

public sealed class ApiClient : IDisposable
{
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
        _http = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<LoginResult> LoginAsync(string account, string password, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["account"] = account,
            ["password"] = password,
        };
        using var request = BuildRequest(HttpMethod.Post, "v1/login", body, withAuth: false);
        using var response = await _http.SendAsync(request, ct);
        var result = await ReadAsync<LoginResult>(response, ct);
        Token = result.Token;
        return result;
    }

    public async Task<ChangePage> GetChangesAsync(long after, CancellationToken ct = default)
    {
        using var request = BuildRequest(HttpMethod.Get, $"v1/changes?after={after}", null);
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<ChangePage>(response, ct);
    }

    public async Task<TaskDto> GetTaskAsync(string id, CancellationToken ct = default)
    {
        using var request = BuildRequest(HttpMethod.Get, $"v1/tasks/{Uri.EscapeDataString(id)}", null);
        using var response = await _http.SendAsync(request, ct);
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
        using var request = BuildRequest(HttpMethod.Put, $"v1/tasks/{Uri.EscapeDataString(id)}", body);
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<TaskDto>(response, ct);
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
        using var request = BuildRequest(HttpMethod.Delete, $"v1/tasks/{Uri.EscapeDataString(id)}", body);
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<TaskDto>(response, ct);
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, string path, object? body, bool withAuth = true)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8,
                "application/json");
        }
        if (withAuth && !string.IsNullOrEmpty(Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        return request;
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
