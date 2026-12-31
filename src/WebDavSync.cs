using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nps2FA;

/// <summary>
/// 坚果云 / 通用 WebDAV 端到端加密同步配置。
///
/// 安全约束：
///   - 应用密码与端到端加密口令绝不明文落盘：序列化到宿主设置时统一经 <see cref="DpapiBox"/> 绑定当前 Windows 账户；
///   - 上传到 WebDAV 的文件始终是 AES-256-GCM 密文（与导出备份同格式 .npsbk），云端永远看不到明文密钥或密码；
///   - 日志、通知与状态栏绝不回显应用密码或加密口令。
/// </summary>
internal sealed class WebDavConfig
{
    public const string DefaultServerUrl = "https://dav.jianguoyun.com/dav/";
    public const string DefaultRemotePath = "Nps2FAPro/2fa-sync.npsbk";

    public string ServerUrl { get; set; } = DefaultServerUrl;
    public string Username { get; set; } = "";
    public string RemotePath { get; set; } = DefaultRemotePath;
    public bool AutoUploadOnSave { get; set; }
    public bool AutoPullOnStart { get; set; }
    public long LastSyncUtc { get; set; }
    public string LastSyncNote { get; set; } = "";

    [JsonIgnore]
    public string AppPassword { get; set; } = "";

    [JsonIgnore]
    public string SyncPassphrase { get; set; } = "";

    /// <summary>DPAPI 包装后的密文（仅用于持久化存储）。</summary>
    public string AppPasswordProtected { get; set; } = "";

    /// <summary>DPAPI 包装后的密文（仅用于持久化存储）。</summary>
    public string SyncPassphraseProtected { get; set; } = "";

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ServerUrl)
        && !string.IsNullOrWhiteSpace(Username)
        && !string.IsNullOrEmpty(AppPassword)
        && !string.IsNullOrWhiteSpace(RemotePath)
        && !string.IsNullOrEmpty(SyncPassphrase)
        && SyncPassphrase.Length >= VaultCrypto.MinPassphraseLength;

    public WebDavConfig Clone() => new()
    {
        ServerUrl = ServerUrl,
        Username = Username,
        RemotePath = RemotePath,
        AutoUploadOnSave = AutoUploadOnSave,
        AutoPullOnStart = AutoPullOnStart,
        LastSyncUtc = LastSyncUtc,
        LastSyncNote = LastSyncNote,
        AppPassword = AppPassword,
        SyncPassphrase = SyncPassphrase,
        AppPasswordProtected = AppPasswordProtected,
        SyncPassphraseProtected = SyncPassphraseProtected,
    };

    public string ToStoredJson()
    {
        var copy = Clone();
        copy.ServerUrl = NormalizeServerUrl(copy.ServerUrl);
        copy.Username = (copy.Username ?? "").Trim();
        copy.RemotePath = NormalizeRemotePath(copy.RemotePath);
        copy.AppPasswordProtected = ProtectSecret(copy.AppPassword);
        copy.SyncPassphraseProtected = ProtectSecret(copy.SyncPassphrase);
        return JsonSerializer.Serialize(copy);
    }

    public static WebDavConfig FromStoredJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new WebDavConfig();
        try
        {
            var cfg = JsonSerializer.Deserialize<WebDavConfig>(raw) ?? new WebDavConfig();
            cfg.ServerUrl = string.IsNullOrWhiteSpace(cfg.ServerUrl) ? DefaultServerUrl : NormalizeServerUrl(cfg.ServerUrl);
            cfg.RemotePath = string.IsNullOrWhiteSpace(cfg.RemotePath) ? DefaultRemotePath : NormalizeRemotePath(cfg.RemotePath);
            cfg.Username = (cfg.Username ?? "").Trim();
            cfg.AppPassword = UnprotectSecret(cfg.AppPasswordProtected);
            cfg.SyncPassphrase = UnprotectSecret(cfg.SyncPassphraseProtected);
            return cfg;
        }
        catch
        {
            return new WebDavConfig();
        }
    }

    public static string NormalizeServerUrl(string? raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return DefaultServerUrl;
        if (!s.EndsWith('/')) s += '/';
        return s;
    }

    public static string NormalizeRemotePath(string? raw)
    {
        string s = (raw ?? "").Trim().Replace('\\', '/').TrimStart('/');
        return s.Length == 0 ? DefaultRemotePath : s;
    }

    private static string ProtectSecret(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        byte[] bytes = Encoding.UTF8.GetBytes(plain);
        return DpapiBox.TryProtect(bytes, out byte[] wrapped, out _)
            ? Convert.ToBase64String(wrapped)
            : "";
    }

    private static string UnprotectSecret(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return "";
        try
        {
            byte[] wrapped = Convert.FromBase64String(b64);
            return DpapiBox.TryUnprotect(wrapped, out byte[] plain, out _)
                ? Encoding.UTF8.GetString(plain)
                : "";
        }
        catch
        {
            return "";
        }
    }
}

