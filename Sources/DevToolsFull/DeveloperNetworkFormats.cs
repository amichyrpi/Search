using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public static class DeveloperRequestCopy
{
    private static bool Supported(DeveloperNetworkRequest request) =>
        request.Address?.Scheme is "http" or "https" or "ws" or "wss" or "file" or "data" or "about" or "javascript";

    public static string Headers(DeveloperNetworkRequest request, bool response)
    {
        var line = response ? $"HTTP/1.1 {request.Status ?? 0}" + (string.IsNullOrEmpty(request.StatusText) ? "" : " " + request.StatusText)
            : $"{request.Method} {request.Address?.PathAndQuery ?? request.Url} HTTP/1.1";
        return line + "\r\n" + string.Concat((response ? request.ResponseHeaders : request.RequestHeaders)
            .Select(h => h.Name + ": " + h.Value + "\r\n"));
    }

    public static string Curl(DeveloperNetworkRequest request)
    {
        if (!Supported(request)) return "# Unsupported URL scheme";
        static string Escape(string text)
        {
            if (!text.Any(c => char.IsControl(c) || c is '\'' or '!')) return "'" + text + "'";
            var output = new StringBuilder("$'");
            foreach (var c in text)
                output.Append(c switch
                {
                    '\\' => "\\\\", '\'' => "\\'", '\n' => "\\n", '\r' => "\\r",
                    _ when char.IsControl(c) || c == '!' => $"\\u{(int)c:x4}", _ => c.ToString()
                });
            return output.Append('\'').ToString();
        }
        var url = Escape(request.Url);
        foreach (var c in "[]{}") url = url.Replace(c.ToString(), "\\" + c);
        var parts = new List<string> { "--url " + url };
        var body = request.ImportedPostData;
        if (request.Method != (body == null ? "GET" : "POST")) parts.Add("-X " + Escape(request.Method));
        foreach (var h in request.RequestHeaders)
        {
            var name = h.Name.TrimStart(':');
            var key = name.ToLowerInvariant();
            if (key is "accept-encoding" or "host" or "method" or "path" or "scheme" or "version" or "authority" or "protocol" ||
                body != null && key == "content-length") continue;
            parts.Add(key == "cookie" && h.Value.Contains('=') ? "-b " + Escape(h.Value) :
                "-H " + Escape(name + (string.IsNullOrWhiteSpace(h.Value) ? ";" : ": " + h.Value)));
        }
        if (body != null) parts.Add("--data-raw " + Escape(body));
        return "curl " + string.Join(parts.Count >= 3 ? " \\\n  " : " ", parts);
    }

    public static string PowerShell(DeveloperNetworkRequest request)
    {
        if (!Supported(request)) return "# Unsupported URL scheme";
        static string Escape(string text)
        {
            var output = new StringBuilder("\"");
            foreach (var c in text)
            {
                if (c is < ' ' or > '~') output.Append("$([char]").Append((int)c).Append(')');
                else
                {
                    if (c is '$' or '"' or '\x60') output.Append('\x60');
                    output.Append(c);
                }
            }
            return output.Append('"').ToString();
        }
        var arguments = new List<string> { "-Uri " + Escape(request.Url) };
        if (request.Method != "GET") arguments.Add("-Method " + Escape(request.Method));
        var setup = new List<string>();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.RequestHeaders)
        {
            switch (header.Name.ToLowerInvariant())
            {
                case "user-agent": setup.Add("$session.UserAgent = " + Escape(header.Value)); break;
                case "content-type": arguments.Add("-ContentType " + Escape(header.Value)); break;
                case "host" or "connection" or "proxy-connection" or "content-length" or "expect" or "range" or "cookie": break;
                default:
                    if (!header.Name.Contains(':')) headers[header.Name] = header.Value;
                    break;
            }
        }
        foreach (var cookie in DeveloperNetworkCookie.ForRequest(request).DistinctBy(cookie => (cookie.Name, cookie.Value)))
            setup.Add("$session.Cookies.Add((New-Object System.Net.Cookie(" + Escape(cookie.Name) + ", " + Escape(cookie.Value) +
                ", \"/\", " + Escape(request.Address!.Host) + ")))");
        if (setup.Count > 0) arguments.Add("-WebSession $session");
        if (headers.Count > 0) arguments.Add("-Headers @{\n" + string.Join("\n  ", headers.Select(h => Escape(h.Key) + "=" + Escape(h.Value))) + "\n}");
        if (request.ImportedPostData is string body) arguments.Add("-Body " +
            (body.Any(c => c is < ' ' or > '~') ? "([System.Text.Encoding]::UTF8.GetBytes(" + Escape(body) + "))" : Escape(body)));
        var prefix = setup.Count == 0 ? "" : "$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession\n" +
            string.Join('\n', setup) + "\n";
        return prefix + "Invoke-WebRequest -UseBasicParsing " + string.Join(arguments.Count >= 3 ? " \x60\n" : " ", arguments);
    }

    public static bool Forbidden(string name, string value)
    {
        name = name.ToLowerInvariant();
        if (name.StartsWith("sec-", StringComparison.Ordinal) || name.StartsWith("proxy-", StringComparison.Ordinal) ||
            name is "accept-charset" or "accept-encoding" or "access-control-request-headers" or "access-control-request-method" or
                "connection" or "content-length" or "cookie" or "cookie2" or "date" or "dnt" or "expect" or "host" or
                "keep-alive" or "origin" or "referer" or "set-cookie" or "te" or "trailer" or "transfer-encoding" or "upgrade" or "via")
            return true;
        return name is "x-http-method" or "x-http-method-override" or "x-method-override" &&
            value.Split(',').Any(v => v.Trim().ToUpperInvariant() is "CONNECT" or "TRACE" or "TRACK");
    }

    public static string Fetch(DeveloperNetworkRequest request, bool node = false)
    {
        if (!Supported(request)) return "// Unsupported URL scheme";
        var headers = request.RequestHeaders.Where(h => !h.Name.Contains(':') &&
                h.Name.ToLowerInvariant() is not ("user-agent" or "method" or "path" or "scheme" or "version") && !Forbidden(h.Name, h.Value))
            .GroupBy(h => h.Name.ToLowerInvariant()).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(h => h.Value)));
        string? Value(string name) => request.RequestHeaders.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
        var cookie = Value("cookie");
        var referer = Value("referer");
        if (node && cookie != null) headers["cookie"] = cookie;
        if (node && referer != null) headers["Referer"] = referer;
        var options = new Dictionary<string, object?>();
        if (headers.Count > 0) options["headers"] = headers;
        if (!node && referer != null) options["referrer"] = referer;
        options["body"] = request.ImportedPostData;
        options["method"] = request.Method;
        if (!node)
        {
            options["mode"] = "cors";
            options["credentials"] = cookie != null || Value("authorization") != null ? "include" : "omit";
        }
        return "fetch(" + JsonSerializer.Serialize(request.Url) + ", " +
            JsonSerializer.Serialize(options, new JsonSerializerOptions { WriteIndented = true }) + ");";
    }
}

