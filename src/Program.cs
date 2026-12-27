using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AnomicVhsTape;

// ───────────────────────── Errors ─────────────────────────

class AppError : Exception
{
    public AppError(string message) : base(message) { }
}

class RobloxError : AppError
{
    public RobloxError(string message) : base(message) { }
}

class NetworkError : RobloxError
{
    public NetworkError(string message) : base(message) { }
}

class HttpError : RobloxError
{
    public int Status { get; }
    public string? Csrf { get; }
    readonly int? retryAfter;
    public bool ConfirmedRestriction { get; set; }

    public HttpError(int status, System.Net.Http.Headers.HttpResponseHeaders headers) : base($"Roblox HTTP {status}")
    {
        Status = status;
        if (headers.TryGetValues("x-csrf-token", out var values)) Csrf = values.FirstOrDefault();
        var delta = headers.RetryAfter?.Delta;
        if (delta.HasValue) retryAfter = (int)Math.Clamp(Math.Ceiling(delta.Value.TotalSeconds), 1, int.MaxValue);
        else if (headers.RetryAfter?.Date is { } date)
            retryAfter = (int)Math.Clamp(Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds), 1, int.MaxValue);
    }

    public int RetryAfterSeconds(int fallback) => retryAfter.HasValue ? Math.Max(1, retryAfter.Value) : fallback;
}

sealed record EventInfo(string Profile, string Endpoint, string Kind, string Message, int Count, bool Active, DateTimeOffset Last, DateTimeOffset? RetryAt);

sealed class OperationEvents
{
    readonly object gate = new();
    readonly Dictionary<(string, string, string), EventInfo> map = new();
    // Shared cooldown by API host. Unknown rate-limit scope is treated conservatively.
    readonly Dictionary<string, DateTimeOffset> cooldown = new(StringComparer.OrdinalIgnoreCase);
    public void Note(string profile, string endpoint, string kind, string message, DateTimeOffset? retry = null)
    {
        lock (gate)
        {
            var key = (profile, endpoint, kind);
            map.TryGetValue(key, out var old);
            map[key] = new EventInfo(profile, endpoint, kind, message, (old?.Count ?? 0) + 1, true, DateTimeOffset.UtcNow, retry);
            if (Console.IsOutputRedirected && (old == null || !old.Active || old.Message != message))
                Console.WriteLine($"[event] {profile}: {message}");
        }
    }
    public void Recover(string profile, string endpoint, string kind)
    {
        lock (gate)
        {
            var key = (profile, endpoint, kind);
            if (kind == "Rate limit" && cooldown.TryGetValue(endpoint, out var until) && until > DateTimeOffset.UtcNow) return;
            if (map.TryGetValue(key, out var old) && old.Active)
            {
                map[key] = old with { Active = false, RetryAt = null, Last = DateTimeOffset.UtcNow };
                if (Console.IsOutputRedirected) Console.WriteLine($"[event] {profile}: {kind} recovered ({old.Count} occurrence(s))");
            }
        }
    }
    public void Pause(string profile, string endpoint, int seconds)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(seconds);
        lock (gate)
        {
            if (!cooldown.TryGetValue(endpoint, out var old) || old < until) cooldown[endpoint] = until;
            else until = old;
        }
        Note(profile, endpoint, "Rate limit", "Rate limited (HTTP 429)", until);
    }
    public async Task Wait(string endpoint, CancellationToken token)
    {
        while (true)
        {
            TimeSpan delay;
            lock (gate) delay = cooldown.TryGetValue(endpoint, out var until) ? until - DateTimeOffset.UtcNow : TimeSpan.Zero;
            if (delay <= TimeSpan.Zero) return;
            if (delay > TimeSpan.FromSeconds(180)) throw new AppError("Server rate-limit cooldown exceeds the retry window; try again later.");
            await Task.Delay(delay > TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delay, token);
        }
    }
    public EventInfo[] Snapshot() { lock (gate) return map.Values.OrderByDescending(e => e.Active && (e.Kind == "Account" || e.Kind == "Unavailable")).ThenByDescending(e => e.Active).ThenByDescending(e => e.Last).ToArray(); }
    public string? State(string profile)
    {
        var events = Snapshot().Where(e => e.Profile == profile && e.Active).ToArray();
        var stopped = events.LastOrDefault(e => e.Kind == "Account" || e.Kind == "Unavailable");
        if (stopped != null) return "stopped";
        var rate = events.Where(e => e.RetryAt.HasValue).OrderByDescending(e => e.RetryAt).FirstOrDefault();
        if (rate?.RetryAt is { } until && until > DateTimeOffset.UtcNow)
            return "retry in " + Ui.Duration(until - DateTimeOffset.UtcNow);
        return events.Any(e => e.Kind == "Network" || e.Kind == "Server") ? "retrying" : null;
    }
    public string Describe(EventInfo info)
    {
        string when = info.Active && info.RetryAt is { } time && time > DateTimeOffset.UtcNow
            ? "; retry in " + Ui.Duration(time - DateTimeOffset.UtcNow) : "";
        return $"{info.Profile}: {(info.Active ? info.Message : info.Kind + " recovered")}{when} ({info.Count} occurrence(s), last {info.Last.ToLocalTime():HH:mm:ss}) [{info.Endpoint}]";
    }
    public void Summary(string prefix)
    {
        var items = Snapshot(); if (items.Length == 0) return;
        Console.WriteLine($"[{prefix}] Events:");
        foreach (var item in items) Ui.Write(new UiRow(new UiPiece("  " + Describe(item), item.Active ? ConsoleColor.Yellow : ConsoleColor.Green)));
    }
}

class FrameEntry
{
    public string Sha256 { get; set; } = "";
    public bool Submitting { get; set; }
    public string? Operation { get; set; }
    public string? DecalId { get; set; }
    public string? ImageId { get; set; }
    public string? UserId { get; set; }           // account that submitted this frame
    public bool? Moderated { get; set; }          // latest moderation verdict
}

class VhsState
{
    public int Version { get; set; } = 1;
    public string Source { get; set; } = "";      // "absolutePath|length|lastWriteTicks"
    public string Fps { get; set; } = "";
    public int Count { get; set; }
    public int? RequestedCount { get; set; } // 0 means no frame limit; null is legacy state
    public bool SampleThroughout { get; set; } // count alone samples the complete source
    public string? UserId { get; set; }
    public bool Completed { get; set; }
    public Dictionary<int, FrameEntry> Frames { get; set; } = new();
}

// Tape state schema. Regular and grid jobs share a file, but never share frame state.
sealed class TapeState
{
    public int Version { get; set; } = 2;
    public VhsState? Regular { get; set; }
    public GridState? Grid { get; set; }
    public List<string> PendingDelete { get; set; } = new();
}

sealed class GridState
{
    public int Columns { get; set; }
    public int Rows { get; set; }
    public Dictionary<string, VhsState> Tiles { get; set; } = new();
}

sealed record Target(string Label, string Folder, string IdsFile, VhsState State, int Column = 0, int Row = 0)
{
    public bool IsGrid => Column > 0;
    public string FileName(int n) => IsGrid ? $"frame-{n}-tile-{Column}-{Row}.png" : $"frame-{n}.png";
}

