using System.Text;
using System.Diagnostics;
using System.Text.Json;
using ZZZScannerNext.Core;

namespace ZZZScannerNext.Scanning;

// Single writer: only the ordered consumer may commit a result, after both guards.
internal sealed class ScanCheckpoint(string directory, Action<string, string> log) : IDisposable
{
    internal const string JournalName = "verified-items.jsonl";
    internal const string SnapshotName = "checkpoint.partial.json";
    private FileStream? journal;
    private bool journalFailed;
    private bool snapshotFailed;
    private int committed;
    private double journalMs;

    public void Commit(DriveDiscExport item, IEnumerable<DriveDiscExport> results)
    {
        committed++;
        if (!journalFailed)
        {
            try
            {
                var started = Stopwatch.GetTimestamp();
                journal ??= new FileStream(Path.Combine(directory, JournalName), FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read);
                var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(item, JsonDefaults.Wire) + "\n");
                journal.Write(line);
                journal.Flush();
                journalMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            catch (Exception ex) when (StorageError(ex))
            {
                // Never append to a potentially torn line. Snapshots and terminal export remain independent.
                journalFailed = true;
                log("SCAN_JOURNAL_ERROR", $"index={item.Index}, error={ex.GetType().Name}");
            }
        }
        if (committed % 25 == 0 || (journalFailed && committed % 5 == 1))
            Snapshot(results);
    }

    public void Snapshot(IEnumerable<DriveDiscExport> results)
    {
        if (committed == 0) return;
        try
        {
            var started = Stopwatch.GetTimestamp();
            var ordered = results.OrderBy(x => x.Index).ToArray();
            if (ordered.Length == 0) return;
            SaveAtomic(Path.Combine(directory, SnapshotName), ordered);
            snapshotFailed = false;
            log("SCAN_CHECKPOINT", FormattableString.Invariant($"items={ordered.Length}, lastIndex={ordered[^1].Index}, snapshotMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2}, journalTotalMs={journalMs:F2}"));
        }
        catch (Exception ex) when (StorageError(ex))
        {
            if (!snapshotFailed) log("SCAN_CHECKPOINT_ERROR", $"error={ex.GetType().Name}");
            snapshotFailed = true;
        }
    }

    public static void SaveAtomic(string path, IReadOnlyList<DriveDiscExport> items, bool overwrite = true)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, items, JsonDefaults.Write);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (StorageError(ex)) { }
        }
    }

    // A newline commits a record. Ignore only an unfinished tail, never corrupt interior data.
    internal static List<DriveDiscExport> ReadJournal(string directory)
        => ReadJournal(directory, []);

    private static List<DriveDiscExport> ReadJournal(string directory, List<DriveDiscExport> result)
    {
        using var input = new FileStream(Path.Combine(directory, JournalName), FileMode.Open,
            FileAccess.Read, FileShare.Read);
        using var data = new MemoryStream();
        input.CopyTo(data);
        var bytes = data.GetBuffer().AsMemory(0, checked((int)data.Length));
        while (!bytes.IsEmpty)
        {
            var end = bytes.Span.IndexOf((byte)'\n');
            if (end < 0) break;
            using var record = JsonDocument.Parse(bytes[..end]);
            AddVerified(record.RootElement, result);
            bytes = bytes[(end + 1)..];
        }
        if (result.Count == 0) throw new InvalidDataException("没有完整的已确认记录。");
        return result;
    }

    private static void AddVerified(JsonElement record, List<DriveDiscExport> items)
    {
        var previous = items.Count == 0 ? 0 : items[^1].Index;
        items.Add(RecoveredDisc.Read(record, previous));
    }

    public static string Recover(string directory) => Recover(directory, out _);

    // Parse one complete object at a time. A later syntax error invalidates
    // the snapshot as a source, but cannot erase a known prefix conflict.
    private static void ReadSnapshot(string path, List<DriveDiscExport> prefix)
    {
        var reader = new Utf8JsonReader(File.ReadAllBytes(path));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("快照格式错误。");
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            using var record = JsonDocument.ParseValue(ref reader);
            AddVerified(record.RootElement, prefix);
        }
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read() || prefix.Count == 0)
            throw new InvalidDataException("快照缺少完整记录。");
    }

    internal static string Recover(string directory, out string source)
    {
        List<DriveDiscExport>? journalItems = null, snapshot = null;
        var journalPrefix = new List<DriveDiscExport>();
        var snapshotPrefix = new List<DriveDiscExport>();
        Exception? invalidJournal = null;
        // A sharing violation may mean the active writer is still committing. Never fall back in that case.
        try { journalItems = ReadJournal(directory, journalPrefix); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException)
        {
            invalidJournal = ex;
        }
        try
        {
            ReadSnapshot(Path.Combine(directory, SnapshotName), snapshotPrefix);
            snapshot = snapshotPrefix;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException)
        {
            if (journalItems is null)
                throw new InvalidDataException($"日志和快照均无法恢复。{invalidJournal?.Message} {ex.Message}", ex);
        }
        if (journalPrefix.Count > 0 && snapshotPrefix.Count > 0)
        {
            foreach (var (a, b) in journalPrefix.Zip(snapshotPrefix))
            {
                if (a.Index != b.Index || !System.Text.Json.Nodes.JsonNode.DeepEquals(
                    JsonSerializer.SerializeToNode(a, JsonDefaults.Wire), JsonSerializer.SerializeToNode(b, JsonDefaults.Wire)))
                    throw new InvalidDataException($"日志与快照在第 {a.Index} 件存在冲突，未覆盖或拼接结果。");
            }
        }
        var useSnapshot = (snapshot?.Count ?? 0) > (journalItems?.Count ?? 0);
        var items = useSnapshot ? snapshot! : journalItems!;
        source = useSnapshot ? SnapshotName : JournalName;
        var path = Path.Combine(directory, "export.recovered.partial.json");
        SaveAtomic(path, items, overwrite: false);
        return path;
    }

    internal static bool StorageError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    public void Dispose()
    {
        try { journal?.Dispose(); }
        catch (Exception ex) when (StorageError(ex)) { log("SCAN_JOURNAL_ERROR", $"close={ex.GetType().Name}"); }
    }
}
