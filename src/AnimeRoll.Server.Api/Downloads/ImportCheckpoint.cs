using System.Globalization;
using System.Text.Json;

namespace AnimeRoll.Server.Api.Downloads;

/// One downloaded file on its way into the library.
public sealed class CheckpointFile
{
    /// The downloaded original (absolute path), deleted only once the episode is registered.
    public required string Source { get; set; }
    public required double Number { get; set; }
    /// The file that plays on Apple devices, ready to move: a converted copy, or Source itself. Set with Target.
    public string? Converted { get; set; }
    /// Where it goes, relative to the library.
    public string? Target { get; set; }
    public bool Done { get; set; }
    public int? EpisodeId { get; set; }
}

/// What a download job has already done, kept in its work folder as checkpoint.json: after a restart or a pause
/// nothing is downloaded or converted again. Imports without a work folder use one that only lives in memory.
public sealed class ImportCheckpoint
{
    private const string FileName = "checkpoint.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public int Version { get; set; } = 1;
    public int? SeriesId { get; set; }
    public List<CheckpointFile> Files { get; set; } = [];

    public static ImportCheckpoint? Load(string workDir)
    {
        var path = Path.Combine(workDir, FileName);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ImportCheckpoint>(File.ReadAllText(path), Json); }
        catch (JsonException) { return null; }
    }

    public void Save(string workDir)
    {
        var path = Path.Combine(workDir, FileName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// The plan for a finished download. After a second download of the same job, episodes already
    /// imported (matched by number) stay done.
    public static ImportCheckpoint For(IReadOnlyList<string> files, double? episodeNumber, ImportCheckpoint? previous = null)
    {
        var plan = new ImportCheckpoint { SeriesId = previous?.SeriesId };
        var kept = previous?.Files.Where(f => f.Done || f.Target != null).ToList() ?? [];
        plan.Files.AddRange(kept);
        foreach (var file in files)
        {
            if (previous != null && file.EndsWith(".remux.mp4", StringComparison.OrdinalIgnoreCase)) continue;   // our own leftover
            var number = files.Count == 1 && episodeNumber != null
                ? episodeNumber.Value
                : MediaPipeline.GuessEpisodeNumber(file) ?? episodeNumber ?? 0;
            var old = kept.Find(f => f.Number == number);
            if (old is null) plan.Files.Add(new CheckpointFile { Source = file, Number = number });
            else
            {
                kept.Remove(old);
                if (old.Done) old.Source = file;   // downloaded again: deleted without converting it
            }
        }
        return plan;
    }

    /// False when a file still to import has disappeared: the job has to download again.
    public bool CanResume(string mediaPath) => Files.Count > 0 && Files.All(f => f.Done || File.Exists(f.Source)
        || (f.Target != null && (File.Exists(f.Converted) || File.Exists(Path.Combine(mediaPath, f.Target)))));

    /// Two files with the same number (e.g. two seasons in one pack) would overwrite each other, and the
    /// originals are deleted as they are imported: refuse before touching anything.
    public void EnsureDistinctNumbers()
    {
        var clashes = Files.GroupBy(f => f.Number).Where(g => g.Count() > 1).Select(g => g.Key).Order().ToList();
        if (clashes.Count > 0)
            throw new InvalidOperationException("Più file hanno lo stesso numero di episodio ("
                + string.Join(", ", clashes.Take(5).Select(n => n.ToString("0.##", CultureInfo.InvariantCulture)))
                + (clashes.Count > 5 ? "…" : "") + "): forse il pacchetto contiene più stagioni. Importale una alla volta; nessun file è stato toccato.");
    }
}