sealed class Tape
{
    public string Root { get; }
    public string Name => Path.GetFileName(Root);
    public string Assets => Path.Combine(Root, "assets");
    public string Frames => Path.Combine(Root, "frames");
    public string GridFrames => Path.Combine(Root, "frames-grid");
    public string GridIds => Path.Combine(Root, "vhs-tape-grid");
    public string Ids => Path.Combine(Root, "vhs-tape.txt");
    public string StatePath => Path.Combine(Root, "vhs-tape.json");
    public TapeState State { get; private set; } = new();

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    Tape(string root) { Root = root; }
    public static Tape Current()
    {
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Directory.GetCurrentDirectory()));
        var tapes = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Program.AppDir, "tapes")));
        if (!string.Equals(Path.GetDirectoryName(current), tapes, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new AppError($"Select a tape directory first: cd \"{tapes}\\Your Tape\".");
        return new Tape(current);
    }

    public FileStream Lock()
    {
        FileStream stream;
        try { stream = new FileStream(Path.Combine(Root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new AppError("Tape is locked or unavailable: " + e.Message); }
        try
        {
            if (File.Exists(StatePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(StatePath));
                if (!doc.RootElement.TryGetProperty("version", out var version) || version.GetInt32() != 2)
                    throw new AppError("Legacy tape metadata detected. Back up this tape and regenerate with the new version in a fresh tape directory.");
                State = JsonSerializer.Deserialize<TapeState>(doc.RootElement.GetRawText(), JsonOptions)
                    ?? throw new AppError("Invalid tape metadata.");
            }
            if (State.PendingDelete.Count > 0) FinishDeletion();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public void Save() => Program.AtomicWrite(StatePath, JsonSerializer.Serialize(State, JsonOptions) + "\n");

    public static string Identify(string path)
    {
        var f = new FileInfo(path);
        return $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
    }

    public Target Regular() => new("regular", Frames, Ids,
        State.Regular ?? throw new AppError("No regular frames. Run frames first."));

    public IEnumerable<Target> GridTargets()
    {
        var grid = State.Grid ?? throw new AppError("No grid frames. Run frames --grid first.");
        for (int row = 1; row <= grid.Rows; row++)
        for (int col = 1; col <= grid.Columns; col++)
        {
            var key = $"{col}-{row}";
            if (!grid.Tiles.TryGetValue(key, out var state)) throw new AppError("Missing grid tile state: " + key);
            yield return new Target("tile-" + key, GridFrames, Path.Combine(GridIds, $"vhs-tape-grid-{key}.txt"), state, col, row);
        }
    }

    public IEnumerable<Target> AllTargets()
    {
        if (State.Regular != null) yield return Regular();
        if (State.Grid != null)
            foreach (var target in GridTargets()) yield return target;
    }

    // Finalize a journaled moderation deletion before any command can reuse removed PNGs.
    public void FinishDeletion()
    {
        foreach (var relative in State.PendingDelete)
        {
            if (!Regex.IsMatch(relative, @"\A(?:frames/frame-[1-9][0-9]*|frames-grid/frame-[1-9][0-9]*-tile-[1-9][0-9]*-[1-9][0-9]*)\.png\z"))
                throw new AppError("Invalid pending deletion entry.");
            File.Delete(Path.Combine(Root, relative));
        }
        foreach (var target in AllTargets()) Program.Export(target);
        State.PendingDelete.Clear();
        Save();
    }
}

sealed class RobloxClient : IDisposable
{
    const string Assets = "https://apis.roblox.com/assets/user-auth/v1";
    const string Delivery = "https://assetdelivery.roblox.com/v2/assetId";

    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };
    readonly string cookie;
    readonly CancellationToken cancellation;
    volatile string? csrf;
    readonly OperationEvents events;
    readonly string profile;
    public string Profile => profile;
    public string Username { get; set; } = "";
    volatile bool disabled;
    public bool Disabled => disabled;
    public OperationEvents Events => events;
    public void Disable(string message)
    {
        if (Disabled) return;
        disabled = true;
        events.Note(profile, "account", "Account", message);
    }

    public RobloxClient(string cookieValue, CancellationToken cancellation, OperationEvents? events = null, string profile = "profile")
    {
        this.cancellation = cancellation;
        this.events = events ?? new OperationEvents();
        this.profile = profile;
        var raw = cookieValue.Trim().TrimStart('\uFEFF');
        var value = raw.StartsWith(".ROBLOSECURITY=", StringComparison.Ordinal) ? raw[".ROBLOSECURITY=".Length..] : raw;
        if (value.Length == 0 || value.Any(c => c < 33 || c > 126 || c == ';'))
            throw new RobloxError("Enter one valid .ROBLOSECURITY cookie value.");
        cookie = ".ROBLOSECURITY=" + value;
    }

    public void Dispose() => http.Dispose();

    async Task<byte[]> Send(Func<HttpRequestMessage> make, bool authenticated = true, CancellationToken? requestToken = null,
        Action<HttpResponseMessage>? observeResponse = null)
    {
        var token = requestToken ?? cancellation;
        using var req = make();
        var endpoint = req.RequestUri?.Host ?? "Roblox";
        await events.Wait(endpoint, token);
        if (Disabled) throw new AppError("Profile is unavailable for this operation.");
        if (authenticated)
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (csrf != null && req.Method != HttpMethod.Get)
                req.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrf);
        }
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, token); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            events.Note(profile, endpoint, "Network", "Network request failed or timed out");
            throw new NetworkError(e is OperationCanceledException
                ? "Request timed out after 25 seconds."
                : "Network request failed (" + (e as HttpRequestException)?.HttpRequestError + ").");
        }
        using (resp)
        {
            observeResponse?.Invoke(resp);
            if (!resp.IsSuccessStatusCode)
            {
                var error = new HttpError((int)resp.StatusCode, resp.Headers);
                if (error.Csrf != null) csrf = error.Csrf;
                if (error.Status == 429) events.Pause(profile, endpoint, error.RetryAfterSeconds(3));
                else if (error.Status >= 500) events.Note(profile, endpoint, "Server", $"Roblox HTTP {error.Status}");
                else if (authenticated && error.Status == 401) Disable("Authentication rejected (HTTP 401)");
                else if (authenticated && error.Status == 403 && error.Csrf == null)
                {
                    // Do not infer a ban from a bare 403 or an asset moderation response.
                    // The response body is used only for a conservative explicit restriction test.
                    try
                    {
                        var body = await resp.Content.ReadAsStringAsync(token);
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array)
                            foreach (var item in errs.EnumerateArray())
                            {
                                var message = item.TryGetProperty("message", out var m) ? m.ToString() : "";
                                if (message.Contains("account is banned", StringComparison.OrdinalIgnoreCase)
                                    || message.Contains("account has been banned", StringComparison.OrdinalIgnoreCase)
                                    || message.Contains("account is moderated", StringComparison.OrdinalIgnoreCase)
                                    || message.Contains("account is suspended", StringComparison.OrdinalIgnoreCase)
                                    || message.Contains("user is moderated", StringComparison.OrdinalIgnoreCase)
                                    || message.Contains("user is banned", StringComparison.OrdinalIgnoreCase)
                                    || message.Contains("user is suspended", StringComparison.OrdinalIgnoreCase))
                                { error.ConfirmedRestriction = true; Disable("Account restriction confirmed by Roblox"); break; }
                            }
                    }
                    catch (JsonException) { }
                    catch (HttpRequestException) { }
                }
                throw error;
            }
            try
            {
                var body = await resp.Content.ReadAsByteArrayAsync(token);
                events.Recover(profile, endpoint, "Network");
                events.Recover(profile, endpoint, "Server");
                events.Recover(profile, endpoint, "Rate limit");
                return body;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
            {
                token.ThrowIfCancellationRequested();
                events.Note(profile, endpoint, "Network", "Response body could not be read");
                throw new NetworkError("Failed to read the response body (" + e.GetType().Name + ").");
            }
        }
    }

    public async Task<JsonElement> GetJson(string url, CancellationToken? requestToken = null, bool retry = false, bool authenticated = true)
    {
        var token = requestToken ?? cancellation;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var body = await Send(() => new HttpRequestMessage(HttpMethod.Get, url), authenticated: authenticated, requestToken: token);
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
            catch (HttpError e) when (retry && attempt < 3 && (e.Status is 408 or 429 or 500 or 502 or 503 or 504))
            {
                int delay = e.RetryAfterSeconds(Backoff(attempt));
                if (delay > 180) throw;
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
            }
            catch (NetworkError) when (retry && attempt < 3)
            { await Task.Delay(TimeSpan.FromSeconds(Backoff(attempt)), token); }
        }
    }

    static int Backoff(int attempt) => Math.Min(30, (1 << Math.Min(attempt + 1, 4)) + Random.Shared.Next(1, 3));

    public async Task<(string UserId, string Username)> AuthenticatedUser()
    {
        var json = await GetJson("https://users.roblox.com/v1/users/authenticated", retry: true);
        var id = NumericId(json.TryGetProperty("id", out var value) ? value.ToString() : "");
        var name = json.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) throw new RobloxError("Roblox did not return a valid username.");
        return (id, name);
    }

    public async Task<string> Submit(string userId, string fileName, byte[] data)
    {
        var metadata = JsonSerializer.Serialize(new
        {
            assetType = "Decal",
            displayName = fileName,
            description = "",
            creationContext = new { creator = new { userId = long.Parse(userId) }, expectedPrice = 0 },
            expectedPrice = 0,
        });

        HttpRequestMessage Build()
        {
            var form = new MultipartFormDataContent(Guid.NewGuid().ToString("N"));
            form.Add(new StringContent(metadata, Encoding.UTF8, "application/json"), "request");
            var file = new ByteArrayContent(data);
            file.Headers.ContentType = new("image/png");
            form.Add(file, "fileContent", fileName);
            return new HttpRequestMessage(HttpMethod.Post, $"{Assets}/assets") { Content = form };
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var body = await Send(Build);
                using var doc = JsonDocument.Parse(body);
                return OperationId(doc.RootElement);
            }
            catch (HttpError e) when (e.Status == 403 && e.Csrf != null && attempt < 3)
            {
                // Send() already stored the fresh token; just retry.
            }
            catch (HttpError e) when (e.Status == 429 && attempt < 3)
            {
                int delay = e.RetryAfterSeconds(Backoff(attempt));
                if (delay > 180) throw;
                await Task.Delay(TimeSpan.FromSeconds(delay), cancellation);
            }
        }
    }

    public async Task<(string Id, string Type)> WaitForAsset(string operation, int timeout)
    {
        var raw = await Poll(async token =>
        {
            var result = await GetJson($"{Assets}/operations/{operation}", token);
            if (!(result.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)) return null;
            if (result.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object
                && response.TryGetProperty("assetId", out _))
                return response.GetRawText();
            var code = "unknown";
            if (result.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var c))
                code = c.ToString();
            throw new RobloxError($"Roblox upload operation {operation} failed (code {code}).");
        }, timeout, "upload operation");

        using var doc = JsonDocument.Parse(raw);
        var asset = doc.RootElement;
        var id = NumericId(asset.GetProperty("assetId").ToString());
        var type = asset.TryGetProperty("assetType", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

        // A Decal submission can return an Image directly. Never infer the asset type from the request.
        if (type is not ("Image" or "Decal"))
            throw new RobloxError($"Upload operation {operation} returned asset {id} with unexpected asset type '{type ?? "(missing)"}'.");
        return (id, type);
    }

    public async Task<string> WaitForImage(string decal, int timeout)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        var token = deadline.Token;
        var stage = "asset delivery";
        var lastResult = "No response received.";
        var attempts = 0;
        var responseDetails = "";
        var requestId = "unknown";

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                attempts++;
                stage = "asset delivery";
                responseDetails = "";
                double delay = 2;
                try
                {
                    var result = await GetJson($"{Delivery}/{decal}", token);
                    if (result.ValueKind == JsonValueKind.Object
                        && result.TryGetProperty("requestId", out var requestIdValue))
                        requestId = requestIdValue.ToString();
                    var reason = "Response did not contain a locations array.";
                    if (result.ValueKind == JsonValueKind.Object
                        && result.TryGetProperty("locations", out var locations)
                        && locations.ValueKind == JsonValueKind.Array)
                    {
                        reason = locations.GetArrayLength() == 0
                            ? "Roblox returned an empty locations array."
                            : "Roblox returned no usable HTTPS asset URL.";
                        foreach (var entry in locations.EnumerateArray())
                        {
                            if (entry.ValueKind != JsonValueKind.Object
                                || !entry.TryGetProperty("location", out var location)
                                || location.ValueKind != JsonValueKind.String
                                || !Uri.TryCreate(location.GetString(), UriKind.Absolute, out var uri)
                                || uri.Scheme != "https" || uri.UserInfo.Length > 0
                                || !(uri.Host.EndsWith(".rbxcdn.com") || uri.Host.EndsWith(".roblox.com")))
                                continue;

                            stage = "decal download";
                            var encodingHint = System.Web.HttpUtility.ParseQueryString(uri.Query)["encoding"];
                            var requestedEncoding = encodingHint is "zstd" or "gzip" or "identity"
                                ? encodingHint : "(unspecified)";
                            responseDetails = $"CDN {uri.Host}, URL encoding={requestedEncoding}";
                            var contentEncodings = Array.Empty<string>();
                            var payload = await Send(() => new HttpRequestMessage(HttpMethod.Get, uri),
                                authenticated: false, requestToken: token, observeResponse: response =>
                                {
                                    contentEncodings = response.Content.Headers.ContentEncoding.ToArray();
                                    responseDetails += $", HTTP {(int)response.StatusCode}, "
                                        + $"Content-Type={response.Content.Headers.ContentType?.MediaType ?? "(none)"}, "
                                        + $"Content-Encoding={(contentEncodings.Length == 0 ? "(none)" : string.Join(", ", contentEncodings))}";
                                });
                            responseDetails += $", {payload.Length} bytes, first bytes {PayloadPrefix(payload)}";
                            stage = "decal decompression";
                            try
                            {
                                payload = DecodeDecalPayload(payload, contentEncodings);
                            }
                            catch (Exception e) when (e is IOException or InvalidDataException or ZstdSharp.ZstdException)
                            {
                                reason = $"Decompression failed ({e.GetType().Name}): {e.Message}. {responseDetails}";
                                continue;
                            }

                            stage = "decal parsing";
                            var id = ImageFromDecal(payload, out reason);
                            if (id != null) return id;
                            reason += $" Decoded payload: {payload.Length} bytes, first bytes {PayloadPrefix(payload)}. {responseDetails}.";
                        }
                    }
                    lastResult = $"{stage}: {reason}";
                }
                catch (HttpError e) when (e.Status is 404 or 408 or 429 or 500 or 502 or 503 or 504)
                {
                    delay = e.RetryAfterSeconds(2);
                    lastResult = $"{stage}: HTTP {e.Status}; retry delay {delay} seconds. {responseDetails}";
                }
                catch (NetworkError e)
                {
                    lastResult = $"{stage}: {e.Message} {responseDetails}";
                }
                catch (JsonException)
                {
                    throw new RobloxError($"Decal {decal}, {stage}: Roblox returned invalid JSON (Asset Delivery request ID {requestId}).");
                }
                catch (RobloxError e)
                {
                    throw new RobloxError($"Decal {decal}, {stage}: {e.Message}. Asset Delivery request ID {requestId}. {responseDetails}");
                }
                stage = "waiting to retry";
                await Task.Delay(TimeSpan.FromSeconds(delay), token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && token.IsCancellationRequested)
        {
            throw new RobloxError($"Decal {decal}: image ID lookup timed out after {timeout}s "
                + $"({attempts} attempts, stopped during {stage}). Last observation: {lastResult} Asset Delivery request ID {requestId}.");
        }
    }

    public async Task<JsonElement> Moderation(IEnumerable<string> imageIds)
    {
        var query = Uri.EscapeDataString(string.Join(",", imageIds));
        var url = $"https://develop.roblox.com/v1/assets?assetIds={query}";
        var raw = await Poll(async token => (await GetJson(url, token)).GetRawText(), 45, "moderation response");
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    // ── helpers ──

    static string NumericId(string value)
    {
        if (!Regex.IsMatch(value, "^[1-9][0-9]*$")) throw new RobloxError("Roblox returned an invalid asset ID.");
        return value;
    }

    static string OperationId(JsonElement response)
    {
        string value = "";
        if (response.TryGetProperty("operationId", out var op)) value = op.ToString();
        else if (response.TryGetProperty("path", out var path)) value = path.ToString().Replace("operations/", "");
        if (!Regex.IsMatch(value, "^[A-Za-z0-9_-]+$")) throw new RobloxError("Roblox did not return an operation ID.");
        return value;
    }

    static string PayloadPrefix(byte[] bytes) =>
        bytes.Length == 0 ? "(empty)" : Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, 16)));

    static byte[] DecodeDecalPayload(byte[] payload, string[] contentEncodings)
    {
        foreach (var encoding in contentEncodings.Reverse())
        {
            if (encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) continue;
            payload = DecompressDecal(payload, encoding.ToLowerInvariant());
        }

        // Some CDN responses encode the bytes without declaring Content-Encoding.
        if (payload.AsSpan().StartsWith(new byte[] { 0x28, 0xB5, 0x2F, 0xFD }))
            return DecompressDecal(payload, "zstd");
        if (payload.AsSpan().StartsWith(new byte[] { 0x1F, 0x8B }))
            return DecompressDecal(payload, "gzip");
        return payload;
    }

    static byte[] DecompressDecal(byte[] payload, string encoding)
    {
        using var input = new MemoryStream(payload);
        using Stream decoder = encoding switch
        {
            "zstd" => new ZstdSharp.DecompressionStream(input),
            "gzip" => new GZipStream(input, CompressionMode.Decompress),
            "br" => new BrotliStream(input, CompressionMode.Decompress),
            "deflate" => new ZLibStream(input, CompressionMode.Decompress),
            _ => throw new InvalidDataException($"Unsupported Content-Encoding '{encoding}'.")
        };
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        const int maxDecodedBytes = 16 * 1024 * 1024;
        int read;
        while ((read = decoder.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (output.Length + read > maxDecodedBytes)
                throw new InvalidDataException("Decoded decal exceeds 16 MiB.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    static string? ImageFromDecal(byte[] xml, out string reason)
    {
        reason = "Decal XML contains no supported image ID reference.";
        XDocument doc;
        try { using var ms = new MemoryStream(xml); doc = XDocument.Load(ms); }
        catch (XmlException e)
        {
            var format = Convert.ToHexString(xml.AsSpan(0, Math.Min(xml.Length, 8))) switch
            {
                "89504E470D0A1A0A" => "PNG image data",
                "3C726F626C6F7821" => "a binary Roblox model",
                "" => "an empty response",
                _ => "invalid XML"
            };
            reason = $"Expected decal XML but received {format}. "
                + $"XML parser failed at line {e.LineNumber}, column {e.LinePosition}.";
            return null;
        }

        var names = new HashSet<string> { "Texture", "TextureContent", "ColorMapContent", "ColorMap" };
        var props = doc.Descendants("Item").Where(i => (string?)i.Attribute("class") == "Decal")
            .Elements("Properties").Elements();
        foreach (var prop in props)
        {
            if (!names.Contains((string?)prop.Attribute("name") ?? "")) continue;
            var value = prop.Value.Trim();
            if (value.StartsWith("rbxassetid://", StringComparison.Ordinal))
                return NumericId(value["rbxassetid://".Length..]);
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && uri.Host is "roblox.com" or "www.roblox.com" or "assetdelivery.roblox.com")
            {
                var id = System.Web.HttpUtility.ParseQueryString(uri.Query)["id"];
                if (!string.IsNullOrEmpty(id)) return NumericId(id);
            }
        }
        return null;
    }

    async Task<string> Poll(Func<CancellationToken, Task<string?>> check, int timeoutSeconds, string label)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeoutSeconds, 2147483)));
        var token = deadline.Token;
        int attempt = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int delay = 2;
                try
                {
                    var result = await check(token);
                    if (result != null) return result;
                    attempt = 0;
                }
                catch (HttpError e) when (e.Status is 404 or 408 or 429 or 500 or 502 or 503 or 504)
                { delay = e.RetryAfterSeconds(Backoff(attempt++)); }
                catch (NetworkError) { delay = Backoff(attempt++); }
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(delay, 2147483)), token);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && token.IsCancellationRequested)
        { throw new RobloxError($"Timed out waiting for {label}. Run the command again to resume."); }
    }


}

sealed class Profile
{
    public string UserId { get; }
    public string Cookie { get; }
    public Profile(string id, string cookie) { UserId = id; Cookie = cookie; }
}

