// Drives a running Fulfillment API over HTTP and reports throughput and latency, then checks that the
// guarantees held: nothing oversold, retries never duplicated, no negative stock. It behaves like a
// well-written client: a 503 (too much contention) is retried after Retry-After with the same key.
//
//   dotnet run --project tools/Fulfillment.LoadTest -- --url http://localhost:8080 --admin-key <key>
//
// With --admin-key it creates a tenant and key of its own, then its products, so it exercises the whole
// operator flow. Use --key to run as an existing tenant instead, or neither against an API in open mode.
//
// The API's rate limit has to be raised for this (it allows 60 requests a second per client by default):
//   Fulfillment__RateLimit__PerSecond=1000000 Fulfillment__RateLimit__Burst=1000000
// In GitHub Actions the results are also written to the job summary.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

var url = Arg("--url", "http://localhost:8080");
var seconds = int.Parse(Arg("--seconds", "20"), CultureInfo.InvariantCulture);
var clients = int.Parse(Arg("--clients", "32"), CultureInfo.InvariantCulture);
var label = Arg("--label", "");
var adminKey = Arg("--admin-key", "");
var apiKey = Arg("--key", "");

using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 512, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
using var http = new HttpClient(handler) { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(30) };
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var problems = new List<string>();
var failures = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
var retried = 0;
var report = new StringBuilder();

var root = await http.GetFromJsonAsync<JsonElement>("/", json);
var storage = root.TryGetProperty("storage", out var st) ? st.GetString() : "unknown";
var heading = $"Load test: {(label.Length > 0 ? label : storage)} storage, {clients} clients";
Console.WriteLine(heading);
report.AppendLine(CultureInfo.InvariantCulture, $"### {heading}").AppendLine();

var run = Guid.NewGuid().ToString("N")[..8];

if (adminKey.Length > 0)
{
    // Act as the operator onboarding a brand: a tenant, then a key for it.
    var tenant = $"load-{run}";
    var admin = new HttpRequestMessage(HttpMethod.Post, "/admin/tenants") { Content = JsonContent.Create(new { id = tenant, name = "Load test" }, options: json) };
    admin.Headers.Authorization = new("Bearer", adminKey);
    (await http.SendAsync(admin)).EnsureSuccessStatusCode();
    var keyReq = new HttpRequestMessage(HttpMethod.Post, $"/admin/tenants/{tenant}/keys") { Content = JsonContent.Create(new { name = "load-test" }, options: json) };
    keyReq.Headers.Authorization = new("Bearer", adminKey);
    using var keyRes = await http.SendAsync(keyReq);
    keyRes.EnsureSuccessStatusCode();
    apiKey = (await keyRes.Content.ReadFromJsonAsync<JsonElement>(json)).GetProperty("secret").GetString()!;
    report.AppendLine(CultureInfo.InvariantCulture, $"Ran as tenant `{tenant}`, created with the admin API.").AppendLine();
}
if (apiKey.Length > 0) http.DefaultRequestHeaders.Authorization = new("Bearer", apiKey);

// Products of its own: seven for steady traffic, and a fresh one per run for the hot-SKU test, so that
// starts from exactly 50 units whatever earlier runs left behind.
var skus = Enumerable.Range(1, 7).Select(i => $"LOAD-{i}").ToArray();
var Hot = $"HOT-{run}".ToUpperInvariant();
foreach (var sku in skus.Append(Hot))
    (await http.PutAsJsonAsync($"/v1/inventory/{sku}", new { name = $"Load test {sku}" }, json)).EnsureSuccessStatusCode();

/* ---------- 1. Sustained traffic: place an order, then read it back ---------- */

// Plenty of stock first, so this measures the normal path rather than backorders.
foreach (var sku in skus) (await Post($"/v1/inventory/{sku}/restock", new { quantity = 100_000 }, "loadtest-setup")).EnsureSuccessStatusCode();

