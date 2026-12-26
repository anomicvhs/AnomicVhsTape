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

    public HttpError(int status, System.Net.Http.Headers.HttpResponseHeaders headers) : base($"Roblox HTTP {status}")
    {
        Status = status;
        if (headers.TryGetValues("x-csrf-token", out var values)) Csrf = values.FirstOrDefault();
        var delta = headers.RetryAfter?.Delta;
        if (delta.HasValue) retryAfter = (int)delta.Value.TotalSeconds;
    }

    public int RetryAfterSeconds(int fallback) => retryAfter.HasValue ? Math.Max(1, retryAfter.Value) : fallback;
}

class FrameEntry
{
    public string Sha256 { get; set; } = "";
    public bool Submitting { get; set; }
    public string? Operation { get; set; }
    public string? DecalId { get; set; }
    public string? ImageId { get; set; }
    public string? UserId { get; set; }           // account that submitted this frame
    public bool? Moderated { get; set; }          // set by remove-moderated
}

class VhsState
{
    public int Version { get; set; } = 1;
    public string Source { get; set; } = "";      // "vhs-tape.mp4|length|lastWriteTicks"
    public string Fps { get; set; } = "";
    public int Count { get; set; }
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

    public string Source()
    {
        foreach (var name in new[] { "vhs-tape.mp4", "vhs-tape.gif" })
        {
            var path = Path.Combine(Root, name);
            if (File.Exists(path)) return path;
        }
        throw new AppError("Place vhs-tape.mp4 or vhs-tape.gif in the tape directory first.");
    }

    public static string Identify(string path)
    {
        var f = new FileInfo(path);
        return $"{f.Name}|{f.Length}|{f.LastWriteTimeUtc.Ticks}";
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

    public RobloxClient(string cookieFile, CancellationToken cancellation)
    {
        this.cancellation = cancellation;
        if (!File.Exists(cookieFile))
            throw new AppError($"Cookie file not found: {cookieFile}");
        var raw = File.ReadAllText(cookieFile, Encoding.UTF8).Trim().TrimStart('\uFEFF');
        var value = raw.StartsWith(".ROBLOSECURITY=", StringComparison.Ordinal) ? raw[".ROBLOSECURITY=".Length..] : raw;
        if (value.Length == 0 || value.Any(c => c < 33 || c > 126 || c == ';'))
            throw new RobloxError($"Enter one .ROBLOSECURITY cookie value in {Path.GetFileName(cookieFile)}.");
        cookie = ".ROBLOSECURITY=" + value;
    }

    public void Dispose() => http.Dispose();

    async Task<byte[]> Send(Func<HttpRequestMessage> make, bool authenticated = true, CancellationToken? requestToken = null,
        Action<HttpResponseMessage>? observeResponse = null)
    {
        var token = requestToken ?? cancellation;
        using var req = make();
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
                throw error;
            }
            try { return await resp.Content.ReadAsByteArrayAsync(token); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
            {
                token.ThrowIfCancellationRequested();
                throw new NetworkError("Failed to read the response body (" + e.GetType().Name + ").");
            }
        }
    }