static class Profiles
{
    public static string Folder => Path.Combine(Program.AppDir, "profiles");
    static string PathFor(string id) => Path.Combine(Folder, id + ".txt");
    public static string ValidateId(string id)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0
            || n.ToString(CultureInfo.InvariantCulture) != id)
            throw new AppError("User ID must be a positive numeric Roblox user ID.");
        return id;
    }
    public static Profile[] Load(OperationEvents events)
    {
        if (!Directory.Exists(Folder)) return Array.Empty<Profile>();
        var result = new List<Profile>();
        foreach (var path in Directory.EnumerateFiles(Folder, "*.txt").OrderBy(p => p, StringComparer.Ordinal).ToArray())
        {
            var name = Path.GetFileNameWithoutExtension(path);
            try { result.Add(new Profile(ValidateId(name), File.ReadAllText(path, Encoding.UTF8).Trim())); }
            catch (Exception e) when (e is AppError or IOException or UnauthorizedAccessException)
            { events.Note("Profile file", "storage", "Unavailable", "A profile filename or file could not be read"); }
        }
        return result.ToArray();
    }
    static string ReadMasked(CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected) throw new AppError("add-profile requires an interactive terminal.");
        Console.Write("[profile] Cookie: ");
        var value = new StringBuilder();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable) { Thread.Sleep(20); continue; }
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Escape) throw new AppError("Profile input cancelled.");
                if (key.Key == ConsoleKey.Backspace && value.Length > 0) { value.Length--; continue; }
                if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
            }
            if (value.Length == 0) throw new AppError("Cookie is empty.");
            return value.ToString();
        }
        finally { Console.WriteLine("********"); value.Clear(); }
    }
    public static async Task Add(Options o, CancellationToken cancellation)
    {
        if (o.Positional.Count != 0) throw new AppError("Usage: add-profile (cookie is requested separately).");
        var cookie = ReadMasked(cancellation);
        Console.WriteLine("[profile] Authenticating...");
        var events = new OperationEvents();
        try
        {
            using var client = new RobloxClient(cookie, cancellation, events);
            var user = await client.AuthenticatedUser();
            var id = ValidateId(user.UserId);
            Directory.CreateDirectory(Folder);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = PathFor(id); bool exists = File.Exists(path);
            Program.AtomicWrite(path, cookie.Trim() + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Console.WriteLine("[profile] Username: " + user.Username);
            Console.WriteLine("[profile] User ID: " + id);
            Console.WriteLine($"[profile] {(exists ? "Updated" : "Saved")}: profiles/{id}.txt");
        }
        catch (Exception e) when (e is AppError or IOException or UnauthorizedAccessException or JsonException)
        { throw new AppError("Could not authenticate or save profile. Verify the cookie and connection."); }
        finally { events.Summary("profile"); }
    }
    public static void Remove(Options o)
    {
        if (o.Positional.Count == 0) throw new AppError("Usage: remove-profile USERID [USERID ...]");
        int count = 0;
        foreach (var id in o.Positional.Select(ValidateId).Distinct().ToArray())
        {
            var path = PathFor(id);
            if (!File.Exists(path)) { Console.WriteLine($"[remove-profile] Profile not found: {id}"); continue; }
            File.Delete(path); count++;
            Console.WriteLine($"[remove-profile] Removed profile: {id}");
        }
        Console.WriteLine($"[remove-profile] Removed: {count} profiles");
    }
    // This legacy endpoint is informational. A missing/false isBanned value is not upload permission.
    public static async Task<(string Name, bool? Banned)> PublicInfo(string id, OperationEvents events, CancellationToken cancellation)
    {
        const string endpoint = "users.roblox.com";
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(15) };
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await events.Wait(endpoint, cancellation);
                using var response = await http.GetAsync("https://" + endpoint + "/v1/users/" + id, cancellation);
                if (!response.IsSuccessStatusCode)
                {
                    var error = new HttpError((int)response.StatusCode, response.Headers);
                    if (error.Status == 429)
                    {
                        int delay = error.RetryAfterSeconds(Math.Min(30, (1 << (attempt + 1)) + Random.Shared.Next(1, 3)));
                        events.Pause(id, endpoint, delay);
                        if (delay <= 180 && attempt < 3) continue;
                    }
                    else if (error.Status >= 500)
                    {
                        events.Note(id, endpoint, "Server", $"Roblox HTTP {error.Status}");
                        if (attempt < 3) { await Task.Delay(TimeSpan.FromSeconds((1 << (attempt + 1)) + Random.Shared.Next(1, 3)), cancellation); continue; }
                    }
                    return ("Unknown", null);
                }
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation));
                var root = doc.RootElement;
                string username = root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "Unknown" : "Unknown";
                if (username.Any(char.IsControl)) username = "Unknown";
                bool? banned = root.TryGetProperty("isBanned", out var value) && (value.ValueKind is JsonValueKind.True or JsonValueKind.False) ? value.GetBoolean() : null;
                events.Recover(id, endpoint, "Network"); events.Recover(id, endpoint, "Server"); events.Recover(id, endpoint, "Rate limit");
                return (username, banned);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                events.Note(id, endpoint, "Network", "Public user lookup timed out or failed");
                if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds((1 << (attempt + 1)) + Random.Shared.Next(1, 3)), cancellation);
            }
            catch (Exception e) when (e is AppError or JsonException or InvalidOperationException)
            { events.Note(id, endpoint, "Unknown", "Public user information unavailable"); return ("Unknown", null); }
        }
        return ("Unknown", null);
    }

    public static async Task List(Options o, CancellationToken cancellation)
    {
        if (o.Positional.Count != 0) throw new AppError("Usage: list-profiles");
        var events = new OperationEvents();
        var profiles = Load(events);
        if (profiles.Length == 0) { Console.WriteLine("[list-profiles] No profiles found."); events.Summary("list-profiles"); return; }
        Console.WriteLine($"[list-profiles] Profiles: {profiles.Length}");
        Console.WriteLine($"{"USER ID",-20} {"USERNAME",-24} STATUS");
        foreach (var profile in profiles)
        {
            var (name, banned) = await PublicInfo(profile.UserId, events, cancellation);
            string status = banned == true ? "Banned" : "Unknown";
            if (banned != true)
            {
                try
                {
                    using var client = new RobloxClient(profile.Cookie, cancellation, events, profile.UserId);
                    var user = await client.AuthenticatedUser();
                    if (user.UserId != profile.UserId) status = "Cookie mismatch";
                    else { name = user.Username; status = banned == false ? "Active" : "Authenticated / ban unknown"; }
                }
                catch (HttpError e) when (e.ConfirmedRestriction) { status = "Restricted"; }
                catch (HttpError e) when (e.Status == 401) { status = "Invalid cookie"; }
                catch (HttpError e) when (e.Status == 429) { status = "Rate limited"; }
                catch (HttpError) { status = "Unavailable"; }
                catch (NetworkError) { status = "Unavailable"; }
                catch (RobloxError) { status = "Invalid cookie or response"; }
                catch (JsonException) { status = "Unknown"; }
            }
            Console.WriteLine($"{profile.UserId,-20} {name,-24} {status}");
        }
        events.Summary("list-profiles");
    }
}

sealed class ProfileClients : IDisposable
{
    public Dictionary<string, RobloxClient> Clients { get; } = new();
    public OperationEvents Events { get; }
    ProfileClients(OperationEvents events) { Events = events; }
    public static async Task<ProfileClients> Open(CancellationToken cancellation, OperationEvents events, Profile[]? captured = null, bool showLive = true)
    {
        var result = new ProfileClients(events);
        try
        {
            // File content is read exactly once, before work begins; changes on disk cannot affect this run.
            var snapshot = captured ?? Profiles.Load(events);
            string current = ""; int processed = 0;
            var clock = Stopwatch.StartNew();
            void DrawAuthentication(bool final = false)
            {
                if (!showLive || snapshot.Length == 0) return;
                var rows = new List<UiRow> { Ui.Progress("[profiles] Authenticating", processed, snapshot.Length, processed / Math.Max(.001, clock.Elapsed.TotalSeconds), "/s", clock.Elapsed, final, final ? null : current) };
                if (!final) rows.AddRange(Ui.EventRows(events));
                Ui.Draw(rows);
            }
            using var refresh = showLive && snapshot.Length > 0 ? new Timer(_ => { try { DrawAuthentication(); } catch { } }, null, 200, 300) : null;
            try
            {
            foreach (var profile in snapshot)
            {
                cancellation.ThrowIfCancellationRequested();
                current = profile.UserId;
                RobloxClient? client = null;
                try
                {
                    client = new RobloxClient(profile.Cookie, cancellation, events, profile.UserId);
                    var user = await client.AuthenticatedUser();
                    if (user.UserId != profile.UserId) throw new AppError("Cookie does not match the saved user ID.");
                    client.Username = user.Username;
                    try
                    {
                        var publicInfo = await client.GetJson("https://users.roblox.com/v1/users/" + profile.UserId, authenticated: false);
                        if (publicInfo.TryGetProperty("isBanned", out var banned) && banned.ValueKind == JsonValueKind.True)
                        { client.Disable("Account banned according to Roblox"); continue; }
                    }
                    catch (Exception e) when (e is AppError or JsonException) { /* authentication succeeded; ban status unknown */ }
                    result.Clients.Add(profile.UserId, client); client = null;
                }
                catch (Exception e) when (e is AppError or IOException or JsonException)
                { events.Note(profile.UserId, "profile", "Unavailable", e is HttpError h ? $"Profile authentication failed (HTTP {h.Status})" : "Profile authentication unavailable"); }
                finally { client?.Dispose(); processed++; }
            }
            }
            finally { if (refresh != null) await refresh.DisposeAsync(); DrawAuthentication(final: true); if (showLive) Ui.End(); }
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    public void Dispose() { foreach (var client in Clients.Values) client.Dispose(); }
}

// ───────────────────────── External tools ─────────────────────────

static class Tools
{
    static string Resolve(string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var local = Path.Combine(Program.AppDir, "bin", file);
        if (File.Exists(local)) return local;
        // Search explicit PATH directories, not arbitrary executables in the tape folder.
        foreach (var item in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var directory = item.Trim().Trim('"');
            if (directory.Length == 0) continue;
            try
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                var candidate = Path.Combine(directory, file);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        throw Missing(name);
    }

    static ProcessStartInfo Start(string tool, IEnumerable<string> args, bool capture)
    {
        var psi = new ProcessStartInfo(Resolve(tool))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = capture,
            RedirectStandardError = capture,
        };
        if (capture)
        {
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
        }
        // Child processes (including yt-dlp) inherit the bundled tool search path.
        psi.Environment["PATH"] = Path.Combine(Program.AppDir, "bin") + Path.PathSeparator
            + (Environment.GetEnvironmentVariable("PATH") ?? "");
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    static AppError Missing(string tool) =>
        new($"{tool} was not found. Put {tool}.exe in bin/ or add it to PATH.");

    public static async Task<(int Code, string Out, string Err)> Capture(string tool, IEnumerable<string> args, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            using var p = Process.Start(Start(tool, args, true))!;
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            await WaitForExit(p, cancellation);
            return (p.ExitCode, await stdout, await stderr);
        }
        catch (Win32Exception) { throw Missing(tool); }
    }

    public static async Task<int> Run(string tool, IEnumerable<string> args, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            using var p = Process.Start(Start(tool, args, false))!;
            p.StandardInput.Close();
            await WaitForExit(p, cancellation);
            return p.ExitCode;
        }
        catch (Win32Exception) { throw Missing(tool); }
    }

    public static async Task<int> FfmpegProgress(IEnumerable<string> args, Action<long> update, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var list = new[] { "-hide_banner", "-nostats", "-progress", "pipe:1" }.Concat(args);
        try
        {
            using var process = Process.Start(Start("ffmpeg", list, true))!;
            process.StandardInput.Close();
            var stderr = process.StandardError.ReadToEndAsync();
            async Task Read()
            {
                long frame = 0;
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (line.StartsWith("frame=", StringComparison.Ordinal) && long.TryParse(line[6..].Trim(), out var n)) frame = n;
                    if (line.StartsWith("progress=", StringComparison.Ordinal)) { try { update(frame); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                }
            }
            var reader = Read();
            try { await WaitForExit(process, cancellation); await reader; }
            finally { await reader; }
            var error = await stderr;
            if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(error))
            { Ui.End(); Console.Error.WriteLine("[ffmpeg] " + error.Trim()); }
            return process.ExitCode;
        }
        catch (Win32Exception) { throw Missing("ffmpeg"); }
    }

    static async Task WaitForExit(Process process, CancellationToken cancellation)
    {
        try
        {
            await process.WaitForExitAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
    }
}

sealed class Options
{
    public List<string> Positional { get; } = new();
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);


    public Options(string[] args, int start, params string[] allowed)
    {
        for (var i = start; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) { Positional.Add(a); continue; }
            var key = a[2..];
            string? value = null;
            var eq = key.IndexOf('=');
            if (eq >= 0) { value = key[(eq + 1)..]; key = key[..eq]; }
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase))
                throw new AppError($"Unknown option --{key}.");
            if (Values.ContainsKey(key)) throw new AppError($"Duplicate option --{key}.");
            bool grid = key.Equals("grid", StringComparison.OrdinalIgnoreCase);
            bool gridPair = grid && (args[0].Equals("frames", StringComparison.OrdinalIgnoreCase)
                || (i + 1 < args.Length && int.TryParse(args[i+1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _)));
            bool flag = key.Equals("reupload", StringComparison.OrdinalIgnoreCase)
                || key.Equals("status", StringComparison.OrdinalIgnoreCase) || key.Equals("full", StringComparison.OrdinalIgnoreCase) || (grid && !gridPair);
            bool pair = key.Equals("tile", StringComparison.OrdinalIgnoreCase) || gridPair;

            if (flag)
            {
                if (value != null) throw new AppError($"--{key} is a flag.");
                value = "true";
            }
            if (pair)
            {
                if (value != null || i + 2 >= args.Length
                    || args[i+1].StartsWith("--") || args[i+2].StartsWith("--"))
                    throw new AppError($"--{key} needs two space-separated integers.");
                value = args[++i] + " " + args[++i];
            }
            if (value == null)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) throw new AppError($"Option --{key} needs a value.");
                value = args[++i];
            }
            Values[key] = value;
        }
    }

    public bool Has(string key) => Values.ContainsKey(key);

    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;

    public int PositiveInt(string key, int fallback)
    {
        var v = Get(key);
        if (v == null) return fallback;
        if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)
            throw new AppError($"--{key} expects an integer greater than zero.");
        return n;
    }
}

