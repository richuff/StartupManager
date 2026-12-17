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

/// <summary>上传进度：已发送字节数 / 总字节数。</summary>
public readonly record struct HanamiUploadProgress(long BytesSent, long TotalBytes)
{
    public double Percent => TotalBytes <= 0 ? 0 : Math.Clamp(BytesSent * 100d / TotalBytes, 0, 100);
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
    /// 服务端 /api/clipboard 走通用 JSON 解析器，请求体上限只有 16 KB
    /// （server/main.js 里 parse 的默认值），这里留出余量按 15 KB 判断。
    /// 超过这个大小的文本改走 /api/files 以 .txt 文件上传，避免长文本被拒。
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
    public async Task<HanamiFileInfo> UploadFileAsync(string filePath,
        IProgress<HanamiUploadProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new StartupManagerException("没有可上传的文件。");
        if (!File.Exists(filePath))
            throw new StartupManagerException($"文件不存在：{filePath}");

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return await UploadStreamAsync(stream, stream.Length, Path.GetFileName(filePath),
            ContentTypeFor(filePath), progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 上传内存中的一段字节（用于把超长剪贴板文本当作 .txt 文件发送）。
    /// </summary>
    public async Task<HanamiFileInfo> UploadBytesAsync(byte[] data, string name, string contentType,
        IProgress<HanamiUploadProgress>? progress = null, CancellationToken ct = default)
    {
        if (data.Length == 0)
            throw new StartupManagerException("没有可上传的内容。");

        using var stream = new MemoryStream(data, writable: false);
        return await UploadStreamAsync(stream, data.Length, name, contentType, progress, ct)
            .ConfigureAwait(false);
    }

    private async Task<HanamiFileInfo> UploadStreamAsync(Stream stream, long length, string name,
        string contentType, IProgress<HanamiUploadProgress>? progress, CancellationToken ct)
    {
        var url = new Uri(_baseUri, "api/files?name=" + Uri.EscapeDataString(name));

        for (var attempt = 0; ; attempt++)
        {
            await EnsureSessionAsync(ct).ConfigureAwait(false);

            // 会话过期后需要重发，因此每次尝试都要把流退回到开头。
            if (stream.CanSeek) stream.Position = 0;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(UploadTimeout);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                var content = new StreamContent(new ProgressStream(stream, progress, length));
                content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
                content.Headers.ContentLength = length;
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

                return ParseFileInfo(body, name, length);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new StartupManagerException("上传超时，请检查花见服务器地址与网络。");
            }
        }
    }

    /// <summary>
    /// 把一段文本同步到花见，返回给用户看的说明。
    /// 服务端 /api/clipboard 的请求体上限只有 16 KB，超长文本改以
    /// <c>clipboard-时间戳.txt</c> 的形式走 /api/files，保证内容完整送达。
    /// </summary>
    public async Task<string> UploadClipboardAsync(string text,
        IProgress<HanamiUploadProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new StartupManagerException("剪贴板没有可同步的文本。");

        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxClipboardBytes)
        {
            var name = $"clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            await UploadBytesAsync(Encoding.UTF8.GetBytes(text), name, "text/plain", progress, ct)
                .ConfigureAwait(false);
            return $"文本较长（{bytes / 1024} KB），已作为文件 {name} 上传";
        }

        progress?.Report(new HanamiUploadProgress(0, bytes));
        var device = string.IsNullOrWhiteSpace(_settings.DeviceName)
            ? Environment.MachineName
            : _settings.DeviceName.Trim();
        if (device.Length > 32) device = device[..32];

        await SendJsonAsync(HttpMethod.Post, "api/clipboard",
            new { content = text, device }, "同步剪贴板失败", ct).ConfigureAwait(false);
        progress?.Report(new HanamiUploadProgress(bytes, bytes));
        return $"已同步剪贴板（{text.Length} 字符）";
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

    /// <summary>
    /// 只读包装流：把 HttpContent 读取的字节数上报为上传进度。
    /// 每 128 KB 上报一次，避免进度回调过于频繁。
    /// </summary>
    private sealed class ProgressStream : Stream
    {
        private const long ReportStep = 128 * 1024;

        private readonly Stream _inner;
        private readonly IProgress<HanamiUploadProgress>? _progress;
        private readonly long _total;
        private long _read;
        private long _reported;

        public ProgressStream(Stream inner, IProgress<HanamiUploadProgress>? progress, long total)
        {
            _inner = inner;
            _progress = progress;
            _total = total;
        }

        private int Track(int count)
        {
            if (count <= 0) return count;

            _read += count;
            if (_progress is null) return count;

            if (_read - _reported >= ReportStep || _read >= _total)
            {
                _reported = _read;
                _progress.Report(new HanamiUploadProgress(_read, _total));
            }
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _total;

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Track(_inner.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer) => Track(_inner.Read(buffer));

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => Track(await _inner.ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => Track(await _inner.ReadAsync(buffer, ct).ConfigureAwait(false));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            // 内层流由调用方负责释放。
            base.Dispose(disposing);
        }
    }

    public void Dispose() => _http.Dispose();
}