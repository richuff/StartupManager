using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace StartupManager.Core.Hanami;

/// <summary>服务端 /api/files 返回的文件元数据。</summary>
public sealed class HanamiFileInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long Size { get; init; }
}

/// <summary>
/// 花见（hanami-monitor）HTTP 客户端，负责文件中转上传与剪贴板同步。
///
/// 服务端的两条硬性约定（见 server/main.js）：
/// 1. 所有 /api 请求必须带 <c>x-hanami: 1</c>，否则直接 403；
/// 2. 设了 HANAMI_PASSWORD 时必须先 POST /api/login 拿 hanami_sid 会话 Cookie。
///    Bearer 令牌（HANAMI_API_TOKEN）是只读的，不能用于上传。
/// </summary>
public sealed class HanamiClient : IDisposable
{
    /// <summary>
    /// 服务端 /api/clipboard 走通用 JSON 解析器，当前请求体上限为 16 KB
    /// （server/main.js 里 parse 的默认值），这里留出余量按 15 KB 判断。
    /// </summary>
    public const int MaxClipboardBytes = 15 * 1024;

    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly HanamiSettings _settings;
    private readonly Uri _baseUri;
    private string _session;

    public HanamiClient(HanamiSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _baseUri = ResolveBaseUri(settings.BaseUrl);
        _session = settings.SessionCookie ?? "";

        // 花见是自建中转服务，一律直连：本机/局域网不必走代理，而系统或环境代理
        // （例如 Clash 的 HTTP_PROXY）会把请求转发出去并回 502 Bad Gateway。
        _http = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan, // 每个请求单独设超时（上传可能很久）
        };
        _http.DefaultRequestHeaders.Add("x-hanami", "1");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public string BaseUrl => _baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');