sealed record UiPiece(string Text, ConsoleColor? Color = null);
sealed class UiRow
{
    public UiPiece[] Pieces { get; }
    public UiRow(params UiPiece[] pieces) { Pieces = pieces; }
    public static UiRow Text(string text, ConsoleColor? color = null) => new(new UiPiece(text, color));
}

static class Ui
{
    static readonly object Gate = new();
    static int previousRows;
    static UiRow[] latest = Array.Empty<UiRow>();
    static bool interactive = !Console.IsOutputRedirected;
    static bool CanDraw => interactive && !Console.IsOutputRedirected;
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return $"{(long)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}";
    }
    public static string MediaDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds) return "N/A";
        var t = TimeSpan.FromSeconds(seconds);
        return $"{(long)t.TotalHours:D2}:{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds:D3}";
    }
    public static UiRow Progress(string label, long done, long? total, double speed, string unit, TimeSpan elapsed,
        bool final = false, string? state = null, long? estimate = null)
    {
        var displayTotal = total ?? estimate;
        var completion = final && total.HasValue && done >= total.Value;
        var count = displayTotal.HasValue ? $"{done}/{(total.HasValue ? "" : "~")}{displayTotal}" : done.ToString(CultureInfo.InvariantCulture);
        string right = state ?? (final ? "in " + Duration(elapsed)
            : (displayTotal.HasValue && speed > 0 && done < displayTotal.Value
                ? "eta " + Duration(TimeSpan.FromSeconds(Math.Min((displayTotal.Value - done) / speed, 31536000))) : "eta --:--:--"));
        var throughput = $"{Math.Max(0, speed):0.00}{unit}";
        int width = 40;
        if (CanDraw)
        {
            try
            {
                int other = label.Length + Math.Max(9, count.Length) + Math.Max(13, throughput.Length) + right.Length + 6;
                width = Math.Clamp(Math.Min(Console.WindowWidth, Console.BufferWidth) - other - 1, 4, 40);
            }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException or ArgumentOutOfRangeException) { }
        }
        int filled = displayTotal.HasValue && displayTotal.Value > 0
            ? (int)Math.Clamp(Math.Floor((double)done / displayTotal.Value * width), 0, width) : 0;
        return new UiRow(new UiPiece(label + " "), new UiPiece(new string('━', filled), completion ? ConsoleColor.Green : ConsoleColor.Magenta),
            new UiPiece(new string('─', width - filled), ConsoleColor.DarkGray), new UiPiece(" " + count.PadLeft(9), ConsoleColor.Green),
            new UiPiece(" " + throughput.PadLeft(13), ConsoleColor.Red), new UiPiece("  " + right, state == null ? ConsoleColor.Cyan : ConsoleColor.Yellow));
    }
    public static void Write(UiRow row)
    {
        lock (Gate) WriteLine(row, int.MaxValue);
    }
    static void WriteLine(UiRow row, int width)
    {
        ConsoleColor? old = null;
        if (CanDraw) old = Console.ForegroundColor;
        try
        {
            int left = width;
            foreach (var piece in row.Pieces)
            {
                if (left <= 0) break;
                string safe = new(piece.Text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
                if (safe.Length > left) safe = safe[..left];
                if (old.HasValue) Console.ForegroundColor = piece.Color ?? old.Value;
                Console.Write(safe); left -= safe.Length;
            }
            if (width != int.MaxValue && left > 0) Console.Write(new string(' ', left));
        }
        finally { if (old.HasValue) Console.ForegroundColor = old.Value; }
        Console.WriteLine();
    }
    public static void Draw(IEnumerable<UiRow> rows)
    {
        lock (Gate)
        {
            latest = rows.ToArray();
            if (!CanDraw) return;
            try
            {
                int height = Math.Max(1, Console.WindowHeight - 2);
                var shown = latest.Length <= height ? latest : latest.Take(Math.Max(0, height - 1)).Append(UiRow.Text(
                    $"... {latest.Length - height + 1} more row(s); see final summary")).ToArray();
                int width = Math.Max(1, Math.Min(Console.WindowWidth, Console.BufferWidth) - 1);
                var top = Math.Max(0, Console.CursorTop - previousRows);
                Console.SetCursorPosition(0, top);
                int rendered = Math.Max(previousRows, shown.Length);
                foreach (var row in shown) WriteLine(row, width);
                for (int i = shown.Length; i < rendered; i++) WriteLine(UiRow.Text(""), width);
                if (rendered > shown.Length) Console.SetCursorPosition(0, Math.Max(0, Console.CursorTop - (rendered - shown.Length)));
                previousRows = shown.Length;
            }
            catch (Exception e) when (e is IOException or ArgumentOutOfRangeException or PlatformNotSupportedException or InvalidOperationException)
            { interactive = false; previousRows = 0; }
        }
    }
    public static void End()
    {
        lock (Gate)
        {
            if (!CanDraw) foreach (var row in latest) WriteLine(row, int.MaxValue);
            else if (latest.Length > previousRows) foreach (var row in latest.Skip(previousRows)) WriteLine(row, int.MaxValue);
            latest = Array.Empty<UiRow>(); previousRows = 0;
        }
    }
    public static void Clear() => End();
    public static void Bar(string label, int done, int total) => Draw(new[] { Progress(label, done, total, 0, "img/s", TimeSpan.Zero, done == total) });
    public static IEnumerable<UiRow> EventRows(OperationEvents events)
    {
        var snapshot = events.Snapshot();
        if (snapshot.Length == 0) yield break;
        yield return UiRow.Text("Events:");
        foreach (var item in snapshot.Take(5))
            yield return UiRow.Text("  " + events.Describe(item), item.Active ? ConsoleColor.Yellow : ConsoleColor.Green);
        if (snapshot.Length > 5) yield return UiRow.Text($"  +{snapshot.Length - 5} more event categories in final summary", ConsoleColor.DarkGray);
    }
}

