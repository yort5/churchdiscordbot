using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ChurchDiscordBot.Bots;

// Where features keep data that must outlive a restart (game libraries,
// member directories): a Cloud Storage bucket ("Storage:Bucket"), or memory
// when there's no bucket (local runs, tests).
//
// Two programs write some of it - the bot on its VM and the verify page on
// Cloud Run both update a server's member directory - so every file has a
// version, and a write can say "only if it's still the version I read".
public interface IBotDataStore
{
    // Whether data survives a restart - features mention it when it doesn't.
    bool Durable { get; }

    // The file and its version; version 0 means there's no such file.
    Task<(byte[]? Data, long Version)> ReadAsync(string name, CancellationToken cancel = default);

    // Writes the file if it's still at `expectedVersion` (0: doesn't exist
    // yet) and returns its new version; null if someone else changed it first.
    Task<long?> TryWriteAsync(string name, byte[] data, long expectedVersion, CancellationToken cancel = default);
}

public sealed class MemoryBotDataStore : IBotDataStore
{
    private readonly ConcurrentDictionary<string, (byte[] Data, long Version)> _files = new();
    private readonly Lock _gate = new();

    public bool Durable => false;

    public Task<(byte[]? Data, long Version)> ReadAsync(string name, CancellationToken cancel = default) =>
        Task.FromResult(_files.TryGetValue(name, out var file) ? ((byte[]?)file.Data, file.Version) : (null, 0L));

    public Task<long?> TryWriteAsync(string name, byte[] data, long expectedVersion, CancellationToken cancel = default)
    {
        lock (_gate)
        {
            var current = _files.TryGetValue(name, out var file) ? file.Version : 0;
            if (current != expectedVersion) return Task.FromResult<long?>(null);
            _files[name] = (data, current + 1);
            return Task.FromResult<long?>(current + 1);
        }
    }
}

// Cloud Storage's JSON API over plain HTTP, signed in as the machine's own
// service account through the metadata server (Cloud Run and Compute Engine
// both have one) - no SDK, no key file. A file's version is its generation,
// and a conditional write is ifGenerationMatch. The service account needs
// Storage Object User on the bucket (Object Creator can't overwrite).
public sealed class CloudStorageBotDataStore(string bucket, HttpClient http) : IBotDataStore
{
    private const string TokenUrl = "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/token";
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTime _tokenExpiresUtc;

    public bool Durable => true;

    public override string ToString() => $"Cloud Storage bucket {bucket}";

    public async Task<(byte[]? Data, long Version)> ReadAsync(string name, CancellationToken cancel = default)
    {
        var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(bucket)}/o/{Uri.EscapeDataString(name)}?alt=media";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancel));
        using var response = await http.SendAsync(request, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return (null, 0);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Cloud Storage read of {name} failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancel)}");
        var generation = response.Headers.TryGetValues("x-goog-generation", out var values) && long.TryParse(values.FirstOrDefault(), out var g) ? g : 0;
        return (await response.Content.ReadAsByteArrayAsync(cancel), generation);
    }

    public async Task<long?> TryWriteAsync(string name, byte[] data, long expectedVersion, CancellationToken cancel = default)
    {
        var url = $"https://storage.googleapis.com/upload/storage/v1/b/{Uri.EscapeDataString(bucket)}/o" +
            $"?uploadType=media&name={Uri.EscapeDataString(name)}&ifGenerationMatch={expectedVersion}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(data) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancel));
        using var response = await http.SendAsync(request, cancel);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed) return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Cloud Storage write of {name} failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancel)}");
        // The new object's metadata; generation comes back as a string.
        using var written = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return long.Parse(written.RootElement.GetProperty("generation").GetString()!);
    }

    private async Task<string> TokenAsync(CancellationToken cancel)
    {
        await _tokenGate.WaitAsync(cancel);
        try
        {
            if (_token is not null && DateTime.UtcNow < _tokenExpiresUtc) return _token;
            using var request = new HttpRequestMessage(HttpMethod.Get, TokenUrl);
            request.Headers.Add("Metadata-Flavor", "Google");
            using var response = await http.SendAsync(request, cancel);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
            _token = body.RootElement.GetProperty("access_token").GetString();
            _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(body.RootElement.GetProperty("expires_in").GetInt32() - 60);
            return _token!;
        }
        finally
        {
            _tokenGate.Release();
        }
    }
}

// JSON files of one kind (a game library, a member directory), one per id,
// changed one at a time per file in this program. A change that loses a race
// with the other program is run again on the fresh file, so `use` may run
// more than once - it should only touch the object it's given.
//
// cache: keep files in memory between uses (fine when this program is the
// only writer). Without it, every use reads the file afresh, so changes made
// elsewhere show up straight away.
public sealed class JsonFileStore<T>(IBotDataStore store, Func<string, string> fileName, bool cache) where T : new()
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<string, (T Value, long Version)> _cached = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public bool Durable => store.Durable;

    // Runs `use` on the file's contents and saves them if it says they changed.
    public async Task<TResult> UseAsync<TResult>(string id, Func<T, (TResult Result, bool Changed)> use, CancellationToken cancel = default)
    {
        var name = fileName(id);
        var gate = _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancel);
        try
        {
            var fresh = !cache || !_cached.ContainsKey(name);
            for (var attempt = 1; ; attempt++)
            {
                if (fresh) _cached[name] = await LoadAsync(name, cancel);
                var (value, version) = _cached[name];
                var (result, changed) = use(value);
                if (!changed) return result;
                if (await store.TryWriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(value, Json), version, cancel) is { } newVersion)
                {
                    if (cache) _cached[name] = (value, newVersion);
                    else _cached.TryRemove(name, out _);
                    return result;
                }
                if (attempt == 5) throw new IOException($"{name} kept changing under us - gave up after {attempt} tries.");
                fresh = true;
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancel);
            }
        }
        catch
        {
            _cached.TryRemove(name, out _);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(T, long)> LoadAsync(string name, CancellationToken cancel)
    {
        var (data, version) = await store.ReadAsync(name, cancel);
        return (data is null ? new T() : JsonSerializer.Deserialize<T>(data, Json) ?? new T(), version);
    }
}
