using System.Text.Json;

internal sealed class CommandJournal
{
    private readonly string path;
    private readonly Dictionary<string, JournalEntry> entries = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public CommandJournal()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "MarsaLab", "RemoteClient");

        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, "command-journal.json");

        if (File.Exists(path))
        {
            var loaded = JsonSerializer.Deserialize<List<JournalEntry>>(
                File.ReadAllText(path), Options)
                ?? throw new InvalidDataException("Journal kosong atau tidak valid.");

            foreach (var entry in loaded)
                entries[entry.Id] = entry;
        }

        // Proses yang berhenti ketika Running tidak boleh dieksekusi ulang.
        var recovered = false;
        foreach (var entry in entries.Values.Where(x => x.Status == "Running").ToArray())
        {
            entries[entry.Id] = entry with
            {
                Status = "PendingReport",
                Success = false,
                Result = "Hasil tidak pasti: Client berhenti ketika menjalankan perintah. Demi mencegah duplikasi, perintah tidak dijalankan ulang."
            };
            recovered = true;
        }

        if (recovered && !Save())
            throw new IOException("Gagal menyimpan pemulihan journal. Client tidak dijalankan demi keamanan.");
    }

    public bool TryBegin(string id)
    {
        if (entries.ContainsKey(id)) return false;

        entries[id] = new JournalEntry(
            id, "Running", false, "", DateTimeOffset.UtcNow);

        if (Save()) return true;

        entries.Remove(id);
        return false;
    }

    public bool Complete(string id, bool success, string result)
    {
        if (!entries.TryGetValue(id, out var old)) return false;

        entries[id] = old with
        {
            Status = "PendingReport",
            Success = success,
            Result = result.Length > 500 ? result[..500] : result
        };

        // Jika gagal, status tetap tersimpan di memori dan akan dicoba lagi.
        return Save();
    }

    public JournalEntry[] PendingReports() =>
        entries.Values.Where(x => x.Status == "PendingReport")
            .OrderBy(x => x.CreatedUtc).ToArray();

    public bool EnsureSaved() => Save();

    public bool MarkReported(string id)
    {
        if (!entries.TryGetValue(id, out var old)) return false;

        entries[id] = old with { Status = "Reported" };

        // Simpan status Reported. Jika gagal, server boleh menerima laporan
        // yang sama lagi; endpoint Gateway harus idempotent.
        Prune();
        return Save();
    }

    private void Prune()
    {
        if (entries.Count <= 1000) return;

        var remove = entries.Values
            .Where(x => x.Status == "Reported")
            .OrderBy(x => x.CreatedUtc)
            .Take(entries.Count - 1000)
            .ToArray();

        foreach (var entry in remove)
            entries.Remove(entry.Id);
    }

    private bool Save()
    {
        var temp = path + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(entries.Values.ToArray(), Options);
            File.WriteAllText(temp, json);
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Journal gagal disimpan: {ex.Message}");
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            return false;
        }
    }

    internal sealed record JournalEntry(
        string Id,
        string Status,
        bool Success,
        string Result,
        DateTimeOffset CreatedUtc);
}
