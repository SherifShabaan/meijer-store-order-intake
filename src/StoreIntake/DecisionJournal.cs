using System.Text.Json;

namespace StoreIntake;

// The journal is both the local state store and the file channel for decision events.
public sealed class DecisionJournal : IDisposable
{
    private readonly string path;
    private readonly FileStream writerLock;
    private JournalEntry[] entries;

    public DecisionJournal(string path)
    {
        this.path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
        writerLock = File.Open(this.path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        try
        {
            entries = File.Exists(this.path)
                ? JsonSerializer.Deserialize<JournalEntry[]>(File.ReadAllBytes(this.path), JsonFormat.Options)
                    ?? throw new InvalidDataException("The decision journal cannot be null.")
                : [];
        }
        catch
        {
            writerLock.Dispose();
            throw;
        }
    }

    internal IEnumerable<JournalEntry> Entries => entries;

    internal void Commit(JournalEntry entry)
    {
        JournalEntry[] next = [.. entries, entry];
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, next, JsonFormat.Options);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
        entries = next;
    }

    public void Dispose() => writerLock.Dispose();
}
