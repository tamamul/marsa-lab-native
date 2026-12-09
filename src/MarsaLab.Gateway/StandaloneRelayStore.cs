using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed class StandaloneRelayStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IConfiguration config;
    private readonly string dataDirectory;
    private readonly ConcurrentDictionary<string, LabState> labs = new(StringComparer.OrdinalIgnoreCase);

    public StandaloneRelayStore(IConfiguration configuration, string directory)
    {
        config = configuration;
        dataDirectory = directory;
        Directory.CreateDirectory(dataDirectory);
    }

    public bool Enabled(string lab) => !string.IsNullOrWhiteSpace(config[$"Labs:{lab}:ClientToken"]);

    public bool IsLabOnline(string lab)
    {
        if (!labs.TryGetValue(lab, out var state)) return false;
        lock (state.Sync) return state.Clients.Values.Any(IsOnline);
    }

    public StandaloneReply HandleClient(string lab, string method, string path, IQueryCollection query,
        byte[] body, string ip)
    {
        var state = GetState(lab);
        lock (state.Sync)
        {
            if (method == "GET" && path == "/api/health")
                return Json(200, new { ok = true, mode = "standalone" });

            if (method == "POST" && path == "/api/heartbeat")
            {
                var req = Deserialize<HeartbeatRequest>(body);
                if (req is null || string.IsNullOrWhiteSpace(req.ClientId) ||
                    string.IsNullOrWhiteSpace(req.ComputerName) || req.ClientId.Length > 100 ||
                    req.ComputerName.Length > 100)
                    return Json(400, new { error = "ClientId dan ComputerName wajib diisi (maksimal 100 karakter)." });

                var id = req.ClientId.Trim();
                state.Clients[id] = new ClientStatus(id, req.ComputerName.Trim(), ip,
                    DateTimeOffset.UtcNow, "Online");
                var watch = state.Watching.TryGetValue(id, out var w) && w.UntilUtc > DateTimeOffset.UtcNow
                    ? w.Mode : null;
                return Json(200, new { ok = true, serverTime = DateTimeOffset.UtcNow, watch });
            }

            if (method == "GET" && path == "/api/commands/next")
            {
                var id = query["clientId"].ToString().Trim();
                if (id.Length == 0 || id.Length > 100) return Json(400, new { error = "clientId tidak valid." });
                var now = DateTimeOffset.UtcNow;
                var pending = state.Commands.Values
                    .Where(c => c.ClientId.Equals(id, StringComparison.OrdinalIgnoreCase) &&
                        (c.Status == "Pending" ||
                         (c.Status == "Delivered" &&
                          (c.LeaseUntilUtc == null || c.LeaseUntilUtc <= now))))
                    .OrderBy(c => c.CreatedUtc).Take(5).ToArray();

                var delivered = new List<LabCommand>();
                foreach (var c in pending)
                {
                    var updated = c with
                    {
                        Status = "Delivered",
                        Attempts = c.Attempts + 1,
                        LastDeliveredUtc = now,
                        LeaseUntilUtc = now.AddSeconds(90)
                    };
                    state.Commands[c.Id] = updated;
                    delivered.Add(updated);
                }

                if (delivered.Count > 0 && !Save(lab, state))
                {
                    foreach (var c in pending) state.Commands[c.Id] = c;
                    return Json(503, new { error = "Antrean gagal disimpan. Client diminta mencoba lagi." });
                }
                return Json(200, delivered);
            }

            if (method == "POST" && path.StartsWith("/api/commands/", StringComparison.Ordinal) && path.EndsWith("/result", StringComparison.Ordinal))
            {
                const string prefix = "/api/commands/";
                const string suffix = "/result";
                var id = path.Substring(prefix.Length, path.Length - prefix.Length - suffix.Length);
                var req = Deserialize<CommandResultRequest>(body);
                if (req is null || string.IsNullOrWhiteSpace(req.ClientId)) return Json(400, new { error = "Hasil perintah tidak valid." });
                if (!state.Commands.TryGetValue(id, out var old) ||
                    !old.ClientId.Equals(req.ClientId, StringComparison.OrdinalIgnoreCase))
                    return Json(404, new { error = "Perintah tidak ditemukan." });

                if (old.Status is "Berhasil" or "Gagal")
                    return Json(200, new { ok = true, alreadyFinalized = true });

                if (old.Status != "Delivered")
                    return Json(409, new { error = "Perintah belum dikirim ke Client." });

                var result = (req.Result ?? "").Trim();
                state.Commands[id] = old with
                {
                    Status = req.Success ? "Berhasil" : "Gagal",
                    Result = result[..Math.Min(result.Length, 500)],
                    LeaseUntilUtc = null
                };
                if (!Save(lab, state))
                {
                    state.Commands[id] = old;
                    return Json(503, new { error = "Hasil gagal disimpan. Client dapat mengirim ulang." });
                }
                return Json(200, new { ok = true });
            }

            if (method == "POST" && path.StartsWith("/api/screens/", StringComparison.Ordinal))
            {
                var id = path["/api/screens/".Length..];
                if (!state.Clients.ContainsKey(id)) return Json(404, new { error = "Client tidak ditemukan." });
                if (body.Length == 0 || body.Length > 2 * 1024 * 1024)
                    return Json(413, new { error = "Ukuran gambar tidak valid." });

                int.TryParse(query["w"].ToString(), out var width);
                int.TryParse(query["h"].ToString(), out var height);
                var mode = query["m"].ToString() == "full" ? "full" : "thumb";
                state.Screens[id] = new ScreenFrame(body, DateTimeOffset.UtcNow, width, height, mode);
                var watch = state.Watching.TryGetValue(id, out var wr) && wr.UntilUtc > DateTimeOffset.UtcNow
                    ? wr.Mode : null;
                return Json(200, new { watch, input = DrainInput(state, id) });
            }
        }
        return Json(404, new { error = "Endpoint Client tidak tersedia." });
    }

    public StandaloneReply HandleAdmin(string lab, string method, string path, IQueryCollection query,
        byte[] body)
    {
        var state = GetState(lab);
        lock (state.Sync)
        {
            var now = DateTimeOffset.UtcNow;
            if (method == "GET" && path == "/api/health")
                return Json(200, new { ok = true, app = "MarsaLab.Gateway", mode = "standalone" });

            if (method == "GET" && path == "/api/clients")
            {
                var clients = state.Clients.Values
                    .Select(c => c with { Status = IsOnline(c) ? "Online" : "Offline" })
                    .OrderBy(c => c.ComputerName, StringComparer.OrdinalIgnoreCase).ToArray();
                return Json(200, clients);
            }

            if (method == "GET" && path == "/api/summary")
            {
                var online = state.Clients.Values.Count(IsOnline);
                return Json(200, new { total = state.Clients.Count, online, offline = state.Clients.Count - online, serverTime = now });
            }

            if (method == "GET" && path == "/api/commands/recent")
                return Json(200, state.Commands.Values.OrderByDescending(c => c.CreatedUtc).Take(30).ToArray());

            if (method == "POST" && path == "/api/commands")
            {
                var req = Deserialize<CreateCommandRequest>(body);
                if (req is null || string.IsNullOrWhiteSpace(req.Type))
                    return Json(400, new { error = "Jenis perintah wajib diisi." });
                var allowed = new[] { "announce", "lock", "restart", "shutdown", "cancel-shutdown", "open-share", "open-url" };
                var type = req.Type.Trim().ToLowerInvariant();
                if (!allowed.Contains(type)) return Json(400, new { error = "Perintah tidak dikenal." });
                var message = (req.Message ?? "").Trim();
                if (type == "announce" && message.Length == 0) return Json(400, new { error = "Isi pengumuman wajib diisi." });
                if (message.Length > 300) return Json(400, new { error = "Pesan maksimal 300 karakter." });
                if (type == "open-url" && !(Uri.TryCreate(message, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
                    return Json(400, new { error = "Alamat harus diawali http:// atau https://" });

                var target = string.IsNullOrWhiteSpace(req.TargetClientId) ? "*" : req.TargetClientId.Trim();
                var picked = req.TargetClientIds?.Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var targets = state.Clients.Values.Where(c => IsOnline(c) &&
                    (picked is { Count: > 0 } ? picked.Contains(c.ClientId) :
                    target == "*" || target.Equals(c.ClientId, StringComparison.OrdinalIgnoreCase))).ToArray();
                var queued = new List<LabCommand>();
                foreach (var client in targets)
                {
                    var command = new LabCommand(Guid.NewGuid().ToString("N"), client.ClientId, type,
                        message, now, "Pending", "");
                    state.Commands[command.Id] = command;
                    queued.Add(command);
                }
                if (queued.Count > 0 && !Save(lab, state))
                {
                    foreach (var c in queued) state.Commands.TryRemove(c.Id, out _);
                    return Json(503, new { error = "Perintah gagal disimpan. Silakan coba kembali." });
                }
                return Json(200, new { ok = true, queued = queued.Count, command = type, targets = targets.Select(x => x.ComputerName).ToArray() });
            }

            if (method == "POST" && path == "/api/watch")
            {
                var req = Deserialize<WatchBody>(body);
                if (req is null) return Json(400, new { error = "Data kosong." });
                var mode = req.Mode == "full" ? "full" : "thumb";
                var until = now.AddSeconds(Math.Clamp(req.Seconds, 5, 30));
                var ids = req.ClientIds is { Length: > 0 } ? req.ClientIds : state.Clients.Keys.ToArray();
                foreach (var id in ids.Take(200))
                {
                    if (!state.Clients.ContainsKey(id)) continue;
                    var same = state.Watching.TryGetValue(id, out var old) && old.Mode == mode && old.UntilUtc > now;
                    if (!same) state.Inputs.TryRemove(id, out _);
                    state.Watching[id] = new WatchRequest(mode, until);
                }
                return Json(200, new { ok = true });
            }

            if (method == "GET" && path == "/api/screens")
            {
                var cutoff = now.AddSeconds(-30);
                var shots = state.Screens.Where(x => x.Value.Mode == "thumb" && x.Value.Utc > cutoff)
                    .ToDictionary(x => x.Key, x => new { t = x.Value.Utc, w = x.Value.Width, h = x.Value.Height,
                        jpg = Convert.ToBase64String(x.Value.Jpeg) });
                return Json(200, shots);
            }

            if (method == "GET" && path.StartsWith("/api/screens/", StringComparison.Ordinal))
            {
                var id = path["/api/screens/".Length..];
                return state.Screens.TryGetValue(id, out var frame) && frame.Utc > now.AddSeconds(-30)
                    ? Json(200, new { t = frame.Utc, w = frame.Width, h = frame.Height, mode = frame.Mode, jpg = Convert.ToBase64String(frame.Jpeg) })
                    : Json(404, new { error = "Gambar belum tersedia." });
            }

            if (method == "POST" && path.StartsWith("/api/control/", StringComparison.Ordinal))
            {
                var id = path["/api/control/".Length..];
                var events = Deserialize<InputEvent[]>(body);
                if (events is null || events.Length == 0 || events.Length > 60)
                    return Json(400, new { error = "Event tidak valid." });
                if (!(state.Watching.TryGetValue(id, out var watch) && watch.Mode == "full" && watch.UntilUtc > now))
                    return Json(400, new { error = "Buka tampilan besar dulu." });
                if (!state.Clients.TryGetValue(id, out var client) || !IsOnline(client))
                    return Json(404, new { error = "Client sedang offline." });
                var queue = state.Inputs.GetOrAdd(id, _ => new ConcurrentQueue<InputEvent>());
                if (queue.Count + events.Length > 200) return Json(429, new { error = "Antrean kontrol penuh." });
                foreach (var ev in events)
                {
                    if (!ValidInput(ev)) return Json(400, new { error = "Event input tidak valid." });
                    queue.Enqueue(ev);
                }
                return Json(200, new { queued = events.Length });
            }
        }
        return Json(404, new { error = "Endpoint Admin tidak tersedia." });
    }

    private LabState GetState(string lab) => labs.GetOrAdd(lab, Load);

    private LabState Load(string lab)
    {
        var state = new LabState();
        var file = StatePath(lab);
        try
        {
            if (!File.Exists(file)) return state;
            var saved = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(file), JsonOptions);
            if (saved is null) return state;
            foreach (var c in saved.Clients ?? []) state.Clients[c.ClientId] = c with { Status = "Offline" };
            foreach (var c in saved.Commands ?? []) state.Commands[c.Id] = c;
        }
        catch (Exception ex) { Console.Error.WriteLine($"[Standalone] Gagal memuat data {lab}: {ex.Message}"); }
        return state;
    }

    private bool Save(string lab, LabState state)
    {
        var temp = StatePath(lab) + ".tmp";
        try
        {
            var snapshot = new PersistedState(state.Clients.Values.ToArray(), state.Commands.Values.ToArray());
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(temp, json);
            File.Move(temp, StatePath(lab), true);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Standalone] Gagal menyimpan data {lab}: {ex.Message}");
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            return false;
        }
    }

    private string StatePath(string lab) => Path.Combine(dataDirectory, $"lab-{lab}.json");
    private static T? Deserialize<T>(byte[] body) =>
        body.Length == 0 ? default : JsonSerializer.Deserialize<T>(body, JsonOptions);
    private static StandaloneReply Json(int status, object value) =>
        new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions));
    private static bool IsOnline(ClientStatus c) => DateTimeOffset.UtcNow - c.LastSeenUtc <= TimeSpan.FromSeconds(45);
    private static bool ValidInput(InputEvent e) =>
        e.T is "move" or "down" or "up" or "wheel" or "text" or "key" &&
        double.IsFinite(e.X) && double.IsFinite(e.Y) &&
        e.X is >= 0 and <= 1 && e.Y is >= 0 and <= 1 &&
        (e.S?.Length ?? 0) <= 32 && (e.Mods?.Length ?? 0) <= 3;

    private static InputEvent[] DrainInput(LabState state, string id)
    {
        var list = new List<InputEvent>();
        if (state.Inputs.TryGetValue(id, out var queue))
            while (list.Count < 50 && queue.TryDequeue(out var ev)) list.Add(ev);
        return list.ToArray();
    }

    private sealed class LabState
    {
        public object Sync { get; } = new();
        public ConcurrentDictionary<string, ClientStatus> Clients { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, LabCommand> Commands { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ScreenFrame> Screens { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, WatchRequest> Watching { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, ConcurrentQueue<InputEvent>> Inputs { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record PersistedState(ClientStatus[]? Clients, LabCommand[]? Commands);
    private sealed record ClientStatus(string ClientId, string ComputerName, string IpAddress, DateTimeOffset LastSeenUtc, string Status);
    private sealed record LabCommand(
        string Id,
        string ClientId,
        string Type,
        string Message,
        DateTimeOffset CreatedUtc,
        string Status,
        string Result,
        int Attempts = 0,
        DateTimeOffset? LastDeliveredUtc = null,
        DateTimeOffset? LeaseUntilUtc = null);
    private sealed record ScreenFrame(byte[] Jpeg, DateTimeOffset Utc, int Width, int Height, string Mode);
    private sealed record WatchRequest(string Mode, DateTimeOffset UntilUtc);
    private sealed record HeartbeatRequest(string ClientId, string ComputerName);
    private sealed record CommandResultRequest(string ClientId, bool Success, string? Result);
    private sealed record CreateCommandRequest(string Type, string? TargetClientId, string? Message, string[]? TargetClientIds);
    private sealed record WatchBody(string[]? ClientIds, string? Mode, int Seconds = 15);
    private sealed record InputEvent(string T, double X, double Y, string? B, int Vk, string? S, string[]? Mods, int D);
}

public sealed record StandaloneReply(int Status, string ContentType, byte[] Body);