    /// <summary>把用户输入的地址规范成绝对 Uri，非法时抛出可展示的中文错误。</summary>
    public static Uri ResolveBaseUri(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0)
            throw new StartupManagerException("尚未配置花见服务器地址，请先填写形如 http://127.0.0.1:3000 的地址。");

        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new StartupManagerException($"花见服务器地址无效：{raw}（应形如 http://192.168.1.10:3000）。");

        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/");
    }

    /// <summary>上传单个文件（POST /api/files?name=...，请求体是文件原始字节）。</summary>
    public async Task<HanamiFileInfo> UploadFileAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new StartupManagerException("没有可上传的文件。");
        if (!File.Exists(filePath))
            throw new StartupManagerException($"文件不存在：{filePath}");

        var name = Path.GetFileName(filePath);
        var url = new Uri(_baseUri, "api/files?name=" + Uri.EscapeDataString(name));

        for (var attempt = 0; ; attempt++)
        {
            await EnsureSessionAsync(ct).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(UploadTimeout);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var content = new StreamContent(stream);
                content.Headers.ContentType = new MediaTypeHeaderValue(ContentTypeFor(filePath));
                content.Headers.ContentLength = stream.Length;
                request.Content = content;
                ApplySession(request);

                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                    .ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && HasPassword)
                {
                    _session = ""; // 会话过期：重新登录后再试一次
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new StartupManagerException(DescribeError(response, body, "上传文件失败"));

                return ParseFileInfo(body, name, new FileInfo(filePath).Length);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new StartupManagerException("上传超时，请检查花见服务器地址与网络。");
            }
        }
    }

    /// <summary>把一段文本上传到花见剪贴板（POST /api/clipboard）。</summary>
    public async Task UploadClipboardAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new StartupManagerException("剪贴板没有可同步的文本。");

        if (Encoding.UTF8.GetByteCount(text) > MaxClipboardBytes)
            throw new StartupManagerException(
                $"文本超过服务端 {MaxClipboardBytes / 1024} KB 的剪贴板请求上限，已跳过。");

        var device = string.IsNullOrWhiteSpace(_settings.DeviceName)
            ? Environment.MachineName
            : _settings.DeviceName.Trim();
        if (device.Length > 32) device = device[..32];

        await SendJsonAsync(HttpMethod.Post, "api/clipboard",
            new { content = text, device }, "同步剪贴板失败", ct).ConfigureAwait(false);
    }

    /// <summary>测试连通性：读取 /api/state（同时验证地址与登录状态）。</summary>
    public async Task<string> TestConnectionAsync(CancellationToken ct = default)
    {
        await SendJsonAsync(HttpMethod.Get, "api/state", null, "连接花见服务失败", ct)
            .ConfigureAwait(false);
        return "连接正常";
    }

    private bool HasPassword => !string.IsNullOrWhiteSpace(_settings.Password);

    private async Task SendJsonAsync(HttpMethod method, string route, object? payload,
        string failureTitle, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await EnsureSessionAsync(ct).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ApiTimeout);

            try
            {
                using var request = new HttpRequestMessage(method, new Uri(_baseUri, route));
                if (payload is not null)
                {
                    request.Content = new StringContent(JsonSerializer.Serialize(payload),
                        Encoding.UTF8, "application/json");
                }
                ApplySession(request);

                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && HasPassword)
                {
                    _session = "";
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new StartupManagerException(DescribeError(response, body, failureTitle));
                return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new StartupManagerException("请求花见服务超时，请检查服务器地址与网络。");
            }
        }
    }

    /// <summary>服务端启用密码时，首次请求前先登录换取 hanami_sid 会话。</summary>
    private async Task EnsureSessionAsync(CancellationToken ct)
    {
        if (!HasPassword || _session.Length > 0) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ApiTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "api/login"))
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { password = _settings.Password, remember = true }),
                    Encoding.UTF8, "application/json"),
            };

            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new StartupManagerException(DescribeError(response, body, "登录花见服务失败"));

            var sid = ReadSessionCookie(response);
            if (string.IsNullOrEmpty(sid))
                throw new StartupManagerException("登录成功，但服务端没有返回会话 Cookie。");

            _session = sid;
            _settings.SessionCookie = sid; // 由调用方决定是否落盘
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StartupManagerException("登录花见服务超时，请检查服务器地址与网络。");
        }
    }

    private void ApplySession(HttpRequestMessage request)
    {
        if (_session.Length > 0)
            request.Headers.TryAddWithoutValidation("Cookie", "hanami_sid=" + _session);
    }

    private static string? ReadSessionCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)) return null;

        foreach (var raw in values)
        {
            var marker = raw.IndexOf("hanami_sid=", StringComparison.OrdinalIgnoreCase);
            if (marker < 0) continue;

            var start = marker + "hanami_sid=".Length;
            var end = raw.IndexOf(';', start);
            var value = end < 0 ? raw[start..] : raw[start..end];
            value = value.Trim();
            if (value.Length > 0) return value;
        }
        return null;
    }

    private static string DescribeError(HttpResponseMessage response, string body, string title)
    {
        var detail = ExtractError(body);
        if (string.IsNullOrWhiteSpace(detail))
        {
            detail = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "服务端要求登录，请检查管理密码。",
                HttpStatusCode.Forbidden => "服务端拒绝了该请求（请确认地址指向 Hanami 服务本身）。",
                HttpStatusCode.RequestEntityTooLarge => "内容超过服务端大小上限。",
                HttpStatusCode.InsufficientStorage => "中转存储空间不足，请先清理旧文件。",
                HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout =>
                    "服务端返回 502/504，请确认地址与端口指向花见服务（默认 3000），且没有被系统代理拦截。",
                _ => $"服务端返回 {(int)response.StatusCode} {response.ReasonPhrase}。",
            };
        }

        return $"{title}：{detail}";
    }

    private static string? ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
                return error.GetString();
        }
        catch (JsonException)
        {
            // 非 JSON 响应（例如反向代理的错误页）直接忽略，由状态码兜底。
        }
        return null;
    }

    private static HanamiFileInfo ParseFileInfo(string body, string fallbackName, long fallbackSize)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object)
            {
                return new HanamiFileInfo
                {
                    Id = file.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                        ? id.GetString() ?? ""
                        : "",
                    Name = file.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                        ? name.GetString() ?? fallbackName
                        : fallbackName,
                    Size = file.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes)
                        ? bytes
                        : fallbackSize,
                };
            }
        }
        catch (JsonException)
        {
            // 响应体异常不影响“上传已成功”的结论，用本地信息兜底。
        }

        return new HanamiFileInfo { Name = fallbackName, Size = fallbackSize };
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".7z" => "application/x-7z-compressed",
        ".rar" => "application/vnd.rar",
        ".txt" or ".log" or ".md" or ".csv" or ".json" or ".xml" or ".yml" or ".yaml" => "text/plain",
        _ => "application/octet-stream",
    };

    public void Dispose() => _http.Dispose();
}