var place = new Recorder();
var read = new Recorder();
var stop = DateTime.UtcNow.AddSeconds(seconds);
var sw = Stopwatch.StartNew();
await Task.WhenAll(Enumerable.Range(0, clients).Select(c => Task.Run(async () =>
{
    var client = $"load-{run}-{c}";
    var n = 0;
    while (DateTime.UtcNow < stop)
    {
        var sku = skus[(c + n) % skus.Length];
        var t = Stopwatch.GetTimestamp();
        using var res = await PlaceOrder(new { lines = new[] { new { sku, quantity = 1 } } }, client, $"{client}-{n++}");
        place.Add(t, res.StatusCode == HttpStatusCode.Created);
        if (res.StatusCode != HttpStatusCode.Created) continue;
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>(json)).GetProperty("id").GetString();
        t = Stopwatch.GetTimestamp();
        using var got = await Get($"/v1/orders/{id}", client);
        read.Add(t, got.IsSuccessStatusCode);
    }
})));
var elapsed = sw.Elapsed.TotalSeconds;

report.AppendLine("| Request | Count | Per second | p50 | p95 | p99 | Errors |").AppendLine("|---|---:|---:|---:|---:|---:|---:|");
report.AppendLine(place.Row("POST /v1/orders", elapsed)).AppendLine(read.Row("GET /v1/orders/{id}", elapsed)).AppendLine();
if (place.Errors > 0) problems.Add($"{place.Errors} order placements failed under sustained load ({Statuses()}).");

/* ---------- 2. Hot SKU: 200 simultaneous orders for 50 units ---------- */

(await Post($"/v1/inventory/{Hot}/restock", new { quantity = 50 }, "loadtest-setup")).EnsureSuccessStatusCode();
var start = await Item(Hot);
var target = start.Available;
var hot = new Recorder();
var outcomes = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
{
    var t = Stopwatch.GetTimestamp();
    using var res = await PlaceOrder(new { lines = new[] { new { sku = Hot, quantity = 1 } } }, $"hot-{run}-{i}", $"hot-{run}-{i}");
    hot.Add(t, res.StatusCode == HttpStatusCode.Created);
    return res.StatusCode == HttpStatusCode.Created ? (await res.Content.ReadFromJsonAsync<JsonElement>(json)).GetProperty("status").GetString() : $"HTTP {(int)res.StatusCode}";
})));
var after = await Item(Hot);
var allocated = outcomes.Count(s => s == "allocated");
var backordered = outcomes.Count(s => s == "backordered");
report.AppendLine(CultureInfo.InvariantCulture,
    $"**Hot SKU:** 200 simultaneous orders for the last {target} units of one SKU: **{allocated} allocated, {backordered} backordered**, {hot.Errors} errors; p99 {hot.P(0.99):0} ms. ")
    .AppendLine(CultureInfo.InvariantCulture, $"Reserved went from {start.Reserved} to {after.Reserved} (+{after.Reserved - start.Reserved}); available is {after.Available}.").AppendLine();
if (allocated != Math.Min(target, 200) || after.Reserved - start.Reserved != allocated || after.Available < 0)
    problems.Add($"Hot SKU: {allocated} allocated for {target} available, reserved +{after.Reserved - start.Reserved}, available {after.Available}.");
if (hot.Errors > 0) problems.Add($"Hot SKU: {hot.Errors} requests failed: {string.Join(", ", outcomes.Where(o => o?.StartsWith("HTTP", StringComparison.Ordinal) == true).Distinct())}.");

/* ---------- 3. Retry storm: 50 copies of one request with one key ---------- */

var storm = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(async () =>
{
    using var res = await PlaceOrder(new { lines = new[] { new { sku = skus[0], quantity = 1 } } }, $"storm-{run}", $"storm-{run}");
    return res.StatusCode == HttpStatusCode.Created ? (await res.Content.ReadFromJsonAsync<JsonElement>(json)).GetProperty("id").GetString() : $"HTTP {(int)res.StatusCode}";
})));
var distinct = storm.Distinct().ToList();
report.AppendLine(CultureInfo.InvariantCulture, $"**Retry storm:** 50 simultaneous copies of one request with one Idempotency-Key created **{distinct.Count} order{(distinct.Count == 1 ? "" : "s")}**.").AppendLine();
if (distinct.Count != 1 || distinct[0]!.StartsWith("HTTP", StringComparison.Ordinal)) problems.Add($"Retry storm: got {string.Join(", ", distinct)}.");