public static class DeveloperHar
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // The default export is metadata only. URLs and non-authentication headers may still identify a session.
    public static byte[] Export(IEnumerable<DeveloperNetworkRequest> requests, bool sensitive = false)
    {
        var messageBytesRemaining = 4 * 1024 * 1024;
        var entries = requests.Select(Entry);
        return JsonSerializer.SerializeToUtf8Bytes(new { log = new { version = "1.2", creator = new { name = "Search", version = WhatsNew.AppVersion }, entries } }, Options);

        IEnumerable<DeveloperNetworkHeader> Headers(IEnumerable<DeveloperNetworkHeader> headers) =>
            sensitive ? headers : headers.Where(h => h.Name.ToLowerInvariant() is not ("cookie" or "set-cookie" or "authorization" or "proxy-authorization"));

        List<object>? Frames(DeveloperNetworkRequest row)
        {
            if (!sensitive || messageBytesRemaining <= 0) return null;
            var frames = new List<object>();
            foreach (var frame in row.Messages.Items.Take(200))
            {
                if (frame.Kind == DeveloperMessageKind.Error) continue;
                messageBytesRemaining -= Encoding.UTF8.GetByteCount(frame.Data);
                if (messageBytesRemaining < 0) break;
                frames.Add(new
                {
                    type = frame.Kind == DeveloperMessageKind.Sent ? "send" : "receive", time = frame.Time ?? 0,
                    opcode = frame.Opcode, frame.Data, frame.EventName, frame.EventId
                });
            }
            return frames.Count == 0 ? null : frames;
        }

        object Entry(DeveloperNetworkRequest row)
        {
            var segments = DeveloperNetworkTiming.Segments(row).ToArray();
            double Phase(NetworkPhase phase) => segments.Where(s => s.Phase == phase).Sum(s => (s.End - s.Start) * 1000);
            var timestamp = row.WallTime is >= -62135596800 and < 253402300799 and double seconds
                ? DateTimeOffset.UnixEpoch.AddSeconds(seconds) : DateTimeOffset.UnixEpoch;
            var query = (row.Address?.Query.TrimStart('?') ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Split('=', 2)).Select(p => new { name = Uri.UnescapeDataString(p[0]), value = p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "" });
            var body = sensitive ? row.ImportedBody : null;
            var post = sensitive ? row.ImportedPostData : null;
            var httpVersion = row.Protocol ?? "";
            return new
            {
                startedDateTime = timestamp.ToString("O", CultureInfo.InvariantCulture), time = row.Duration ?? 0,
                request = new
                {
                    row.Method, row.Url, httpVersion, headers = Headers(row.RequestHeaders), queryString = query,
                    cookies = sensitive ? DeveloperNetworkCookie.ForRequest(row).DistinctBy(c => (c.Name, c.Value)).Select(c => new { c.Name, c.Value }) : [],
                    headersSize = -1, bodySize = post == null ? 0 : Encoding.UTF8.GetByteCount(post),
                    postData = post == null ? null : new { text = post, mimeType = row.RequestHeaders.FirstOrDefault(h =>
                        h.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase))?.Value ?? "" }
                },
                response = new
                {
                    status = row.Status ?? 0, statusText = row.StatusText ?? "", httpVersion, headers = Headers(row.ResponseHeaders),
                    cookies = Array.Empty<object>(), headersSize = -1, bodySize = -1, _transferSize = row.Bytes, _error = row.Failure,
                    redirectURL = row.ResponseHeaders.FirstOrDefault(h => h.Name.Equals("location", StringComparison.OrdinalIgnoreCase))?.Value ?? "",
                    content = new
                    {
                        size = body?.Length ?? 0, mimeType = row.MimeType ?? "x-unknown",
                        text = body?.Format(body.Encoded ? DeveloperBinaryMode.Base64 : DeveloperBinaryMode.Utf8),
                        encoding = body?.Encoded == true ? "base64" : null
                    }
                },
                timings = new { blocked = Phase(NetworkPhase.BeforeSend), dns = -1, ssl = -1, connect = -1, send = 0,
                    wait = Phase(NetworkPhase.Waiting), receive = Phase(NetworkPhase.Receiving) },
                cache = new { }, _resourceType = row.Type.ToLowerInvariant(), serverIPAddress = row.RemoteAddress,
                _priority = row.Priority, _fetchType = row.Cached ? "cache" : null,
                _webSocketMessages = row.Type == "WebSocket" ? Frames(row) : null,
                _eventSourceMessages = row.IsEventSource ? Frames(row) : null
            };
        }
    }

    public static IReadOnlyList<DeveloperNetworkRequest> Import(ReadOnlyMemory<byte> data)
    {
        using var root = JsonDocument.Parse(data);
        var entries = root.RootElement.Field("log").Field("entries");
        if (entries.ValueKind != JsonValueKind.Array) throw new InvalidDataException("This file has no HAR entries.");
        var requests = new List<DeveloperNetworkRequest>();
        var messageBudget = new DeveloperNetworkMessages.Budget();
        foreach (var entry in entries.EnumerateArray())
        {
            var request = entry.Field("request");
            if (request.Text("url") is not { Length: > 0 } url) continue;
            var postData = request.Field("postData");
            var response = entry.Field("response");
            var content = response.Field("content");
            var mime = content.Text("mimeType")?.Split(';')[0];
            var started = DateTimeOffset.TryParse(entry.Text("startedDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? (date - DateTimeOffset.UnixEpoch).TotalSeconds : 0;
            var status = response.Integer("status");
            var transfer = response.Number("_transferSize") ?? response.Number("bodySize") + Math.Max(0, response.Number("headersSize") ?? 0);
            var row = new DeveloperNetworkRequest(requests.Count + 1, url, request.Text("method") ?? "GET", started)
            {
                WallTime = started, Ended = started + Math.Max(0, entry.Number("time") ?? 0) / 1000,
                RequestHeaders = Headers(request), ResponseHeaders = Headers(response),
                ImportedPostData = postData.Text("text"), ImportedContentType = postData.Text("mimeType"),
                ImportedFields = postData.Field("params") is { ValueKind: JsonValueKind.Array } fields ?
                    fields.EnumerateArray().Where(field => field.Text("name") != null).Select(field =>
                        new DeveloperFormField(field.Text("name")!, field.Text("fileName") == null ? field.Text("value") ?? "" : "",
                            field.Text("fileName"), field.Text("contentType"))).ToArray() : [],
                ResponseStatus = status > 0 ? status : null,
                ResponseStatusText = response.Text("statusText"), MimeType = mime,
                Failure = response.Text("_error") is { Length: > 0 } failure ? failure : status is null or 0 ? "Failed" : null,
                Cached = entry.Text("_fetchType")?.Contains("cache", StringComparison.OrdinalIgnoreCase) == true,
                Protocol = response.Text("httpVersion"), RemoteAddress = entry.Text("serverIPAddress"),
                Priority = entry.Text("_priority"), Bytes = transfer >= 0 ? transfer : null,
                Type = Type(entry.Text("_resourceType"), mime)
            };
            if (content.Text("text") is string text)
                row.ImportedBody = new DeveloperNetworkBody(text, content.Text("encoding") == "base64");
            var timings = entry.Field("timings");
            if (timings.Number("wait") is >= 0 and double wait)
            {
                var sent = new[] { "blocked", "dns", "connect", "send" }.Sum(key => Math.Max(0, timings.Number(key) ?? 0));
                if (double.IsFinite(sent + wait))
                {
                    row.Timing = new(started, null, null, null, null, null, null, sent, null, sent + wait);
                    row.Received = row.Timing.Received;
                }
            }
            if (entry.Field("_webSocketMessages").ValueKind == JsonValueKind.Array) row.Type = "WebSocket";
            else if (entry.Field("_eventSourceMessages").ValueKind == JsonValueKind.Array) row.Type = "EventSource";
            row.Messages.ReadHar(entry, messageBudget);
            requests.Add(row);
        }
        return requests;

        static DeveloperNetworkHeader[] Headers(JsonElement part) =>
            part.Field("headers") is { ValueKind: JsonValueKind.Array } headers ? headers.EnumerateArray()
                .Where(h => h.Text("name") != null && h.Text("value") != null)
                .Select(h => new DeveloperNetworkHeader(h.Text("name")!, h.Text("value")!)).ToArray() : [];

        static string Type(string? type, string? mime)
        {
            if (!string.IsNullOrEmpty(type)) return type.ToLowerInvariant() switch
            {
                "xhr" => "XHR", "websocket" => "WebSocket", "eventsource" => "EventSource", "stylesheet" => "StyleSheet",
                _ => char.ToUpperInvariant(type[0]) + type[1..]
            };
            var value = mime?.ToLowerInvariant() ?? "";
            if (value.Contains("html")) return "Document";
            if (value.Contains("css")) return "StyleSheet";
            if (value.Contains("javascript") || value.Contains("ecmascript")) return "Script";
            if (value.StartsWith("image/")) return "Image";
            if (value.StartsWith("font/") || value.Contains("woff")) return "Font";
            if (value.StartsWith("video/") || value.StartsWith("audio/")) return "Media";
            return value.Contains("json") || value.Contains("xml") ? "Fetch" : "Other";
        }
    }
}