static class Program
{
    public static readonly string AppDir = Path.GetFullPath(AppContext.BaseDirectory);
    const string Usage = """
        AnomicVhsTape
          help
          frames PATH [--count N] [--fps N] [--grid COLUMNS ROWS]
          upload [PATH] [--count N] [--fps N] [--grid [COLUMNS ROWS]] [--batch N] [--timeout SECONDS] [--reupload] [--status]
          remove-moderated
          status
          copy [--tile COLUMN ROW]
          probe PATH
          add-profile
          remove-profile USERID [USERID ...]
          list-profiles
          yt-download URL [--quality best|HEIGHT] [--path DIRECTORY] [--name NAME]
          yt-probe URL [--full]
          crop-square PATH
          resize PATH WIDTH HEIGHT

        Frames: --count alone samples the entire video; --fps alone uses the entire video.
        Together, --count and --fps take up to the first N frames at the specified FPS.
        If the source ends early, keep all extracted frames.
        With neither option, use the source average FPS.
        PATH accepts any video or animated image readable by FFmpeg (relative or absolute).
        Upload defaults to 10 concurrent frames per profile. --status checks moderation once.
        Upload with PATH creates frames or resumes a matching saved extraction.
        Upload without PATH uses existing frames; extraction options require PATH.
        yt-download saves MP4 in the current directory unless --path is specified.
        --name overrides yt-dlp's default title [id] filename; .mp4 is added if needed.
        add-profile securely prompts for a cookie and discovers its user ID.

        Select a tape with cd into tapes/<name>. Create it with mkdir first.
        Launch without arguments to open native PowerShell.
        """;
    public static void AtomicWrite(string path, string content)
    {
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0)
        {
            try { return await LaunchPowerShell(); }
            catch (Exception e) { Console.Error.WriteLine("Error: " + e.Message); return 1; }
        }
        using var cts = new CancellationTokenSource();
        var cancellation = cts.Token;
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            switch (args[0].ToLowerInvariant())
            {
                case "help": case "--help": case "-h": Console.WriteLine(Usage); break;
                case "yt-download": await Download(new Options(args, 1, "quality", "path", "name"), cancellation); break;
                case "yt-probe": await YtProbe(new Options(args, 1, "full"), cancellation); break;
                case "crop-square": await TransformVideo(new Options(args, 1), true, cancellation); break;
                case "resize": await TransformVideo(new Options(args, 1), false, cancellation); break;
                case "frames": await Frames(Tape.Current(), new Options(args, 1, "fps", "count", "grid"), cancellation); break;
                case "upload": await Upload(Tape.Current(), new Options(args, 1, "count", "fps", "batch", "timeout", "grid", "reupload", "status"), cancellation); break;
                case "remove-moderated": await RemoveModerated(Tape.Current(), new Options(args, 1), cancellation); break;
                case "status": await Status(Tape.Current(), new Options(args, 1), cancellation); break;
                case "probe": await Probe(new Options(args, 1), cancellation); break;
                case "add-profile":
                    if (args.Length != 1) throw new AppError("Usage: add-profile. Enter the cookie at the masked prompt, not on the command line.");
                    await Profiles.Add(new Options(args, 1), cancellation); break;
                case "remove-profile": Profiles.Remove(new Options(args, 1)); break;
                case "list-profiles": await Profiles.List(new Options(args, 1), cancellation); break;
                case "copy": await Copy(Tape.Current(), new Options(args, 1, "tile"), cancellation); break;
                default: throw new AppError("Unknown command. Run help.");
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Ui.End(); Console.Error.WriteLine("[" + args[0].ToLowerInvariant() + "] Cancelled."); return 130; }
        catch (Exception e)
        {
            Ui.End();
            // Authentication failures and unexpected profile errors must never echo raw input or response bodies.
            string command = args[0].ToLowerInvariant();
            if (!(command is "help" or "frames" or "upload" or "status" or "remove-moderated" or "copy" or "probe" or "add-profile" or "remove-profile" or "list-profiles" or "yt-probe" or "yt-download" or "resize" or "crop-square")) command = "AnomicVhsTape";
            var message = (command is "add-profile" or "list-profiles") && e is not AppError
                ? "Profile operation failed." : e is JsonException ? "Invalid JSON response or state file." : e.Message;
            Console.Error.WriteLine("[" + command + "] Error: " + message); return 1;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    static async Task<int> LaunchPowerShell()
    {
        if (!OperatingSystem.IsWindows()) throw new AppError("Interactive mode requires Windows PowerShell. Use CLI commands directly.");
        var exe = Path.Combine(AppDir, "AnomicVhsTape.exe");
        if (!File.Exists(exe)) throw new AppError("Publish as AnomicVhsTape.exe before launching interactive mode.");
        var tapes = Path.Combine(AppDir, "tapes");
        Directory.CreateDirectory(tapes);
        Directory.CreateDirectory(Profiles.Folder);
        var script = new StringBuilder("$global:AnomicVhsTapeExe = '" + exe.Replace("'", "''") + "'\n");
        script.AppendLine("Remove-Item Alias:copy -Force -ErrorAction SilentlyContinue");
        script.AppendLine("Remove-Item Alias:help -Force -ErrorAction SilentlyContinue");
        foreach (var name in new[] { "help", "frames", "upload", "remove-moderated", "status", "copy", "yt-download", "yt-probe", "crop-square", "resize", "probe", "add-profile", "remove-profile", "list-profiles" })
            script.AppendLine($"function global:{name} {{ & $global:AnomicVhsTapeExe '{name}' @args }}");
        script.AppendLine("function global:prompt { 'AnomicVhsTape ' + (Get-Location).Path + '> ' }");
        script.AppendLine("Write-Host 'AnomicVhsTape | Type help for commands. Use cd to select a tape.'");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            WorkingDirectory = string.Equals(Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory()),
                Path.TrimEndingDirectorySeparator(AppDir), StringComparison.OrdinalIgnoreCase) ? tapes : Directory.GetCurrentDirectory()
        };
        foreach (var arg in new[] { "-NoLogo", "-NoExit", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString())) })
            psi.ArgumentList.Add(arg);
        // Keep the native PowerShell process attached to the console; don't parse input in C#.
        ConsoleCancelEventHandler ignore = (_, e) => e.Cancel = true;
        Console.CancelKeyPress += ignore;
        try
        {
            using var child = Process.Start(psi) ?? throw new AppError("Could not start PowerShell.");
            await child.WaitForExitAsync();
            return child.ExitCode;
        }
        finally { Console.CancelKeyPress -= ignore; }
    }

    static void NoPositionals(Options o)
    {
        if (o.Positional.Count != 0) throw new AppError("Unexpected positional arguments.");
    }

    static (int Columns, int Rows) Pair(string value)
    {
        var parts = value.Split(' ');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            || a < 1 || b < 1) throw new AppError("Dimensions must be positive integers.");
        return (a, b);
    }

    static string Url(Options o)
    {
        if (o.Positional.Count != 1 || !Uri.TryCreate(o.Positional[0], UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https")) throw new AppError("Provide one HTTP(S) URL.");
        return url.ToString();
    }

    static bool Mp4VideoCodec(string codec)
    {
        var c = codec.ToLowerInvariant();
        return c is "h264" or "hevc" or "av1" or "vp9" or "mpeg4" || c.StartsWith("avc1")
            || c.StartsWith("avc3") || c.StartsWith("hvc1") || c.StartsWith("hev1") || c.StartsWith("av01") || c.StartsWith("vp09");
    }
    static bool Mp4AudioCodec(string codec) => codec is "aac" or "mp3" or "alac" || codec.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase);
    static bool HasCodec(string value) => value is not ("none" or "N/A" or "");
    static string FormatNumber(double x, string format = "0.##") => double.IsFinite(x) ? x.ToString(format, CultureInfo.InvariantCulture) : "-";
    static string FormatSize(JsonElement f)
    {
        var size = Number(f, "filesize"); var approximate = !(size > 0);
        if (approximate) size = Number(f, "filesize_approx");
        return size > 0 ? (approximate ? "~" : "") + (size / (1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture) + "MiB" : "-";
    }
    static IEnumerable<string> YtRuntimeArgs()
    {
        var deno = Path.Combine(AppDir, "bin", OperatingSystem.IsWindows() ? "deno.exe" : "deno");
        if (File.Exists(deno)) { yield return "--js-runtimes"; yield return "deno:" + deno; }
    }
    static async Task YtProbe(Options o, CancellationToken cancellation)
    {
        var url = Url(o);
        var args = new List<string> { "--ignore-config", "--no-playlist" };
        args.AddRange(YtRuntimeArgs());
        if (o.Has("full"))
        {
            args.AddRange(new[] { "-F", url });
            if (await Tools.Run("yt-dlp", args, cancellation) != 0) throw new AppError("yt-dlp could not retrieve formats.");
            return;
        }
        Console.WriteLine("[yt-probe] Extracting URL: " + url);
        args.AddRange(new[] { "--dump-single-json", "--skip-download", url });
        var (code, json, error) = await Tools.Capture("yt-dlp", args, cancellation);
        if (!string.IsNullOrWhiteSpace(error)) Console.Error.WriteLine(error.Trim());
        if (code != 0) throw new AppError("yt-dlp could not retrieve formats.");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array) throw new AppError("No formats available.");
        var videos = formats.EnumerateArray().Where(f => HasCodec(Field(f, "vcodec")) && Number(f, "height") > 0)
            .OrderBy(f => Number(f, "height")).ThenBy(f => Number(f, "fps")).ToArray();
        Console.WriteLine($"[info] Available MP4-compatible formats for {Field(root, "id")}:");
        Console.WriteLine();
        Console.WriteLine($"{"ID",-7} {"EXT",-5} {"RESOLUTION",-12} {"FPS",-6} │ {"FILESIZE",11} {"TBR",8} │ {"VCODEC",-16} {"ACODEC",-14} {"OUTPUT",-6} METHOD");
        Console.WriteLine(new string('─', 110));
        foreach (var f in videos)
        {
            if (Field(f, "has_drm") == "True") continue;
            var ext = Field(f, "ext"); var video = Field(f, "vcodec"); var audio = Field(f, "acodec");
            var method = !Mp4VideoCodec(video) ? "transcode" : ext == "mp4" ? "native" : "remux";
            var resolution = $"{FormatNumber(Number(f, "width"), "0")}x{FormatNumber(Number(f, "height"), "0")}";
            var tbr = FormatNumber(Number(f, "tbr")); if (tbr != "-") tbr += "k";
            if (!HasCodec(audio)) audio = "video only";
            Console.WriteLine($"{Field(f, "format_id"),-7} {ext,-5} {resolution,-12} {FormatNumber(Number(f, "fps")),-6} │ {FormatSize(f),11} {tbr,8} │ {video,-16} {audio,-14} {"mp4",-6} {method}");
        }
        Console.WriteLine("[info] Method estimates video handling; audio may require separate conversion. Use --full for every source format.");
    }

    static string? DownloadName(Options o)
    {
        var name = o.Get("name");
        if (name == null) return null;
        // A filename only: directory selection is handled separately by --path.
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.Any(ch => ch < 32 || "<>:\"/\\|?*".Contains(ch))
            || name.EndsWith(' ') || name.EndsWith('.'))
            throw new AppError("--name expects a valid filename, without a directory.");
        if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) name += ".mp4";
        var stem = Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(stem) ||
            Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new AppError("--name expects a valid filename.");
        return name;
    }

    static async Task Download(Options o, CancellationToken cancellation)
    {
        var url = Url(o);
        var quality = (o.Get("quality") ?? "best").ToLowerInvariant();
        var format = "bv*+ba/b/bv";
        if (quality != "best")
        {
            if (!int.TryParse(quality.TrimEnd('p'), NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height < 1)
                throw new AppError("--quality needs best or a positive height such as 720.");
            format = $"bv*[height={height}]+ba/b[height={height}]/bv[height={height}]";
        }
        var customName = DownloadName(o);
        var directoryOption = o.Get("path");
        if (directoryOption != null && string.IsNullOrWhiteSpace(directoryOption))
            throw new AppError("--path expects a directory.");
        var directory = Path.GetFullPath(directoryOption ?? Directory.GetCurrentDirectory());
        Directory.CreateDirectory(directory);
        if (customName != null && File.Exists(Path.Combine(directory, customName)))
            throw new AppError("Output already exists: " + Path.Combine(directory, customName));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url + "|" + quality)))[..16].ToLowerInvariant();
        // Stable staging directory permits yt-dlp .part resume after cancellation; it never replaces the final MP4 early.
        var stage = Path.Combine(directory, ".download-" + key);
        Directory.CreateDirectory(stage);
        // Protect the staged files from overlapping downloads for this URL and quality.
        using var downloadLock = new FileStream(Path.Combine(stage, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var manifest = Path.Combine(stage, "result.txt"); File.Delete(manifest);
        var args = new List<string> { "--ignore-config", "--no-playlist", "--no-overwrites", "--no-simulate", "--no-quiet", "--progress",
            "-f", format, "-S", "res,fps,ext:mp4:m4a", "--merge-output-format", "mp4/mkv",
            "--print-to-file", "after_move:filepath", manifest.Replace("%", "%%"),
            "-o", Path.Combine(stage.Replace("%", "%%"), "%(title)s [%(id)s].%(ext)s") };
        var ffmpeg = Path.Combine(AppDir, "bin", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        if (File.Exists(ffmpeg)) args.AddRange(new[] { "--ffmpeg-location", ffmpeg });
        args.AddRange(YtRuntimeArgs()); args.Add(url);
        if (await Tools.Run("yt-dlp", args, cancellation) != 0) throw new AppError("yt-dlp failed (the requested quality may be unavailable). Partial download retained.");
        var downloaded = File.Exists(manifest) ? File.ReadLines(manifest).LastOrDefault(line => !string.IsNullOrWhiteSpace(line)) : null;
        if (downloaded == null)
        {
            var candidates = Directory.EnumerateFiles(stage).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" or ".flv" or ".m4v").ToArray();
            if (candidates.Length != 1) throw new AppError("Could not identify the completed download. Staged media retained.");
            downloaded = candidates[0];
        }
        var source = Path.GetFullPath(downloaded);
        if (!string.Equals(Path.GetDirectoryName(source), Path.GetFullPath(stage), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !File.Exists(source)) throw new AppError("yt-dlp did not report a valid staged media file.");
        var output = Path.Combine(directory, customName ?? Path.GetFileNameWithoutExtension(source) + ".mp4");
        if (File.Exists(output))
        {
            if (customName != null) throw new AppError("Output already exists: " + output + ". Download retained.");
            var existing = await MediaInfo(output, cancellation);
            var existingVideo = FirstVideo(existing);
            var desiredInfo = await MediaInfo(source, cancellation);
            var desiredVideo = FirstVideo(desiredInfo);
            if (!existingVideo.HasValue || !desiredVideo.HasValue || Number(existingVideo.Value, "height") != Number(desiredVideo.Value, "height")
                || Number(existingVideo.Value, "width") != Number(desiredVideo.Value, "width"))
                throw new AppError("An output with the same name but different resolution exists. Rename it before retrying; download retained.");
            Console.WriteLine("[yt-download] Already exists: " + output);
            return;
        }
        var info = await MediaInfo(source, cancellation);
        var video = FirstVideo(info) ?? throw new AppError("Downloaded media has no video stream.");
        bool copyVideo = Mp4VideoCodec(Field(video, "codec_name"));
        bool copyAudio = info.GetProperty("streams").EnumerateArray().Where(f => Field(f, "codec_type") == "audio").All(f => Mp4AudioCodec(Field(f, "codec_name")));
        if (source.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) && copyVideo && copyAudio)
        { cancellation.ThrowIfCancellationRequested(); File.Move(source, output); }
        else
        {
            var converted = Path.Combine(stage, ".converted-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                async Task<bool> ConvertToMp4(bool cv, bool ca)
                {
                    Console.WriteLine($"[{(cv && ca ? "VideoRemuxer" : "VideoConvertor")}] {(cv && ca ? "Remuxing" : "Converting")} \"{Path.GetFileName(source)}\" to mp4");
                    var ffargs = new List<string> { "-y", "-loglevel", "error", "-i", source, "-map", "0:V:0", "-map", "0:a?",
                        "-c:v", cv ? "copy" : "libx264", "-c:a", ca ? "copy" : "aac" };
                    if (!cv)
                    {
                        // H.264/yuv420p requires even coded dimensions; pad odd media without cropping.
                        ffargs.AddRange(new[] { "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-pix_fmt", "yuv420p", "-preset", "medium" });
                    }
                    ffargs.AddRange(new[] { "-movflags", "+faststart", converted });
                    var clock = Stopwatch.StartNew(); long frames = 0;
                    var estimate = Number(video, "nb_frames"); long? total = estimate > 0 && estimate < long.MaxValue ? (long)estimate : null;
                    bool ok = await Tools.FfmpegProgress(ffargs, n => { frames = n; Ui.Draw(new[] { Ui.Progress("[convert]", n, total, n / Math.Max(.001, clock.Elapsed.TotalSeconds), "fps", clock.Elapsed) }); }, cancellation) == 0;
                    if (ok) Ui.Draw(new[] { Ui.Progress("[convert]", frames, frames, frames / Math.Max(.001, clock.Elapsed.TotalSeconds), "fps", clock.Elapsed, final: true) });
                    Ui.End(); return ok;
                }
                bool done = await ConvertToMp4(copyVideo, copyAudio);
                if (!done && (copyVideo || copyAudio))
                {
                    Console.WriteLine("[VideoConvertor] Container/codec copy failed; attempting H.264/AAC compatibility conversion.");
                    done = await ConvertToMp4(false, false);
                }
                if (!done || !File.Exists(converted) || new FileInfo(converted).Length == 0) throw new AppError("MP4 conversion failed. Download retained.");
                var check = await MediaInfo(converted, cancellation);
                if (FirstVideo(check) == null) throw new AppError("Converted MP4 has no video stream. Download retained.");
                cancellation.ThrowIfCancellationRequested();
                File.Move(converted, output);
            }
            finally { Ui.End(); File.Delete(converted); }
        }
        Console.WriteLine("[yt-download] Saved: " + output);
        try
        {
            // Delete staged data while holding the lock; never recursively delete after releasing it.
            var lockPath = Path.Combine(stage, ".lock");
            foreach (var file in Directory.EnumerateFiles(stage))
                if (file != lockPath) File.Delete(file);
            foreach (var folder in Directory.EnumerateDirectories(stage)) Directory.Delete(folder, true);
            downloadLock.Dispose();
            File.Delete(lockPath);
            Directory.Delete(stage);
        }
        catch (IOException) { Console.WriteLine("[yt-download] Warning: temporary download directory retained."); }
        catch (UnauthorizedAccessException) { Console.WriteLine("[yt-download] Warning: temporary download directory retained."); }
    }

    static async Task TransformVideo(Options options, bool squareCrop, CancellationToken cancellation)
    {
        if (options.Positional.Count != (squareCrop ? 1 : 3))
            throw new AppError(squareCrop ? "Usage: crop-square <video-file>" : "Usage: resize <video-file> <width> <height>");

        var input = Path.GetFullPath(options.Positional[0]);
        if (!File.Exists(input)) throw new AppError($"File not found: {input}");

        var filter = "crop='min(iw,ih)':'min(iw,ih)':exact=1";
        var suffix = "square";
        var pixelFormat = "yuv444p"; // Supports odd crop dimensions without trimming an extra pixel.
        if (!squareCrop)
        {
            var size = options.Positional.Skip(1).ToArray();
            if (size.Length != 2
                || !int.TryParse(size[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width)
                || !int.TryParse(size[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height)
                || width < 1 || height < 1)
                throw new AppError("Use a size such as 1000 1000.");

            filter = $"scale={width}:{height}";
            suffix = $"{width}x{height}";
            if (width % 2 == 0 && height % 2 == 0) pixelFormat = "yuv420p";
        }

        var info = await MediaInfo(input, cancellation);
        var stream = FirstVideo(info) ?? throw new AppError("Input has no video stream.");
        var command = squareCrop ? "crop-square" : "resize";
        var sourceWidth = Number(stream, "width"); var sourceHeight = Number(stream, "height");
        var targetSize = squareCrop ? $"{Math.Min(sourceWidth, sourceHeight):0}x{Math.Min(sourceWidth, sourceHeight):0}" : suffix;
        var predicted = Number(stream, "nb_frames");
        long? total = predicted > 0 && predicted <= long.MaxValue ? (long)predicted : null;
        var folder = Path.GetDirectoryName(input)!;
        var output = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(input)}-{suffix}.mp4");
        if (File.Exists(output)) throw new AppError($"Output already exists: {output}");
        var temp = Path.Combine(folder, $".vhs-{Guid.NewGuid():N}.mp4");
        Console.WriteLine($"[{command}] Source: {input}");
        Console.WriteLine($"[{command}] Duration: {Ui.MediaDuration(MediaSeconds(info))}");
        Console.WriteLine($"[{command}] Resolution: {sourceWidth:0}x{sourceHeight:0} -> {targetSize}");
        Console.WriteLine($"[{command}] Destination: {output}");
        var clock = Stopwatch.StartNew(); long frames = 0;
        try
        {
            var args = new[] { "-loglevel", "error", "-i", input, "-map", "0:V:0", "-map", "0:a?",
                "-vf", $"{filter},setsar=1", "-c:v", "libx264", "-pix_fmt", pixelFormat, "-c:a", "aac",
                "-movflags", "+faststart", temp };
            if (await Tools.FfmpegProgress(args, n => { frames = n; Ui.Draw(new[] { Ui.Progress("[" + command + "]", n, total, n / Math.Max(0.001, clock.Elapsed.TotalSeconds), "fps", clock.Elapsed) }); }, cancellation) != 0)
                throw new AppError("ffmpeg failed.");
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, output);
            Ui.Draw(new[] { Ui.Progress("[" + command + "]", frames, frames, frames / Math.Max(0.001, clock.Elapsed.TotalSeconds), "fps", clock.Elapsed, final: true) });
            Ui.End();
            Console.WriteLine($"[{command}] Saved: {output}");
        }
        finally { Ui.End(); File.Delete(temp); }
    }

    static string Field(JsonElement element, string key) => element.TryGetProperty(key, out var value) ? value.ToString() : "N/A";

    static double Rate(string value)
    {
        if (!Regex.IsMatch(value, @"\A[0-9]+(?:\.[0-9]+)?(?:/[0-9]+)?\z")) return 0;
        var parts = value.Split('/');
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        double d = 1;
        if (parts.Length == 2 && !double.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out d)) return 0;
        var rate = n / d;
        return double.IsFinite(rate) && rate > 0 ? rate : 0;
    }

    static double Number(JsonElement e, string key)
    {
        return double.TryParse(Field(e, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : double.NaN;
    }
    static JsonElement? FirstVideo(JsonElement info)
    {
        if (!info.TryGetProperty("streams", out var streams)) return null;
        foreach (var stream in streams.EnumerateArray())
            if (Field(stream, "codec_type") == "video" && !(stream.TryGetProperty("disposition", out var d) && Field(d, "attached_pic") == "1")) return stream;
        return null;
    }
    static double MediaSeconds(JsonElement info)
    {
        var v = FirstVideo(info);
        var seconds = v.HasValue ? Number(v.Value, "duration") : double.NaN;
        if (!(seconds > 0) && info.TryGetProperty("format", out var f)) seconds = Number(f, "duration");
        return seconds > 0 ? seconds : double.NaN;
    }
    static void PrintDuration(JsonElement element, string indent = "")
    {
        Console.WriteLine(indent + "Duration (H+:mm:ss.fff): " + Ui.MediaDuration(Number(element, "duration")));
        Console.WriteLine(indent + "Duration (s): " + Field(element, "duration"));
    }

    static async Task<JsonElement> MediaInfo(string path, CancellationToken cancellation)
    {
        if (!File.Exists(path)) throw new AppError("File not found: " + path);
        var (code, stdout, stderr) = await Tools.Capture("ffprobe", new[] { "-v", "error", "-show_format", "-show_streams", "-of", "json", path }, cancellation);
        if (code != 0) throw new AppError("ffprobe failed: " + stderr.Trim());
        using var doc = JsonDocument.Parse(stdout);
        return doc.RootElement.Clone();
    }

    static string VideoFps(JsonElement stream)
    {
        var fps = Field(stream, "avg_frame_rate");
        if (Rate(fps) == 0) fps = Field(stream, "r_frame_rate");
        return Rate(fps) > 0 ? fps : "N/A";
    }

    static async Task<string> SourceFps(string source, CancellationToken cancellation)
    {
        var info = await MediaInfo(source, cancellation);
        foreach (var stream in info.GetProperty("streams").EnumerateArray())
        {
            if (Field(stream, "codec_type") != "video") continue;
            if (stream.TryGetProperty("disposition", out var disposition) && Field(disposition, "attached_pic") == "1") continue;
            var fps = VideoFps(stream);
            if (Rate(fps) > 0) return fps;
            break;
        }
        throw new AppError("Could not determine source video FPS. Specify --fps explicitly.");
    }

    static async Task Probe(Options o, CancellationToken cancellation)
    {
        var path = MediaPath(o, "Usage: probe PATH");
        var info = await MediaInfo(path, cancellation);
        Console.WriteLine("[probe] File: " + Path.GetFileName(path));
        Console.WriteLine("[probe] Path: " + path);
        Console.WriteLine();
        if (info.TryGetProperty("format", out var format))
        {
            Console.WriteLine("Format: " + Field(format, "format_long_name"));
            PrintDuration(format);
            Console.WriteLine("Size (bytes): " + Field(format, "size"));
            Console.WriteLine("Bitrate (bps): " + Field(format, "bit_rate"));
        }
        foreach (var stream in info.GetProperty("streams").EnumerateArray())
        {
            var type = Field(stream, "codec_type");
            Console.WriteLine($"\nStream {Field(stream, "index")}: {type} ({Field(stream, "codec_name")})");
            if (type == "video")
            {
                var fps = VideoFps(stream);
                var rate = Rate(fps);
                Console.WriteLine($"Resolution: {Field(stream, "width")}x{Field(stream, "height")}");
                Console.WriteLine("FPS: " + (rate > 0 ? rate.ToString("0.######", CultureInfo.InvariantCulture) + $" ({fps})" : "N/A"));
                Console.WriteLine("Frames: " + Field(stream, "nb_frames"));
                Console.WriteLine("Pixel format: " + Field(stream, "pix_fmt"));
            }
            else if (type == "audio")
            {
                Console.WriteLine("Sample rate (Hz): " + Field(stream, "sample_rate"));
                Console.WriteLine("Channels: " + Field(stream, "channels"));
            }
            PrintDuration(stream, "  ");
            Console.WriteLine("Bitrate (bps): " + Field(stream, "bit_rate"));
        }
    }

    static async Task<double> VideoDuration(string path, CancellationToken cancellation)
    {
        var (code, stdout, stderr) = await Tools.Capture("ffprobe",
            new[] { "-v", "error", "-select_streams", "V:0", "-show_entries",
                "stream=duration:format=duration", "-of", "json", path }, cancellation);
        if (code != 0) throw new AppError("ffprobe failed: " + stderr.Trim());

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        if (!root.TryGetProperty("streams", out var streams) || streams.GetArrayLength() == 0)
            throw new AppError("The input has no video stream.");

        static double ReadDuration(JsonElement element) =>
            element.TryGetProperty("duration", out var duration)
            && double.TryParse(duration.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value) && value > 0 ? value : 0;

        var seconds = ReadDuration(streams[0]);
        if (seconds == 0 && root.TryGetProperty("format", out var format)) seconds = ReadDuration(format);
        if (seconds == 0) throw new AppError("Could not determine the video duration for --count.");
        return seconds;
    }

    sealed record FrameRequest(string Source, string Identity, string Fps, int Count, bool Grid, int Columns, int Rows, bool SampleThroughout, string Filter);

    static string MediaPath(Options o, string usage)
    {
        if (o.Positional.Count != 1) throw new AppError(usage);
        var path = Path.GetFullPath(o.Positional[0]);
        if (!File.Exists(path)) throw new AppError("File not found: " + path);
        return path;
    }

    static async Task<FrameRequest> ReadFrameRequest(Options o, CancellationToken cancellation)
    {
        var grid = o.Has("grid");
        var (columns, rows) = grid ? Pair(o.Get("grid")!) : (1, 1);
        if ((long)columns * rows > 256) throw new AppError("At most 256 tiles are supported.");
        var count = o.PositiveInt("count", 0);
        var source = MediaPath(o, "Provide one media file path.");
        var identity = Tape.Identify(source);
        bool sampleThroughout = count > 0 && !o.Has("fps");
        string fps, filter;
        if (sampleThroughout)
        {
            var seconds = await VideoDuration(source, cancellation);
            fps = (count / seconds).ToString("G17", CultureInfo.InvariantCulture);
            var offset = (seconds / count / 2).ToString("G17", CultureInfo.InvariantCulture);
            // Sample the middle of each equally sized time interval over the entire video.
            filter = $"setpts=PTS-STARTPTS-({offset})/TB,tpad=stop_mode=clone:stop=-1,fps={fps}:start_time=0:round=up";
        }
        else
        {
            fps = o.Get("fps") ?? await SourceFps(source, cancellation);
            if (Rate(fps) == 0) throw new AppError("FPS must be positive (e.g. 10 or 30000/1001).");
            filter = $"fps={fps}";
        }
        return new FrameRequest(source, identity, fps, count, grid, columns, rows, sampleThroughout, filter);
    }

    static bool Matches(FrameRequest request, VhsState state) =>
        state.Source == request.Identity && state.RequestedCount == request.Count
        && state.SampleThroughout == request.SampleThroughout
        && (state.Fps == request.Fps || (Rate(state.Fps) > 0 && Rate(state.Fps) == Rate(request.Fps)));


    static void ReplaceFramesDirectory(string prepared, string target)
    {
        var previous = target + ".previous";
        if (Directory.Exists(previous))
        {
            if (Directory.Exists(target)) Directory.Delete(previous, true);
            else Directory.Move(previous, target);
        }
        if (Directory.Exists(target)) Directory.Move(target, previous);
        try { Directory.Move(prepared, target); }
        catch
        {
            if (Directory.Exists(previous) && !Directory.Exists(target)) Directory.Move(previous, target);
            throw;
        }
        if (Directory.Exists(previous)) Directory.Delete(previous, true);
    }

    static string HashFile(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    static async Task Frames(Tape tape, Options o, CancellationToken cancellation)
    {
        if (o.Positional.Count != 1) throw new AppError("Usage: frames PATH [--count N] [--fps N] [--grid COLUMNS ROWS]");
        using var lk = tape.Lock();
        await ExtractFrames(tape, await ReadFrameRequest(o, cancellation), cancellation);
    }

    static async Task ExtractFrames(Tape tape, FrameRequest request, CancellationToken cancellation)
    {
        var (source, identity, fps, count, grid, columns, rows, sampleThroughout, filter) = request;

        var media = await MediaInfo(source, cancellation);
        var video = FirstVideo(media) ?? throw new AppError("Input has no video stream.");
        var seconds = MediaSeconds(media);
        var target = grid ? tape.GridFrames : tape.Frames;
        var tileCount = columns * rows;
        long? total = count > 0 ? (long)count * tileCount : null;
        double guess = seconds * Rate(fps) * tileCount;
        long? estimate = total == null && guess > 0 && double.IsFinite(guess) && guess < long.MaxValue ? (long)Math.Round(guess) : null;
        string unit = grid ? "img/s" : "fps";
        Console.WriteLine("[frames] Source: " + Path.GetFileName(source));
        Console.WriteLine("[frames] Duration: " + Ui.MediaDuration(seconds));
        Console.WriteLine($"[frames] Resolution: {Field(video, "width")}x{Field(video, "height")}");
        Console.WriteLine($"[frames] Frame rate: {Rate(fps):0.######}fps");
        if (sampleThroughout) Console.WriteLine("[frames] Sampling: Entire video");
        if (grid)
        {
            Console.WriteLine($"[frames] Grid: {columns}x{rows} ({tileCount} tiles)");
            var w = Number(video, "width") / columns; var h = Number(video, "height") / rows;
            if (w == Math.Floor(w) && h == Math.Floor(h)) Console.WriteLine($"[frames] Tile resolution: {w:0}x{h:0}");
            else Console.WriteLine($"[frames] Tile resolution: varies by tile (source divided evenly)");
        }
        Console.WriteLine("[frames] Destination: " + Path.GetFileName(target) + "/");
        var clock = Stopwatch.StartNew();
        var temp = target + ".tmp";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);
        try
        {
            var args = new List<string> { "-y", "-loglevel", "error", "-i", source };
            var tiles = columns * rows;
            if (grid)
            {
                var graph = new StringBuilder($"[0:V:0]{filter},format=rgba");
                if (tiles == 1) graph.Append("[v0]");
                else
                {
                    graph.Append($",split={tiles}");
                    for (int i = 0; i < tiles; i++) graph.Append($"[v{i}]");
                }
                for (int i = 0; i < tiles; i++)
                {
                    int col = i % columns, row = i / columns;
                    graph.Append($";[v{i}]crop=floor(iw*{col+1}/{columns})-floor(iw*{col}/{columns}):floor(ih*{row+1}/{rows})-floor(ih*{row}/{rows}):floor(iw*{col}/{columns}):floor(ih*{row}/{rows}):exact=1[t{i}]");
                }
                args.AddRange(new[] { "-filter_complex", graph.ToString() });
                for (int i = 0; i < tiles; i++)
                {
                    args.AddRange(new[] { "-map", $"[t{i}]", "-threads:v", "1" });
                    if (count > 0) args.AddRange(new[] { "-frames:v", count.ToString(CultureInfo.InvariantCulture) });
                    args.AddRange(new[] { "-start_number", "1", Path.Combine(temp, $"frame-%d-tile-{i%columns+1}-{i/columns+1}.png") });
                }
            }
            else
            {
                args.AddRange(new[] { "-map", "0:V:0", "-vf", filter, "-threads:v", "1" });
                if (Field(video, "codec_name") == "gif") args.AddRange(new[] { "-pix_fmt", "rgba" });
                if (count > 0) args.AddRange(new[] { "-frames:v", count.ToString(CultureInfo.InvariantCulture) });
                args.AddRange(new[] { "-start_number", "1", Path.Combine(temp, "frame-%d.png") });
            }
            if (await Tools.FfmpegProgress(args, n =>
            {
                long done = grid ? Directory.EnumerateFiles(temp, "*.png").LongCount() : n;
                Ui.Draw(new[] { Ui.Progress("[frames]", done, total, done / Math.Max(0.001, clock.Elapsed.TotalSeconds), unit, clock.Elapsed, estimate: estimate) });
            }, cancellation) != 0) throw new AppError("ffmpeg failed.");
            if (Tape.Identify(source) != identity) throw new AppError("Source changed during frame extraction.");
            GridState? gridState = grid ? new GridState { Columns = columns, Rows = rows } : null;
            VhsState? regular = null;
            int[]? expected = null;
            for (int i = 0; i < tiles; i++)
            {
                var state = new VhsState { Source = identity, Fps = fps, RequestedCount = count, SampleThroughout = sampleThroughout };
                var col = grid ? i % columns + 1 : 0;
                var row = grid ? i / columns + 1 : 0;
                var t = new Target(grid ? $"tile-{col}-{row}" : "regular", temp, "", state, col, row);
                var files = FindFrames(t);
                var numbers = files.Keys.ToArray();
                // Explicit FPS makes --count a cap, not a required minimum.
                // Count-only sampling must still produce exactly the requested count.
                if (numbers.Length == 0 || (count > 0 && (sampleThroughout ? numbers.Length != count : numbers.Length > count))
                    || !numbers.SequenceEqual(Enumerable.Range(1, numbers.Length))
                    || (expected != null && !numbers.SequenceEqual(expected)))
                    throw new AppError("FFmpeg did not produce the expected sequence of frames. Previous frames were preserved.");
                expected = numbers;
                foreach (var (n, file) in files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    state.Frames[n] = new FrameEntry { Sha256 = HashFile(file) };
                }
                state.Count = numbers.Length;
                if (gridState != null) gridState.Tiles.Add($"{col}-{row}", state);
                else regular = state;
            }
            cancellation.ThrowIfCancellationRequested();

            // Invalidate only the output being regenerated, never the other mode.
            if (grid)
            {
                if (Directory.Exists(tape.GridIds)) Directory.Delete(tape.GridIds, true);
            }
            else File.Delete(tape.Ids);
            ReplaceFramesDirectory(temp, target);
            if (grid) tape.State.Grid = gridState;
            else tape.State.Regular = regular;
            tape.Save();
            long actual = (long)expected!.Length * tileCount;
            Ui.Draw(new[] { Ui.Progress("[frames]", actual, actual, actual / Math.Max(0.001, clock.Elapsed.TotalSeconds), unit, clock.Elapsed, final: true) });
            Ui.End();
            if (count > 0 && !sampleThroughout && expected.Length < count)
                Console.WriteLine($"[frames] End of source: {expected.Length} of up to {count} frames{(grid ? " per tile" : "")} extracted.");
            if (grid) Console.WriteLine($"[frames] {expected.Length} frames per tile ({actual} PNGs)");
        }
        finally { Ui.End(); if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    static SortedDictionary<int, string> FindFrames(Target target)
    {
        if (!Directory.Exists(target.Folder)) throw new AppError("Missing frames directory: " + target.Folder);
        var pattern = target.IsGrid
            ? $@"\Aframe-([1-9][0-9]*)-tile-{target.Column}-{target.Row}\.png\z"
            : @"\Aframe-([1-9][0-9]*)\.png\z";
        var files = new SortedDictionary<int, string>();
        foreach (var path in Directory.EnumerateFiles(target.Folder, "*.png"))
        {
            var match = Regex.Match(Path.GetFileName(path), pattern);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var n))
                if (!files.TryAdd(n, path)) throw new AppError("Duplicate frame number.");
        }
        return files;
    }

    // Reject unexpected missing or altered files rather than silently losing checkpoints or desynchronizing tiles.
    static SortedDictionary<int, string> VerifyFrames(Target t, CancellationToken cancellation)
    {
        var files = FindFrames(t);
        if (!files.Keys.SequenceEqual(t.State.Frames.Keys.OrderBy(n => n)))
            throw new AppError($"{t.Label}: PNGs do not match saved state. Restore the missing files or regenerate frames.");
        foreach (var (n, file) in files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (HashFile(file) != t.State.Frames[n].Sha256)
                throw new AppError($"{t.Label}: {Path.GetFileName(file)} changed. Restore it or regenerate frames.");
        }
        return files;
    }

    static void CheckGrid(Target[] targets)
    {
        if (targets.Length == 0) throw new AppError("Empty grid.");
        var expected = targets[0].State.Frames.Keys.OrderBy(n => n);
        if (targets.Any(t => !t.State.Frames.Keys.OrderBy(n => n).SequenceEqual(expected)))
            throw new AppError("Grid tiles have different frame numbers. Regenerate the grid.");
    }

    public static void Export(Target target)
    {
        var state = target.State;
        if (state.Frames.Values.Any(f => f.ImageId == null))
        {
            state.Completed = false;
            File.Delete(target.IdsFile);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target.IdsFile)!);
        var ids = state.Frames.OrderBy(f => f.Key).Select(f => f.Value.ImageId!).ToArray();
        AtomicWrite(target.IdsFile, ids.Length == 0 ? "" : string.Join(",\n", ids) + "\n");
        state.Completed = true;
    }

    static async Task Upload(Tape tape, Options o, CancellationToken cancellation)
    {
        if (o.Positional.Count > 1) throw new AppError("Usage: upload [PATH] [options]");
        bool grid = o.Has("grid");
        bool gridDimensions = grid && o.Get("grid") != "true";
        bool extract = o.Positional.Count == 1;
        if (!extract && (o.Has("count") || o.Has("fps") || gridDimensions))
            throw new AppError("Provide a media file path when using extraction options with upload.");
        if (extract && grid && !gridDimensions)
            throw new AppError("When extracting a grid during upload, provide --grid COLUMNS ROWS.");
        int batch = o.PositiveInt("batch", 10);
        int timeout = o.PositiveInt("timeout", 180);
        if (timeout > 2147483) throw new AppError("--timeout is too large.");
        using var lk = tape.Lock();
        var events = new OperationEvents();
        var snapshot = Profiles.Load(events); // immutable for the entire command, including extraction and status
        ProfileClients? profiles = null;
        try
        {
            bool reupload = o.Has("reupload");
            if (extract)
            {
                var request = await ReadFrameRequest(o, cancellation);
                bool exists = grid ? tape.State.Grid != null : tape.State.Regular != null;
                if (exists)
                {
                    bool match = grid
                        ? tape.State.Grid!.Columns == request.Columns && tape.State.Grid.Rows == request.Rows && tape.GridTargets().All(t => Matches(request, t.State))
                        : Matches(request, tape.State.Regular!);
                    if (!match) throw new AppError("Existing extraction does not match these options. Run frames explicitly to replace it, then upload.");
                    Console.WriteLine("[upload] Using matching saved frames (resume supported).");
                }
                else
                {
                    if (reupload) throw new AppError("--reupload requires existing completed frames.");
                    await ExtractFrames(tape, request, cancellation);
                }
            }
            var targets = grid ? tape.GridTargets().ToArray() : new[] { tape.Regular() };
            if (grid) CheckGrid(targets);
            var files = targets.Select(t => VerifyFrames(t, cancellation)).ToArray();
            if (files.All(f => f.Count == 0)) throw new AppError("No frames to upload.");
            if (grid) Directory.CreateDirectory(tape.GridIds);
            bool allUploaded = targets.All(t => t.State.Frames.Values.All(f => f.ImageId != null));
            if (reupload && !allUploaded) throw new AppError("Current upload is incomplete. Run upload without --reupload to resume.");
            if (reupload && targets.Any(t => t.State.Frames.Values.Any(f => f.Moderated == true)))
                throw new AppError("Known moderated frames must be removed before reuploading.");
            bool complete = allUploaded && !reupload;
            if (complete)
            {
                foreach (var target in targets) Export(target);
                tape.Save();
                Console.WriteLine("[upload] All frames already uploaded. Use --reupload to upload again.");
            }
            else
            {
                profiles = await ProfileClients.Open(cancellation, events, snapshot);
                if (profiles.Clients.Count == 0)
                {
                    Console.WriteLine("[upload] No eligible profiles. Progress preserved.");
                }
                else
                {
                    if (reupload)
                    {
                        foreach (var target in targets) File.Delete(target.IdsFile);
                        foreach (var target in targets)
                        {
                            var state = target.State;
                            foreach (var number in state.Frames.Keys.ToArray()) state.Frames[number] = new FrameEntry { Sha256 = state.Frames[number].Sha256 };
                            state.UserId = null; state.Completed = false;
                        }
                        tape.Save();
                        Console.WriteLine($"[upload] Reuploading {files.Sum(f => f.Count)} frames. Existing Roblox assets will not be deleted.");
                    }
                    var existing = targets.Sum(t => t.State.Frames.Values.Count(f => f.ImageId != null));
                    var total = targets.Sum(t => t.State.Count);
                    if (existing > 0) Console.WriteLine($"[upload] Resuming saved upload ({existing}/{total} image IDs completed).");
                    Console.WriteLine(grid ? $"[upload] Mode: Grid ({tape.State.Grid!.Columns}x{tape.State.Grid.Rows}, {targets.Length} tiles)" : "[upload] Mode: Regular");
                    Console.WriteLine("[upload] Source: " + (grid ? "frames-grid/" : "frames/"));
                    Console.WriteLine($"[upload] Profiles: {profiles.Clients.Count}");
                    Console.WriteLine($"[upload] Batch: {batch} per profile");
                    Console.WriteLine($"[upload] Timeout: {timeout}s");
                    Console.WriteLine("[upload] Destination: " + (grid ? "vhs-tape-grid/" : "vhs-tape.txt"));
                    complete = await UploadFrames(tape, targets, files, profiles.Clients, events, batch, timeout, cancellation);
                }
            }
            if (o.Has("status"))
            {
                profiles ??= await ProfileClients.Open(cancellation, events, snapshot);
                await ReportStatus(tape, tape.AllTargets().ToArray(), profiles.Clients, events, cancellation);
            }
            if (!complete) throw new AppError("Upload incomplete. Progress is saved; run upload again to resume.");
        }
        finally { profiles?.Dispose(); Ui.End(); events.Summary("upload"); }
    }

    sealed record UploadJob(Target Target, int Number, string File);

    static async Task<bool> UploadFrames(Tape tape, Target[] targets, SortedDictionary<int, string>[] files,
        Dictionary<string, RobloxClient> clients, OperationEvents events, int batchSize, int timeout, CancellationToken cancellation)
    {
        var users = clients.Keys.ToArray();
        var queues = users.ToDictionary(id => id, _ => new List<UploadJob>());
        var fresh = new List<UploadJob>();
        for (int i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            foreach (var (number, path) in files[i])
            {
                var entry = target.State.Frames[number];
                if (entry.ImageId != null) continue;
                var job = new UploadJob(target, number, path);
                var owner = entry.UserId ?? (entry.Operation != null || entry.DecalId != null || entry.Submitting ? target.State.UserId : null);
                if (owner == null && entry.Operation == null && entry.DecalId == null && !entry.Submitting) { fresh.Add(job); continue; }
                if (owner == null || !queues.TryGetValue(owner, out var queue))
                {
                    events.Note(owner ?? "Unknown owner", "upload", "Unavailable", "Owned unfinished frame(s) preserved; restore the original profile to resume");
                    continue;
                }
                queue.Add(job);
            }
        }
        // Fresh, not previously attempted frames are assigned once; never rotate rejected work through other accounts.
        foreach (var job in fresh)
        {
            var owner = users.MinBy(id => queues[id].Count)!;
            queues[owner].Add(job);
        }
        var gate = new object();
        var entries = targets.SelectMany(t => t.State.Frames.Values).ToArray();
        int initial = entries.Count(f => f.ImageId != null);
        var stopped = new HashSet<string>();
        var clock = Stopwatch.StartNew();
        var unit = targets.Any(t => t.IsGrid) ? "img/s" : "fps";
        bool IsStopped(string owner) { lock (gate) return stopped.Contains(owner) || clients[owner].Disabled; }
        void ShowUploadProgress(bool final = false)
        {
            lock (gate)
            {
                var submitted = entries.Count(f => f.Operation != null || f.DecalId != null || f.ImageId != null);
                var assets = entries.Count(f => f.DecalId != null || f.ImageId != null);
                var images = entries.Count(f => f.ImageId != null);
                double seconds = Math.Max(0.001, clock.Elapsed.TotalSeconds);
                var rows = new List<UiRow> { UiRow.Text($"[upload] Submitted: {submitted}/{entries.Length} | Assets: {assets}/{entries.Length} | Image IDs: {images}/{entries.Length}") };
                foreach (var owner in users)
                {
                    var jobs = queues[owner];
                    int done = jobs.Count(j => j.Target.State.Frames[j.Number].ImageId != null);
                    if (jobs.Count == 0) continue;
                    string? state = IsStopped(owner) && done < jobs.Count ? "stopped" : events.State(owner);
                    rows.Add(Ui.Progress("[upload] " + clients[owner].Username.PadRight(16), done, jobs.Count, done / seconds, unit, clock.Elapsed, final || done == jobs.Count, state));
                }
                rows.Add(Ui.Progress("[upload] Total", images, entries.Length, (images - initial) / seconds, unit, clock.Elapsed, final,
                    images < entries.Length && final ? "partial" : null));
                if (!final) rows.AddRange(Ui.EventRows(events));
                Ui.Draw(rows);
            }
        }
        async Task Run(string owner, UploadJob job)
        {
            void Save(int number, Action<FrameEntry> change)
            {
                lock (gate)
                {
                    var entry = job.Target.State.Frames[number]; change(entry); entry.UserId = owner;
                    tape.Save();
                }
            }
            if (IsStopped(owner)) return;
            try
            {
                await UploadFrame(clients[owner], owner, job.Target.State, job.Number, job.File, Save, timeout, cancellation);
            }
            catch (Exception e) when (e is AppError or IOException or KeyNotFoundException or JsonException or UnauthorizedAccessException)
            {
                // No unsafe retry of ambiguous POST outcomes or reassignment of owned jobs.
                lock (gate) stopped.Add(owner);
                string reason = e switch
                {
                    HttpError h when h.ConfirmedRestriction => "Account restriction confirmed",
                    HttpError h when h.Status == 429 => "Rate limit retry window exhausted; paused for this run",
                    HttpError h when h.Status == 401 => "Authentication rejected (HTTP 401)",
                    HttpError h => $"Upload request rejected (HTTP {h.Status}); work preserved",
                    NetworkError => "Network failure; upload outcome preserved for reconciliation",
                    _ when job.Target.State.Frames[job.Number].Submitting => "Submission outcome uncertain; reconcile with Creator Dashboard before retrying",
                    _ when e.Message.Contains("timed out", StringComparison.OrdinalIgnoreCase) => "Upload operation timed out; checkpoint preserved for resume",
                    _ => "Frame upload could not finish; checkpoints preserved"
                };
                events.Note(owner, "upload", "Unavailable", reason);
            }
        }
        async Task Worker(string owner)
        {
            foreach (var batch in queues[owner].Chunk(batchSize))
            {
                cancellation.ThrowIfCancellationRequested();
                if (IsStopped(owner)) break;
                await Task.WhenAll(batch.Select(job => Run(owner, job)));
            }
        }
        ShowUploadProgress();
        using var refresh = new Timer(_ => { try { ShowUploadProgress(); } catch { } }, null, 250, 250);
        try { await Task.WhenAll(users.Select(Worker)); }
        finally
        {
            await refresh.DisposeAsync();
            ShowUploadProgress(final: true); Ui.End();
            foreach (var target in targets) Export(target);
            tape.Save();
            if (cancellation.IsCancellationRequested)
                Console.WriteLine($"[upload] Cancelled by user. Progress saved: {entries.Count(f => f.ImageId != null)}/{entries.Length} image IDs.");
        }
        int completed = entries.Count(f => f.ImageId != null);
        bool complete = completed == entries.Length;
        if (complete)
        {
            if (targets.Any(t => t.IsGrid)) Console.WriteLine($"[upload] Saved: {targets.Length} tile ID lists in vhs-tape-grid/");
            else Console.WriteLine("[upload] Saved: vhs-tape.txt");
        }
        else
        {
            Console.WriteLine($"[upload] Completed: {completed}/{entries.Length} image IDs");
            Console.WriteLine($"[upload] Remaining: {entries.Length - completed}");
            Console.WriteLine("[upload] Progress saved. Run upload to resume.");
        }
        return complete;
    }

    static async Task UploadFrame(RobloxClient client, string userId, VhsState state, int number, string file,
        Action<int, Action<FrameEntry>> save, int timeout, CancellationToken cancellation)
    {
        var entry = state.Frames[number];
        if (entry.ImageId != null) return;

        var data = await File.ReadAllBytesAsync(file, cancellation);
        if (Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() != entry.Sha256)
            throw new AppError("Frame changed during upload. Run 'upload' again.");

        if (entry.Operation == null && entry.DecalId == null)
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.Submitting)
                throw new AppError($"A previous submission has no operation ID. Check the Creator Dashboard, then set \"submitting\" to false for frame {number} in the appropriate state in vhs-tape.json to resubmit.");
            save(number, e => { e.Submitting = true; e.UserId = userId; });
            string operation;
            try
            {
                operation = await client.Submit(userId, Path.GetFileName(file), data);
            }
            catch (HttpError e) when (e.Status is >= 400 and < 500 && e.Status != 408)
            {
                save(number, x => x.Submitting = false); // definitely rejected, safe to retry later
                throw;
            }
            save(number, x => { x.Operation = operation; x.Submitting = false; });
        }

        // Recheck the operation even if a decal ID was saved by an older version:
        // it may actually be an Image ID. This also repairs existing incomplete uploads.
        if (entry.Operation != null)
        {
            var (id, type) = await client.WaitForAsset(entry.Operation, timeout);
            if (entry.DecalId != null && entry.DecalId != id)
                throw new RobloxError($"Upload operation {entry.Operation} returned asset {id}, but the saved asset ID is {entry.DecalId}.");

            if (type == "Image")
            {
                save(number, x => { x.DecalId = null; x.ImageId = id; x.Moderated = null; });
                return;
            }

            if (entry.DecalId == null)
                save(number, x => x.DecalId = id);
        }

        if (entry.DecalId == null)
            throw new RobloxError("No decal ID or completed image ID was returned by the upload operation.");

        var image = await client.WaitForImage(entry.DecalId, timeout);
        save(number, x => x.ImageId = image);
    }

    static bool? Classify(JsonElement item)
    {
        var review = item.TryGetProperty("reviewStatus", out var r)
            ? r.ToString().ToLowerInvariant().Replace(" ", "") : "";

        // Roblox also returns isModerated=true while an image is awaiting review.
        // A pending review must not be counted as a rejection or removed from the ID list.
        if (review == "pending") return null;
        if (review == "finished")
        {
            if (item.TryGetProperty("isModerated", out var m))
            {
                if (m.ValueKind == JsonValueKind.True) return true;
                if (m.ValueKind == JsonValueKind.False) return false;
            }
        }
        // Do not guess when the response has an unfamiliar or missing review status.
        return null;
    }

    static async Task<Dictionary<string, bool?>> CheckModeration(Target[] targets, Dictionary<string, RobloxClient> clients,
        OperationEvents events, string prefix, bool showProgress, CancellationToken cancellation)
    {
        var uploads = targets.SelectMany(t => t.State.Frames.Values.Where(f => f.ImageId != null)
            .Select(f => (Id: f.ImageId!, Owner: f.UserId ?? t.State.UserId))).ToArray();
        var results = uploads.Select(x => x.Id).Distinct().ToDictionary(id => id, _ => (bool?)null);
        var groups = uploads.GroupBy(x => x.Id).Select(g => (Id: g.Key,
            Owner: g.Select(x => x.Owner).FirstOrDefault(id => id != null && clients.TryGetValue(id, out var c) && !c.Disabled)
                ?? g.Select(x => x.Owner).FirstOrDefault(id => id != null))).GroupBy(x => x.Owner);
        int checkedCount = 0;
        var clock = Stopwatch.StartNew();
        void Show(bool final = false)
        {
            if (!showProgress) return;
            var rows = new List<UiRow> { Ui.Progress("[" + prefix + "]", checkedCount, results.Count,
                checkedCount / Math.Max(.001, clock.Elapsed.TotalSeconds), "img/s", clock.Elapsed, final) };
            if (!final) rows.AddRange(Ui.EventRows(events));
            Ui.Draw(rows);
        }
        Show();
        using var refresh = showProgress ? new Timer(_ => { try { Show(); } catch { } }, null, 250, 250) : null;
        try
        {
            foreach (var group in groups)
            {
                cancellation.ThrowIfCancellationRequested();
                if (group.Key == null || !clients.TryGetValue(group.Key, out var client) || client.Disabled)
                {
                    events.Note(group.Key ?? "Unknown owner", "moderation", "Unavailable", $"Owner profile unavailable; {group.Count()} image(s) pending/unknown");
                    continue;
                }
                foreach (var chunk in group.Select(x => x.Id).Chunk(20))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (client.Disabled) break;
                    try
                    {
                        var response = await client.Moderation(chunk);
                        if (response.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                        {
                            var requested = chunk.ToHashSet();
                            var seen = new HashSet<string>();
                            foreach (var item in data.EnumerateArray())
                            {
                                var id = item.TryGetProperty("id", out var a) ? a.ToString() : item.TryGetProperty("assetId", out var b) ? b.ToString() : "";
                                if (requested.Contains(id) && seen.Add(id)) results[id] = Classify(item);
                            }
                            checkedCount += seen.Count;
                            if (seen.Count != chunk.Length) events.Note(group.Key, "moderation", "Unknown", "Some image moderation results were missing");
                        }
                        else events.Note(group.Key, "moderation", "Unknown", "Moderation response unavailable");
                    }
                    catch (Exception e) when (e is AppError or IOException or JsonException)
                    {
                        events.Note(group.Key, "moderation", "Unavailable", e is HttpError h ? $"Moderation check unavailable (HTTP {h.Status})" : "Moderation check unavailable; results unknown");
                        // Avoid repeatedly querying a failing account for every chunk.
                        break;
                    }
                    Show();
                }
            }
            return results;
        }
        finally { if (refresh != null) await refresh.DisposeAsync(); Show(final: true); if (showProgress) Ui.End(); }
    }

    // Keep confirmed verdicts in the checkpoint; status reports the current check separately.
    static void ApplyModeration(VhsState state, Dictionary<string, bool?> results)
    {
        foreach (var entry in state.Frames.Values)
            if (entry.ImageId != null && results.TryGetValue(entry.ImageId, out var verdict) && verdict.HasValue)
                entry.Moderated = verdict;
    }

    static async Task RemoveModerated(Tape tape, Options o, CancellationToken cancellation)
    {
        NoPositionals(o);
        using var lk = tape.Lock();
        var targets = tape.AllTargets().ToArray();
        if (targets.Length == 0) throw new AppError("No frame state. Run frames first.");
        var grid = targets.Where(t => t.IsGrid).ToArray();
        if (grid.Length > 0) CheckGrid(grid);
        foreach (var t in targets) VerifyFrames(t, cancellation);
        var ids = targets.SelectMany(t => t.State.Frames.Values).Select(f => f.ImageId).OfType<string>().Distinct().ToArray();
        if (ids.Length == 0) { Console.WriteLine("[remove-moderated] Removed: 0 images"); return; }
        var events = new OperationEvents();
        using var clients = await ProfileClients.Open(cancellation, events, showLive: false);
        Dictionary<string, bool?> verdicts;
        try { verdicts = await CheckModeration(targets, clients.Clients, events, "remove-moderated", false, cancellation); }
        finally { events.Summary("remove-moderated"); }
        foreach (var target in targets) ApplyModeration(target.State, verdicts);
        var gridRejected = grid.SelectMany(t => t.State.Frames)
            .Where(f => f.Value.ImageId != null && verdicts.TryGetValue(f.Value.ImageId, out var v) && v == true).Select(f => f.Key).ToHashSet();
        var removed = new List<(Target Target, int Number, int Index, string? ImageId, bool Rejected)>();
        foreach (var target in targets)
        {
            int index = 0;
            foreach (var (n, frame) in target.State.Frames.OrderBy(f => f.Key))
            {
                bool reject = frame.ImageId != null && verdicts.TryGetValue(frame.ImageId, out var verdict) && verdict == true;
                if (reject || (target.IsGrid && gridRejected.Contains(n)))
                    removed.Add((target, n, index, frame.ImageId, reject));
                index++;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        // Persist deletion intent and new logical state before removing any files.
        foreach (var item in removed)
        {
            var t = item.Target;
            t.State.Frames.Remove(item.Number);
            t.State.Count = t.State.Frames.Count;
            tape.State.PendingDelete.Add((t.IsGrid ? "frames-grid/" : "frames/") + t.FileName(item.Number));
        }
        tape.Save();
        if (removed.Count > 0) tape.FinishDeletion();
        Console.WriteLine($"[remove-moderated] Removed: {removed.Count} images");
    }

    static async Task Status(Tape tape, Options o, CancellationToken cancellation)
    {
        NoPositionals(o);
        using var lk = tape.Lock();
        var events = new OperationEvents();
        var targets = tape.AllTargets().ToArray();
        if (!targets.Any(t => t.State.Frames.Values.Any(f => f.ImageId != null)))
        { await ReportStatus(tape, targets, new Dictionary<string, RobloxClient>(), events, cancellation); return; }
        using var clients = await ProfileClients.Open(cancellation, events);
        try { await ReportStatus(tape, targets, clients.Clients, events, cancellation); }
        finally { events.Summary("status"); }
    }

    static async Task ReportStatus(Tape tape, Target[] targets, Dictionary<string, RobloxClient> clients,
        OperationEvents events, CancellationToken cancellation)
    {
        Console.WriteLine($"[status] Tape: {tape.Name}");
        if (targets.Length == 0) { Console.WriteLine("[status] No frames yet."); return; }
        int known = targets.SelectMany(t => t.State.Frames.Values).Select(f => f.ImageId).OfType<string>().Distinct().Count();
        var current = new Dictionary<string, bool?>();
        if (known > 0)
        {
            Console.WriteLine("[status] Checking moderation...");
            current = await CheckModeration(targets, clients, events, "status", true, cancellation);
            foreach (var t in targets) ApplyModeration(t.State, current);
            tape.Save();
            Console.WriteLine($"[status] Verified: {current.Values.Count(v => v.HasValue)}/{known}");
        }
        foreach (var t in targets)
        {
            var frames = t.State.Frames.Values;
            int uploaded = frames.Count(x => x.ImageId != null);
            bool? CurrentVerdict(FrameEntry f) => f.ImageId != null && current.TryGetValue(f.ImageId, out var verdict) ? verdict : null;
            Console.WriteLine($"[status] Mode: {(t.IsGrid ? t.Label : "Regular")}");
            Console.WriteLine($"[status] {"Frames:",-15}{t.State.Count,5}");
            Console.WriteLine($"[status] {"Uploaded:",-15}{uploaded,5}");
            Console.WriteLine($"[status] {"Not uploaded:",-15}{t.State.Count - uploaded,5}");
            Console.WriteLine($"[status] {"Approved:",-15}{frames.Count(x => x.ImageId != null && CurrentVerdict(x) == false),5}");
            Console.WriteLine($"[status] {"Moderated:",-15}{frames.Count(x => x.ImageId != null && CurrentVerdict(x) == true),5}");
            Console.WriteLine($"[status] {"Pending:",-15}{frames.Count(x => x.ImageId != null && CurrentVerdict(x) == null),5}");
        }
    }

    static async Task Copy(Tape tape, Options o, CancellationToken cancellation)
    {
        NoPositionals(o);
        using var lk = tape.Lock();
        Target selected;
        IEnumerable<int> numbers;
        if (o.Get("tile") is { } pair)
        {
            var (col, row) = Pair(pair);
            var tiles = tape.GridTargets().ToArray();
            selected = tiles.FirstOrDefault(t => t.Column == col && t.Row == row) ?? throw new AppError("Tile not found.");
            numbers = selected.State.Frames.Keys.Where(n => tiles.All(t => t.State.Frames.TryGetValue(n, out var f) && f.ImageId != null));
        }
        else
        {
            selected = tape.Regular();
            numbers = selected.State.Frames.Where(x => x.Value.ImageId != null).Select(x => x.Key);
        }
        var ids = numbers.OrderBy(n => n).Select(n => selected.State.Frames[n].ImageId!).ToArray();
        if (ids.Length == 0) { Console.WriteLine("[copy] No uploaded image IDs available."); return; }

        if (!OperatingSystem.IsWindows()) throw new AppError("Clipboard copy requires Windows.");
        var clip = Path.Combine(Environment.SystemDirectory, "clip.exe");
        var psi = new ProcessStartInfo(clip) { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true };
        using var p = Process.Start(psi) ?? throw new AppError("Could not start clip.exe.");
        var text = string.Join(",\n", ids) + "\n";
        await p.StandardInput.WriteAsync(text.AsMemory(), cancellation);
        p.StandardInput.Close();
        await p.WaitForExitAsync(cancellation);
        if (p.ExitCode != 0) throw new AppError("Clipboard copy failed.");
        Console.WriteLine($"[copy] Copied {ids.Length}/{selected.State.Count} image IDs to clipboard.");
    }
}