/* ---------- Invariants ---------- */

if (retried > 0)
    report.AppendLine(CultureInfo.InvariantCulture,
        $"**Contention:** {retried} time{(retried == 1 ? "" : "s")} the API answered 503 with Retry-After (a request lost the race for a stock row too often), and the client retried with the same Idempotency-Key, which can't create a duplicate.").AppendLine();

foreach (var item in (await http.GetFromJsonAsync<JsonElement>("/v1/inventory", json)).EnumerateArray())
    if (item.GetProperty("available").GetInt32() < 0 || item.GetProperty("reserved").GetInt32() < 0)
        problems.Add($"{item.GetProperty("sku").GetString()} has negative stock.");

report.AppendLine(problems.Count == 0 ? "Every check passed: nothing oversold, no duplicate orders, no negative stock." : "**Checks failed:**\n" + string.Join("\n", problems.Select(p => "- " + p))).AppendLine();
Console.WriteLine(report);
if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary) await File.AppendAllTextAsync(summary, report.ToString());
return problems.Count == 0 ? 0 : 1;

/* ---------- Helpers ---------- */

// Places an order the way a well-behaved client should: a 503 means "too much contention, retry", so
// wait for Retry-After and send the same request with the same Idempotency-Key, up to 3 times.
async Task<HttpResponseMessage> PlaceOrder(object body, string client, string key)
{
    for (var attempt = 1; ; attempt++)
    {
        var res = await Post("/v1/orders", body, client, key);
        if (res.StatusCode != HttpStatusCode.ServiceUnavailable || attempt > 3)
        {
            if (res.StatusCode != HttpStatusCode.Created) failures.AddOrUpdate((int)res.StatusCode, 1, (_, c) => c + 1);
            return res;
        }
        Interlocked.Increment(ref retried);
        var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
        res.Dispose();
        await Task.Delay(wait);
    }
}

string Statuses() => string.Join(", ", failures.OrderBy(f => f.Key).Select(f => $"HTTP {f.Key} × {f.Value}"));

Task<HttpResponseMessage> Post(string path, object body, string client, string? key = null)
{
    var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: json) };
    req.Headers.Add("X-Client-Id", client);
    if (key is not null) req.Headers.Add("Idempotency-Key", key);
    return http.SendAsync(req);
}

Task<HttpResponseMessage> Get(string path, string client)
{
    var req = new HttpRequestMessage(HttpMethod.Get, path);
    req.Headers.Add("X-Client-Id", client);
    return http.SendAsync(req);
}

async Task<(int Reserved, int Available)> Item(string sku)
{
    var e = await http.GetFromJsonAsync<JsonElement>($"/v1/inventory/{sku}", json);
    return (e.GetProperty("reserved").GetInt32(), e.GetProperty("available").GetInt32());
}

string Arg(string name, string fallback)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}

/// <summary>Collects request latencies from many threads.</summary>
sealed class Recorder
{
    readonly List<double> _ms = [];
    readonly Lock _gate = new();
    int _errors;
    public int Errors => _errors;

    public void Add(long started, bool ok)
    {
        var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        lock (_gate) _ms.Add(ms);
        if (!ok) Interlocked.Increment(ref _errors);
    }

    public double P(double q)
    {
        lock (_gate)
        {
            if (_ms.Count == 0) return 0;
            var sorted = _ms.Order().ToList();
            return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
        }
    }

    public string Row(string name, double seconds)
    {
        int n; lock (_gate) n = _ms.Count;
        return string.Create(CultureInfo.InvariantCulture, $"| `{name}` | {n:N0} | {n / seconds:N0} | {P(0.5):0.0} ms | {P(0.95):0.0} ms | {P(0.99):0.0} ms | {_errors} |");
    }
}
