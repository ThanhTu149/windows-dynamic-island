using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WindowsDynamicIsland.Services;

/// <summary>
/// Quick-ask Gemini client (REST, streaming via Server-Sent Events). No SDK, no extra processes.
/// The API key is encrypted with Windows DPAPI (CurrentUser) before being written to settings.json.
/// </summary>
public sealed class GeminiService : IDisposable
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    private const int MaxHistoryTurns = 6;

    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly List<(string Role, string Text)> _history = new();
    private string? _resolvedModel;
    private string _preferredModel = "";

    public bool HasHistory => _history.Count > 0;

    /// <summary>Clears the auto-discovered model when the user changes the model name in Settings.</summary>
    public void SetPreferredModel(string model)
    {
        model = (model ?? "").Trim();
        if (model != _preferredModel)
        {
            _preferredModel = model;
            _resolvedModel = null;
        }
    }

    public void ClearHistory() => _history.Clear();

    public static string Protect(string plain)
    {
        if (string.IsNullOrWhiteSpace(plain)) return "";
        byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain.Trim()), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(enc);
    }

    public static string Unprotect(string protectedB64)
    {
        if (string.IsNullOrWhiteSpace(protectedB64)) return "";
        try
        {
            byte[] dec = ProtectedData.Unprotect(Convert.FromBase64String(protectedB64), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec);
        }
        catch { return ""; }
    }

    /// <summary>
    /// Streams the answer. <paramref name="onDelta"/> receives text chunks as they arrive (background thread).
    /// Returns the full answer, or throws <see cref="InvalidOperationException"/> with a friendly Vietnamese message.
    /// </summary>
    public async Task<string> AskAsync(string apiKey, string model, string prompt, Action<string> onDelta, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Chưa có Gemini API key. Mở ⚙️ Cài đặt → mục AI để dán key (lấy miễn phí tại aistudio.google.com/apikey).");

        string useModel = _resolvedModel ?? (string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim());
        var body = BuildBody(prompt);

        var sb = new StringBuilder();
        bool usedFallback = false;
        HttpResponseMessage resp = await SendWithFallbackAsync(apiKey, useModel, body, ct, m => { useModel = m; usedFallback = true; });

        // Model name unknown/retired -> discover a current Flash model automatically and retry once
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            resp.Dispose();
            string? discovered = await DiscoverFlashModelAsync(apiKey, ct);
            if (discovered == null)
                throw new InvalidOperationException($"Không tìm thấy model \"{useModel}\". Kiểm tra tên model trong ⚙️ Cài đặt.");
            useModel = discovered;
            resp = await SendAsync(apiKey, useModel, body, ct);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                string err = await resp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException(FriendlyError((int)resp.StatusCode, err));
            }

            if (!usedFallback) _resolvedModel = useModel; // keep trying the preferred model next time
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string json = line[5..].Trim();
                if (json.Length == 0 || json == "[DONE]") continue;
                string delta = ExtractText(json);
                if (delta.Length == 0) continue;
                sb.Append(delta);
                onDelta(delta);
            }
        }

        string answer = sb.ToString().Trim();
        if (answer.Length == 0) throw new InvalidOperationException("Gemini không trả lời (có thể bị bộ lọc an toàn chặn). Thử hỏi lại cách khác nhé.");

        _history.Add(("user", prompt));
        _history.Add(("model", answer));
        while (_history.Count > MaxHistoryTurns * 2) _history.RemoveAt(0);
        return answer;
    }

    public const string DefaultModel = "gemini-4-hydrogen";
    private const string LiteModel = "gemini-flash-lite-latest";
    private const string FlashModel = "gemini-flash-latest";

    /// <summary>
    /// Sends to the preferred model; if it is overloaded (429/500/503) or does not answer within 20s,
    /// retries once on the lighter Flash-Lite model, which is usually instantly available.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithFallbackAsync(string apiKey, string model, string body,
        CancellationToken ct, Action<string> onFallback)
    {
        HttpResponseMessage? resp = null;
        try
        {
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(TimeSpan.FromSeconds(20));
            resp = await SendAsync(apiKey, model, body, headerCts.Token);
            int code = (int)resp.StatusCode;
            if (code != 429 && code != 500 && code != 503) return resp;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { }

        string fallback = model.Equals(LiteModel, StringComparison.OrdinalIgnoreCase) ? FlashModel : LiteModel;
        resp?.Dispose();
        onFallback(fallback);
        return await SendAsync(apiKey, fallback, body, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(string apiKey, string model, string body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-goog-api-key", apiKey.Trim());
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private string BuildBody(string prompt)
    {
        var contents = new JsonArray();
        foreach (var (role, text) in _history)
            contents.Add(new JsonObject { ["role"] = role, ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) });
        contents.Add(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt }) });

        var root = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject
                {
                    ["text"] = "Bạn là trợ lý nhanh hiển thị trong một ô nhỏ trên Dynamic Island của Windows. " +
                               "Trả lời ngắn gọn, đúng trọng tâm, mặc định bằng tiếng Việt trừ khi người dùng dùng ngôn ngữ khác. " +
                               "Hạn chế markdown phức tạp; dùng gạch đầu dòng đơn giản khi cần."
                })
            },
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = 1024 }
        };
        return root.ToJsonString();
    }

    private async Task<string?> DiscoverFlashModelAsync(string apiKey, CancellationToken ct)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/models?pageSize=200");
            req.Headers.Add("x-goog-api-key", apiKey.Trim());
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var candidates = new List<string>();
            foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
            {
                string name = m.GetProperty("name").GetString() ?? "";
                bool canGenerate = m.TryGetProperty("supportedGenerationMethods", out var methods)
                                   && methods.EnumerateArray().Any(x => x.GetString() == "generateContent");
                if (canGenerate && name.Contains("flash", StringComparison.OrdinalIgnoreCase)
                    && !name.Contains("image", StringComparison.OrdinalIgnoreCase)
                    && !name.Contains("tts", StringComparison.OrdinalIgnoreCase)
                    && !name.Contains("live", StringComparison.OrdinalIgnoreCase))
                    candidates.Add(name.Replace("models/", ""));
            }
            return candidates.FirstOrDefault(n => n.Contains("latest")) ?? candidates.LastOrDefault();
        }
        catch { return null; }
    }

    private static string ExtractText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out var cands)) return "";
            var sb = new StringBuilder();
            foreach (var cand in cands.EnumerateArray())
            {
                if (!cand.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts)) continue;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True) continue;
                    if (part.TryGetProperty("text", out var t)) sb.Append(t.GetString());
                }
                break;
            }
            return sb.ToString();
        }
        catch { return ""; }
    }

    private static string FriendlyError(int status, string body)
    {
        string msg = "";
        try
        {
            using var doc = JsonDocument.Parse(body.TrimStart('[').TrimEnd(']'));
            msg = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
        }
        catch { }
        return status switch
        {
            400 when msg.Contains("API key", StringComparison.OrdinalIgnoreCase) => "API key không hợp lệ. Kiểm tra lại key trong ⚙️ Cài đặt.",
            401 or 403 => "API key không có quyền dùng Gemini (hoặc sai key).",
            429 => "Đã hết lượt miễn phí tạm thời (429). Đợi một lát rồi hỏi lại nhé.",
            >= 500 => "Máy chủ Gemini đang bận, thử lại sau ít giây.",
            _ => $"Lỗi Gemini ({status}): {msg}"
        };
    }

    public void Dispose() => _http.Dispose();
}