/// <summary>一次 WebDAV 同步操作的结果。</summary>
internal sealed record WebDavSyncResult(bool Ok, string Message, int Added = 0, int Updated = 0, int Skipped = 0);

/// <summary>
/// 坚果云 / 通用 WebDAV 客户端（零第三方依赖，纯 <see cref="HttpClient"/> + <see cref="VaultCrypto"/>）。
/// 国内坚果云优先直连（绕开系统代理导致的超时/TLS 抖动），直连失败再按默认代理重试一次。
/// </summary>
internal static class WebDavSyncClient
{
    private static readonly HttpMethod PropFindMethod = new("PROPFIND");
    private static readonly HttpMethod MkColMethod = new("MKCOL");

    public static async Task<WebDavSyncResult> TestAsync(WebDavConfig rawConfig, CancellationToken ct = default)
    {
        if (!ValidateConnection(rawConfig, out var cfg, out var baseUri, out string err))
            return new WebDavSyncResult(false, err);

        return await WithFallbackAsync(cfg, async http =>
        {
            using var req = new HttpRequestMessage(PropFindMethod, baseUri);
            req.Headers.Add("Depth", "0");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);

            int code = (int)resp.StatusCode;
            if (code is 200 or 207)
                return new WebDavSyncResult(true, $"连接成功（{baseUri.Host}，HTTP {code}）");

            return new WebDavSyncResult(false, ExplainHttpError(resp.StatusCode, "测试连接"));
        }).ConfigureAwait(false);
    }

    public static async Task<WebDavSyncResult> UploadAsync(WebDavConfig rawConfig, AccountStore store, CancellationToken ct = default)
    {
        if (!ValidateConnection(rawConfig, out var cfg, out var baseUri, out string err))
            return new WebDavSyncResult(false, err);

        if (string.IsNullOrEmpty(cfg.SyncPassphrase) || cfg.SyncPassphrase.Length < VaultCrypto.MinPassphraseLength)
            return new WebDavSyncResult(false, $"加密口令至少 {VaultCrypto.MinPassphraseLength} 位（用于端到端 AES-256-GCM 加密）");

        if (!store.ExportBackupBytes(cfg.SyncPassphrase, out byte[] blob, out string exportError, out int count))
            return new WebDavSyncResult(false, exportError);

        Uri fileUri = CombineUri(baseUri, cfg.RemotePath);
        string[] folders = GetFolderSegments(cfg.RemotePath);

        return await WithFallbackAsync(cfg, async http =>
        {
            var mkErr = await EnsureFoldersAsync(http, baseUri, folders, ct).ConfigureAwait(false);
            if (mkErr != null) return new WebDavSyncResult(false, mkErr);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, fileUri)
                {
                    Content = new ByteArrayContent(blob),
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.NoContent)
                {
                    double kb = blob.Length / 1024.0;
                    return new WebDavSyncResult(true, $"已加密上传 {count} 条记录（{kb:0.0} KB）→ {cfg.RemotePath}");
                }

                // 某些 WebDAV 服务端在父目录未建好时返回 409 Conflict：补建目录后重试一次
                if (resp.StatusCode == HttpStatusCode.Conflict && attempt == 0)
                {
                    var retryMk = await EnsureFoldersAsync(http, baseUri, folders, ct).ConfigureAwait(false);
                    if (retryMk != null) return new WebDavSyncResult(false, retryMk);
                    continue;
                }

                return new WebDavSyncResult(false, ExplainHttpError(resp.StatusCode, "上传"));
            }

            return new WebDavSyncResult(false, "上传失败：重试后仍未成功");
        }).ConfigureAwait(false);
    }

    public static async Task<WebDavSyncResult> PullAndMergeAsync(WebDavConfig rawConfig, AccountStore store, CancellationToken ct = default)
    {
        if (!ValidateConnection(rawConfig, out var cfg, out var baseUri, out string err))
            return new WebDavSyncResult(false, err);

        if (string.IsNullOrEmpty(cfg.SyncPassphrase) || cfg.SyncPassphrase.Length < VaultCrypto.MinPassphraseLength)
            return new WebDavSyncResult(false, $"加密口令至少 {VaultCrypto.MinPassphraseLength} 位");

        Uri fileUri = CombineUri(baseUri, cfg.RemotePath);

        return await WithFallbackAsync(cfg, async http =>
        {
            using var resp = await http.GetAsync(fileUri, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new WebDavSyncResult(false, $"远端尚无同步文件（{cfg.RemotePath}），可先点「立即上传」");

            if (!resp.IsSuccessStatusCode)
                return new WebDavSyncResult(false, ExplainHttpError(resp.StatusCode, "下载"));

            byte[] blob = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (!store.ImportBackupBytes(blob, cfg.SyncPassphrase, out string importErr,
                    out int added, out int updated, out int skipped))
            {
                return new WebDavSyncResult(false, importErr);
            }

            string summary = added == 0 && updated == 0
                ? $"已是最新（比对 {skipped} 条，无变更）"
                : $"拉取合并完成：新增 {added} 条，补全 {updated} 条，跳过重复 {skipped} 条";
            return new WebDavSyncResult(true, summary, added, updated, skipped);
        }).ConfigureAwait(false);
    }

    private static async Task<WebDavSyncResult> WithFallbackAsync(
        WebDavConfig cfg,
        Func<HttpClient, Task<WebDavSyncResult>> action)
    {
        bool preferDirect = cfg.ServerUrl.Contains("jianguoyun.com", StringComparison.OrdinalIgnoreCase);
        bool[] proxyModes = preferDirect ? new[] { false, true } : new[] { true, false };

        Exception? lastEx = null;
        foreach (bool useProxy in proxyModes)
        {
            try
            {
                using var http = CreateClient(cfg, useProxy);
                return await action(http).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                lastEx = ex;
            }
            catch (Exception ex)
            {
                return new WebDavSyncResult(false, $"同步异常：{ex.Message}");
            }
        }

        string reason = lastEx is TaskCanceledException ? "连接超时" : (lastEx?.Message ?? "网络不可达");
        return new WebDavSyncResult(false, $"无法连接服务器：{reason}");
    }

    private static async Task<string?> EnsureFoldersAsync(HttpClient http, Uri baseUri, string[] folders, CancellationToken ct)
    {
        string current = "";
        foreach (string seg in folders)
        {
            current = current.Length == 0 ? seg : current + "/" + seg;
            Uri dirUri = CombineUri(baseUri, current + "/");
            using var req = new HttpRequestMessage(MkColMethod, dirUri);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);

            int code = (int)resp.StatusCode;
            // 201 Created / 405 Method Not Allowed（已存在）/ 301 / 200 都视为目录就绪
            if (code is 201 or 200 or 204 or 301 or 405) continue;
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return ExplainHttpError(resp.StatusCode, "创建远端目录");
        }
        return null;
    }

    private static bool ValidateConnection(WebDavConfig raw, out WebDavConfig normalized, out Uri baseUri, out string error)
    {
        normalized = raw.Clone();
        normalized.ServerUrl = WebDavConfig.NormalizeServerUrl(raw.ServerUrl);
        normalized.Username = (raw.Username ?? "").Trim();
        normalized.RemotePath = WebDavConfig.NormalizeRemotePath(raw.RemotePath);
        baseUri = null!;

        if (!Uri.TryCreate(normalized.ServerUrl, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
        {
            error = "WebDAV 地址格式无效（需以 https:// 或 http:// 开头）";
            return false;
        }

        if (string.IsNullOrWhiteSpace(normalized.Username))
        {
            error = "请填写坚果云 / WebDAV 账号（邮箱）";
            return false;
        }

        if (string.IsNullOrEmpty(normalized.AppPassword))
        {
            error = "请填写坚果云「应用密码」（非登录密码）";
            return false;
        }

        baseUri = parsed;
        error = "";
        return true;
    }

    private static HttpClient CreateClient(WebDavConfig cfg, bool useProxy)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = useProxy,
            AllowAutoRedirect = true,
        };
        var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        string token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{cfg.Username}:{cfg.AppPassword}"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Nps2FAPro/1.6");
        return http;
    }

    private static Uri CombineUri(Uri baseUri, string relativePath)
    {
        var escaped = string.Join("/",
            relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
        if (relativePath.EndsWith('/') && escaped.Length > 0) escaped += "/";
        return new Uri(baseUri, escaped);
    }

    private static string[] GetFolderSegments(string remotePath)
    {
        string[] parts = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 1 ? Array.Empty<string>() : parts[..^1];
    }

    private static string ExplainHttpError(HttpStatusCode code, string action) => code switch
    {
        HttpStatusCode.Unauthorized => $"{action}失败（401）：请检查账号，密码须填写坚果云「应用密码」而非登录密码",
        HttpStatusCode.Forbidden => $"{action}失败（403）：无权访问，请确认坚果云已开启第三方应用授权（WebDAV）",
        HttpStatusCode.NotFound => $"{action}失败（404）：地址或远端路径不存在",
        HttpStatusCode.InsufficientStorage => $"{action}失败（507）：云盘空间不足",
        HttpStatusCode.ServiceUnavailable => $"{action}失败（503）：服务繁忙或触发坚果云频率限制，请稍后再试",
        _ => $"{action}失败（HTTP {(int)code} {code}）",
    };
}