    public async Task<JsonElement> GetJson(string url, CancellationToken? requestToken = null)
    {
        var body = await Send(() => new HttpRequestMessage(HttpMethod.Get, url), requestToken: requestToken);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    public async Task<string> AuthenticatedUserId()
    {
        var json = await GetJson("https://users.roblox.com/v1/users/authenticated");
        return NumericId(json.TryGetProperty("id", out var id) ? id.ToString() : "");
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
                await Task.Delay(TimeSpan.FromSeconds(e.RetryAfterSeconds(3 * (attempt + 1))), cancellation);
            }
        }
    }

    public async Task<(string Id, string Type)> WaitForAsset(string operation, int timeout)
    {
        var raw = await Poll(async () =>
        {
            var result = await GetJson($"{Assets}/operations/{operation}");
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
        var raw = await Poll(async () => (await GetJson(url)).GetRawText(), 45, "moderation response");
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

    async Task<string> Poll(Func<Task<string?>> check, int timeoutSeconds, string label)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            double delay = 2;
            try
            {
                var result = await check();
                if (result != null) return result;
            }
            catch (HttpError e) when (e.Status is 404 or 408 or 429 or 500 or 502 or 503 or 504)
            {
                delay = e.RetryAfterSeconds(2);
            }
            catch (NetworkError) { }

            if (clock.Elapsed.TotalSeconds + delay >= timeoutSeconds)
                throw new RobloxError($"Timed out waiting for {label}. Run the command again to resume.");
            await Task.Delay(TimeSpan.FromSeconds(delay), cancellation);
        }
    }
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
            bool flag = key.Equals("reupload", StringComparison.OrdinalIgnoreCase)
                || (key.Equals("grid", StringComparison.OrdinalIgnoreCase)
                    && !args[0].Equals("frames", StringComparison.OrdinalIgnoreCase));
            bool pair = key.Equals("tile", StringComparison.OrdinalIgnoreCase)
                || (key.Equals("grid", StringComparison.OrdinalIgnoreCase) && !flag);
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

static class Ui
{
    static readonly object Gate = new();
    static int lastLength = -1; // -1 = no progress line is currently on screen

    // Redraws one progress line in place.
    public static void Bar(string label, int done, int total)
    {
        const int width = 20;
        var filled = total <= 0 ? width : Math.Min(width, done * width / total);
        var text = $"{label} [{new string('#', filled)}{new string('-', width - filled)}] {done}/{total}";
        lock (Gate)
        {
            Console.Write("\r" + text.PadRight(Math.Max(lastLength, 0)));
            lastLength = text.Length;
        }
    }

    // Keep the progress line and move to a new line.
    public static void End()
    {
        lock (Gate)
        {
            if (lastLength >= 0) Console.WriteLine();
            lastLength = -1;
        }
    }

    // Erase the progress line completely.
    public static void Clear()
    {
        lock (Gate)
        {
            if (lastLength >= 0) Console.Write("\r" + new string(' ', lastLength) + "\r");
            lastLength = -1;
        }
    }
}

static class Program
{
    public static readonly string AppDir = Path.GetFullPath(AppContext.BaseDirectory);
    const string Usage = """
        AnomicVhsTape
          help
          frames (--count N | --fps N) [--grid COLUMNS ROWS]
          upload [--batch N] [--timeout SECONDS] [--grid] [--reupload] [--cookie FILE]
          remove-moderated [--cookie FILE]
          status [--cookie FILE]
          copy [--tile COLUMN ROW]
          yt-download URL [--quality best|HEIGHT]
          yt-probe URL
          crop-square PATH
          resize PATH WIDTH HEIGHT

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

    static RobloxClient CreateClient(Options o, CancellationToken cancellation)
    {
        var given = o.Get("cookie");
        if (given == null) return new RobloxClient(Path.Combine(AppDir, "ROBLOSECURITY.txt"), cancellation);
        var path = Path.GetFullPath(given);
        if (!File.Exists(path) && File.Exists(Path.Combine(AppDir, given))) path = Path.Combine(AppDir, given);
        return new RobloxClient(path, cancellation);
    }

    static async Task<int> Main(string[] args)
    {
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
                case "yt-download": await Download(new Options(args, 1, "quality"), cancellation); break;
                case "yt-probe": await YtProbe(new Options(args, 1), cancellation); break;
                case "crop-square": await TransformVideo(new Options(args, 1), true, cancellation); break;
                case "resize": await TransformVideo(new Options(args, 1), false, cancellation); break;
                case "frames": await Frames(Tape.Current(), new Options(args, 1, "fps", "count", "grid"), cancellation); break;
                case "upload": await Upload(Tape.Current(), new Options(args, 1, "batch", "timeout", "grid", "reupload", "cookie"), cancellation); break;
                case "remove-moderated": await RemoveModerated(Tape.Current(), new Options(args, 1, "cookie"), cancellation); break;
                case "status": await Status(Tape.Current(), new Options(args, 1, "cookie"), cancellation); break;
                case "copy": await Copy(Tape.Current(), new Options(args, 1, "tile"), cancellation); break;
                default: throw new AppError("Unknown command. Run help.");
            }
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Ui.End(); Console.Error.WriteLine("Cancelled."); return 130; }
        catch (Exception e)
        { Ui.End(); Console.Error.WriteLine("Error: " + e.Message); return 1; }
        finally { Console.CancelKeyPress -= handler; }
    }

    static async Task<int> LaunchPowerShell()
    {
        if (!OperatingSystem.IsWindows()) throw new AppError("Interactive mode requires Windows PowerShell. Use CLI commands directly.");
        var exe = Path.Combine(AppDir, "AnomicVhsTape.exe");
        if (!File.Exists(exe)) throw new AppError("Publish as AnomicVhsTape.exe before launching interactive mode.");
        var tapes = Path.Combine(AppDir, "tapes");
        Directory.CreateDirectory(tapes);
        var script = new StringBuilder("$global:AnomicVhsTapeExe = '" + exe.Replace("'", "''") + "'\n");
        script.AppendLine("Remove-Item Alias:copy -Force -ErrorAction SilentlyContinue");
        script.AppendLine("Remove-Item Alias:help -Force -ErrorAction SilentlyContinue");
        foreach (var name in new[] { "help", "frames", "upload", "remove-moderated", "status", "copy", "yt-download", "yt-probe", "crop-square", "resize" })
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

    static async Task YtProbe(Options o, CancellationToken cancellation)
    {
        if (await Tools.Run("yt-dlp", new[] { "--ignore-config", "--no-playlist", "-F", Url(o) }, cancellation) != 0)
            throw new AppError("yt-dlp could not retrieve formats.");
    }

    static async Task Download(Options o, CancellationToken cancellation)
    {
        var url = Url(o);
        var quality = (o.Get("quality") ?? "best").ToLowerInvariant();
        var format = "bv*+ba/b";
        if (quality != "best")
        {
            if (!int.TryParse(quality.TrimEnd('p'), NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height < 1)
                throw new AppError("--quality needs best or a positive height such as 720.");
            format = $"bv*[height={height}]+ba/b[height={height}]";
        }
        var tape = Tape.Current();
        using var lk = tape.Lock();
        Directory.CreateDirectory(tape.Assets);
        var args = new List<string> { "--ignore-config", "--no-playlist", "--no-overwrites",
            "-f", format, "-S", "res,ext:mp4:m4a", "--merge-output-format", "mp4", "--remux-video", "mp4",
            "-o", Path.Combine(tape.Assets.Replace("%", "%%"), "%(title)s [%(id)s].%(ext)s") };
        var ffmpeg = Path.Combine(AppDir, "bin", "ffmpeg.exe");
        var deno = Path.Combine(AppDir, "bin", "deno.exe");
        if (File.Exists(ffmpeg)) args.AddRange(new[] { "--ffmpeg-location", ffmpeg });
        if (File.Exists(deno)) args.AddRange(new[] { "--js-runtimes", "deno:" + deno });
        args.Add(url);
        if (await Tools.Run("yt-dlp", args, cancellation) != 0) throw new AppError("yt-dlp failed (the requested quality may be unavailable).");
        Console.WriteLine("Saved in " + tape.Assets);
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

        var folder = Path.GetDirectoryName(input)!;
        var output = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(input)}-{suffix}.mp4");
        if (File.Exists(output)) throw new AppError($"Output already exists: {output}");
        var temp = Path.Combine(folder, $".vhs-{Guid.NewGuid():N}.mp4");
        try
        {
            var args = new[] { "-loglevel", "error", "-stats", "-i", input, "-map", "0:V:0", "-map", "0:a?",
                "-vf", $"{filter},setsar=1", "-c:v", "libx264", "-pix_fmt", pixelFormat, "-c:a", "aac",
                "-movflags", "+faststart", temp };
            if (await Tools.Run("ffmpeg", args, cancellation) != 0) throw new AppError("ffmpeg failed.");
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, output);
            Console.WriteLine($"Saved {output}");
        }
        finally { File.Delete(temp); }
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
        NoPositionals(o);
        if (o.Has("count") == o.Has("fps")) throw new AppError("Specify exactly one of --count N or --fps N.");
        var grid = o.Has("grid");
        var (columns, rows) = grid ? Pair(o.Get("grid")!) : (1, 1);
        if ((long)columns * rows > 256) throw new AppError("At most 256 tiles are supported.");
        var count = o.PositiveInt("count", 0);
        var fps = o.Get("fps");
        if (fps != null)
        {
            if (!Regex.IsMatch(fps, @"\A[0-9]+(?:\.[0-9]+)?(?:/[0-9]+)?\z")) throw new AppError("Invalid FPS.");
            var parts = fps.Split('/');
            var rate = double.Parse(parts[0], CultureInfo.InvariantCulture) /
                (parts.Length == 2 ? double.Parse(parts[1], CultureInfo.InvariantCulture) : 1);
            if (!double.IsFinite(rate) || rate <= 0) throw new AppError("FPS must be positive.");
        }
        using var lk = tape.Lock();
        var source = tape.Source();
        var identity = Tape.Identify(source);
        var filter = $"fps={fps}";
        if (count > 0)
        {
            var seconds = await VideoDuration(source, cancellation);
            fps = (count / seconds).ToString("G17", CultureInfo.InvariantCulture);
            var offset = (seconds / count / 2).ToString("G17", CultureInfo.InvariantCulture);
            filter = $"setpts=PTS-STARTPTS-({offset})/TB,tpad=stop_mode=clone:stop=-1,fps={fps}:start_time=0:round=up";
        }
        var target = grid ? tape.GridFrames : tape.Frames;
        var temp = target + ".tmp";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);
        try
        {
            var args = new List<string> { "-y", "-loglevel", "error", "-stats", "-i", source };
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
                if (source.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) args.AddRange(new[] { "-pix_fmt", "rgba" });
                if (count > 0) args.AddRange(new[] { "-frames:v", count.ToString(CultureInfo.InvariantCulture) });
                args.AddRange(new[] { "-start_number", "1", Path.Combine(temp, "frame-%d.png") });
            }
            if (await Tools.Run("ffmpeg", args, cancellation) != 0) throw new AppError("ffmpeg failed.");
            if (Tape.Identify(source) != identity) throw new AppError("Source changed during frame extraction.");
            GridState? gridState = grid ? new GridState { Columns = columns, Rows = rows } : null;
            VhsState? regular = null;
            int[]? expected = null;
            for (int i = 0; i < tiles; i++)
            {
                var state = new VhsState { Source = identity, Fps = fps! };
                var col = grid ? i % columns + 1 : 0;
                var row = grid ? i / columns + 1 : 0;
                var t = new Target(grid ? $"tile-{col}-{row}" : "regular", temp, "", state, col, row);
                var files = FindFrames(t);
                var numbers = files.Keys.ToArray();
                if (numbers.Length == 0 || (count > 0 && numbers.Length != count)
                    || !numbers.SequenceEqual(Enumerable.Range(1, numbers.Length))
                    || (expected != null && !numbers.SequenceEqual(expected)))
                    throw new AppError("FFmpeg did not produce the expected sequence of frames.");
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
            Console.WriteLine($"Created {expected!.Length} frames{(grid ? $" per tile ({columns} x {rows})" : "")}.");
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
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
        NoPositionals(o);
        int batch = o.PositiveInt("batch", 3);
        int timeout = o.PositiveInt("timeout", 180);
        using var lk = tape.Lock();
        var targets = o.Has("grid") ? tape.GridTargets().ToArray() : new[] { tape.Regular() };
        if (o.Has("grid")) CheckGrid(targets);
        var files = targets.Select(t => VerifyFrames(t, cancellation)).ToArray();
        if (files.All(f => f.Count == 0)) throw new AppError("No frames to upload.");
        if (o.Has("grid")) Directory.CreateDirectory(tape.GridIds);
        bool reupload = o.Has("reupload");
        bool allUploaded = targets.All(t => t.State.Frames.Values.All(f => f.ImageId != null));
        if (reupload && !allUploaded)
            throw new AppError("Current upload is incomplete. Run upload without --reupload to finish or resume it.");
        if (!reupload && allUploaded)
        {
            foreach (var target in targets) Export(target);
            tape.Save();
            Console.WriteLine("All frames already uploaded. ID lists are ready. Use upload --reupload to upload again.");
            return;
        }
        using var client = CreateClient(o, cancellation);
        var user = await client.AuthenticatedUserId();
        if (reupload)
        {
            cancellation.ThrowIfCancellationRequested();

            // Invalidate only the selected mode's exports before saving new checkpoints.
            // If interrupted before Save(), normal upload can restore the old ID lists.
            foreach (var target in targets) File.Delete(target.IdsFile);
            foreach (var target in targets)
            {
                var state = target.State;
                foreach (var number in state.Frames.Keys.ToArray())
                    state.Frames[number] = new FrameEntry { Sha256 = state.Frames[number].Sha256 };
                state.UserId = user;
                state.Completed = false;
            }
            tape.Save();
            Console.WriteLine($"Reuploading {files.Sum(f => f.Count)} existing frame(s). Existing Roblox assets will not be deleted.");
        }
        for (int i = 0; i < targets.Length; i++)
        {
            var t = targets[i];
            Console.WriteLine($"{t.Label} ({i+1}/{targets.Length})");
            if (t.State.Frames.Values.All(f => f.ImageId != null))
            {
                Export(t);
                tape.Save();
                continue;
            }
            await UploadFrames(tape, t, files[i], t.State, client, user, batch, timeout, cancellation);
        }
    }

    static async Task UploadFrames(Tape tape, Target target, SortedDictionary<int, string> files, VhsState state,
        RobloxClient client, string userId, int batchSize, int timeout, CancellationToken cancellation)
    {
        if (state.UserId != userId)
        {
            if (state.UserId != null)
            {
                // Operations/decals still in flight belong to the old account, so they are submitted again with this one.
                var reset = 0;
                foreach (var f in state.Frames.Values)
                {
                    if (f.ImageId != null || (f.UserId ?? state.UserId) == userId) continue;
                    if (f.Operation == null && f.DecalId == null && !f.Submitting) continue;
                    f.Operation = null; f.DecalId = null; f.Submitting = false; f.UserId = null;
                    reset++;
                }
                Console.WriteLine($"Account changed ({state.UserId} -> {userId}). Finished frames are kept, remaining ones upload with the new account" +
                                  (reset > 0 ? $" ({reset} unfinished frame(s) resubmitted)." : "."));
            }
            state.UserId = userId;
            tape.Save();
        }

        var gate = new object();
        void ShowUploadProgress()
        {
            var submitted = state.Frames.Values.Count(f => f.Operation != null || f.DecalId != null || f.ImageId != null);
            var assets = state.Frames.Values.Count(f => f.DecalId != null || f.ImageId != null);
            var images = state.Frames.Values.Count(f => f.ImageId != null);
            Ui.Bar($"Submitted {submitted}/{state.Count} | Assets {assets}/{state.Count} | Image IDs", images, state.Count);
        }

        void Save(int number, Action<FrameEntry> change)
        {
            lock (gate)
            {
                change(state.Frames[number]);
                tape.Save();
                ShowUploadProgress();
            }
        }

        var pending = files.Keys.Where(n => state.Frames[n].ImageId == null).ToList();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<(int Frame, string Message)>();

        async Task<bool> Run(int number)
        {
            try
            {
                await UploadFrame(client, state, number, files[number], Save, timeout, cancellation);
                return true;
            }
            catch (Exception e) when (e is AppError or IOException or KeyNotFoundException)
            {
                errors.Enqueue((number, e.Message));
                return false;
            }
        }

        ShowUploadProgress();
        foreach (var batch in pending.Chunk(batchSize))
        {
            cancellation.ThrowIfCancellationRequested();
            var results = await Task.WhenAll(batch.Select(Run));
            if (!results.All(r => r))
            {
                Ui.End();
                foreach (var failure in errors.OrderBy(e => e.Frame))
                    Console.Error.WriteLine($"{target.Label} frame {failure.Frame}: {failure.Message}");
                throw new AppError($"{errors.Count} frame(s) failed. Progress is saved; run upload again to resume.");
            }
        }
        Ui.End();

        lock (gate) { Export(target); tape.Save(); }
        Console.WriteLine($"Done: {state.Count} image IDs saved to {target.IdsFile}");
    }

    static async Task UploadFrame(RobloxClient client, VhsState state, int number, string file,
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
            save(number, e => { e.Submitting = true; e.UserId = state.UserId; });
            string operation;
            try
            {
                operation = await client.Submit(state.UserId!, Path.GetFileName(file), data);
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

    static async Task<Dictionary<string, bool?>> CheckModeration(RobloxClient client, IEnumerable<string> imageIds)
    {
        var list = imageIds.Distinct().ToList();
        var results = new Dictionary<string, bool?>();
        var done = 0;
        Ui.Bar("Checking moderation", 0, list.Count);
        foreach (var chunk in list.Chunk(20))
        {
            var response = await client.Moderation(chunk);
            if (response.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var item in data.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var a) ? a.ToString()
                           : item.TryGetProperty("assetId", out var b) ? b.ToString() : "";
                    if (id.Length > 0)
                    {
                        var verdict = Classify(item);
                        results[id] = verdict;
                    }
                }
            foreach (var id in chunk) results.TryAdd(id, null);
            done += chunk.Length;
            Ui.Bar("Checking moderation", done, list.Count);
        }
        return results;
    }

    // Store the latest verdict, including pending results, so old answers do not stay cached.
    static void ApplyModeration(VhsState state, Dictionary<string, bool?> results)
    {
        foreach (var entry in state.Frames.Values)
            if (entry.ImageId != null && results.TryGetValue(entry.ImageId, out var verdict))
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
        if (ids.Length == 0) { Console.WriteLine("No uploaded images to check."); return; }
        using var client = CreateClient(o, cancellation);
        var verdicts = await CheckModeration(client, ids);
        Ui.End();
        foreach (var target in targets) ApplyModeration(target.State, verdicts);
        var gridRejected = grid.SelectMany(t => t.State.Frames)
            .Where(f => f.Value.ImageId != null && f.Value.Moderated == true).Select(f => f.Key).ToHashSet();
        var removed = new List<(Target Target, int Number, int Index, string? ImageId, bool Rejected)>();
        foreach (var target in targets)
        {
            int index = 0;
            foreach (var (n, frame) in target.State.Frames.OrderBy(f => f.Key))
            {
                bool reject = frame.ImageId != null && frame.Moderated == true;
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
        if (removed.Count == 0) { Console.WriteLine("No moderated frames found."); }
        else
        {
            tape.FinishDeletion();
            Console.WriteLine($"{"Index",7}  {"Frame",-30} {"Image ID",-18} Reason");
            foreach (var item in removed.OrderBy(r => r.Target.IsGrid).ThenBy(r => r.Number)
                         .ThenBy(r => r.Target.Row).ThenBy(r => r.Target.Column))
                Console.WriteLine($"{item.Index,7}  {item.Target.FileName(item.Number),-30} {item.ImageId ?? "-",-18} {(item.Rejected ? "Moderated" : "Grid synchronization")}");
            Console.WriteLine($"Removed {removed.Count} PNGs / state entries; {gridRejected.Count} grid frame positions.");
        }
        Console.WriteLine($"Checked {ids.Length} unique IDs: {verdicts.Count(x => x.Value == false)} approved, {verdicts.Count(x => x.Value == true)} moderated, {verdicts.Count(x => x.Value == null)} pending/unknown.");
    }

    static async Task Status(Tape tape, Options o, CancellationToken cancellation)
    {
        NoPositionals(o);
        using var lk = tape.Lock();
        var targets = tape.AllTargets().ToArray();
        Console.WriteLine($"Tape: {tape.Name}");
        if (targets.Length == 0) { Console.WriteLine("No frames yet."); return; }
        var ids = targets.SelectMany(t => t.State.Frames.Values).Select(f => f.ImageId).OfType<string>().Distinct().ToArray();
        if (ids.Length > 0)
        {
            try
            {
                using var client = CreateClient(o, cancellation);
                var results = await CheckModeration(client, ids);
                foreach (var t in targets) ApplyModeration(t.State, results);
                tape.Save();
            }
            catch (Exception e) when (e is AppError or IOException or JsonException)
            { Console.Error.WriteLine("Moderation check unavailable: " + e.Message); }
            finally { Ui.End(); }
        }
        foreach (var t in targets)
        {
            var f = t.State.Frames.Values;
            var mode = t.IsGrid ? t.Label : "Regular";

            Console.WriteLine($"Mode: {mode}");
            Console.WriteLine($"{"Frames:",-12}{t.State.Count,5}");
            Console.WriteLine($"{"Approved:",-12}{f.Count(x => x.ImageId != null && x.Moderated == false),5}");
            Console.WriteLine($"{"Moderated:",-12}{f.Count(x => x.ImageId != null && x.Moderated == true),5}");
            Console.WriteLine($"{"Pending:",-12}{f.Count(x => x.ImageId != null && x.Moderated == null),5}");
            if (t != targets[^1]) Console.WriteLine();
        }
    }

    static async Task Copy(Tape tape, Options o, CancellationToken cancellation)
    {
        NoPositionals(o);
        using var lk = tape.Lock();
        var path = tape.Ids;
        if (o.Get("tile") is { } pair)
        {
            var (col, row) = Pair(pair);
            var target = tape.GridTargets().FirstOrDefault(t => t.Column == col && t.Row == row)
                ?? throw new AppError("Tile not found.");
            path = target.IdsFile;
        }
        if (!File.Exists(path)) throw new AppError("No exported image IDs. Run upload first.");
        if (!OperatingSystem.IsWindows()) throw new AppError("Clipboard copy requires Windows.");
        var clip = Path.Combine(Environment.SystemDirectory, "clip.exe");
        var psi = new ProcessStartInfo(clip) { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true };
        using var p = Process.Start(psi) ?? throw new AppError("Could not start clip.exe.");
        var text = await File.ReadAllTextAsync(path, cancellation);
        await p.StandardInput.WriteAsync(text.AsMemory(), cancellation);
        p.StandardInput.Close();
        await p.WaitForExitAsync(cancellation);
        if (p.ExitCode != 0) throw new AppError("Clipboard copy failed.");
        Console.WriteLine("Copied " + Path.GetFileName(path) + " to clipboard.");
    }
}
