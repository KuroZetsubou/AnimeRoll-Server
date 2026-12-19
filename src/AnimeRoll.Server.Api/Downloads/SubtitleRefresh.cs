using AnimeRoll.Server.Api.Auth;
using AnimeRoll.Server.Api.Data;
using AnimeRoll.Server.Api.Library;
using AnimeRoll.Server.Api.Options;
using AnimeRoll.Server.Api.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AnimeRoll.Server.Api.Downloads;

/// <param name="Source">Provider id (e.g. crunchyroll) that can fetch subtitles on their own.</param>
/// <param name="SeriesRef">The provider's reference for the same series (a search result "ref").</param>
/// <param name="Season">When the provider's series has several seasons: the one that matches this library series.</param>
/// <param name="EpisodeId">With <paramref name="EpisodeRef"/>: give just this library episode the subtitles of that exact remote episode.</param>
/// <param name="EpisodeRef">The provider's reference of one remote episode (from its episode list).</param>
public sealed record SubtitleRefreshRequest(string Source, string SeriesRef, string? Season = null, int? EpisodeId = null, string? EpisodeRef = null);

/// "Aggiorna sottotitoli": gives episodes already in the library the original ASS subtitles from a source, without
/// downloading the video again. Each episode is one job in the download queue, so the apps show progress and errors.
public static class SubtitleRefresh
{
    public const string Source = "subtitles";

    private static string? SeasonOf(SourceEpisode e) => e.Extra?.GetValueOrDefault("season");

    public static void MapSubtitleRefresh(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/library").WithTags("Library").RequireAuthorization();

        g.MapPost("/series/{id:int}/subtitles", async (int id, SubtitleRefreshRequest req, HttpContext ctx, AppDb db, DownloadQueue queue,
            ProviderRegistry reg, CancellationToken ct) =>
        {
            if (reg.Get(req.Source) is not { Enabled: true, CanSubtitles: true } provider)
                return Results.BadRequest(new { error = "Questa fonte non può scaricare solo i sottotitoli." });
            var series = await db.Series.FindAsync([id], ct);
            if (series is null) return Results.NotFound();
            var jobs = new List<DownloadJob>();
            var missing = new List<double>();
            DownloadJob NewJob(Episode ep, string remoteRef)
            {
                var job = new DownloadJob
                {
                    RequestedBy = ctx.User.UserId(), Source = Source, SourceRef = $"{ep.Id}|{req.Source}|{remoteRef}",
                    SeriesTitle = series.Title, AniListId = series.AniListId, EpisodeNumber = ep.Number,
                    Message = "In coda per i sottotitoli",
                };
                db.Downloads.Add(job);
                jobs.Add(job);
                return job;
            }

            // One episode picked by hand: no numbers to match, the user chose the exact pair.
            if (req.EpisodeId is { } epId && !string.IsNullOrWhiteSpace(req.EpisodeRef))
            {
                var one = await db.Episodes.FirstOrDefaultAsync(e => e.Id == epId && e.SeriesId == id, ct);
                if (one is null) return Results.NotFound();
                NewJob(one, req.EpisodeRef);
                await db.SaveChangesAsync(ct);
                await queue.EnqueueAsync(jobs[0].Id);
                return Results.Accepted("/api/downloads", new { queued = 1, notFound = missing });
            }

            var eps = await db.Episodes.Where(e => e.SeriesId == id && !e.IsExtra).OrderBy(e => e.Number).ToListAsync(ct);
            var remote = await provider.EpisodesAsync(req.SeriesRef, ct);

            // Several seasons share the same episode numbers: ask which one this series is.
            var seasons = remote.Select(SeasonOf).OfType<string>().Distinct().ToList();
            if (seasons.Count > 1)
            {
                if (!seasons.Contains(req.Season ?? ""))
                    return Results.Ok(new { queued = 0, notFound = missing, seasons });
                remote = remote.Where(r => SeasonOf(r) == req.Season).ToList();
            }
            // A season that keeps counting from the previous one (13, 14…) while the library starts again at 1.
            var numbers = remote.Where(r => r.Number != null).Select(r => r.Number!.Value).ToList();
            var shift = 0.0;
            if (numbers.Count > 0 && numbers.Min() > 1 && !eps.Any(e => numbers.Any(n => Math.Abs(n - e.Number) < 0.001)))
                shift = Math.Floor(numbers.Min()) - 1;

            foreach (var ep in eps)
            {
                var match = remote.FirstOrDefault(r => r.Number is { } n && Math.Abs(n - shift - ep.Number) < 0.001);
                if (match is null) { missing.Add(ep.Number); continue; }
                NewJob(ep, match.Ref);
            }
            await db.SaveChangesAsync(ct);
            foreach (var j in jobs) await queue.EnqueueAsync(j.Id);
            return Results.Accepted("/api/downloads", new { queued = jobs.Count, notFound = missing });
        });
    }

    /// Runs one queued job: fetch the files, convert, replace the episode's subtitle tracks. Returns the message shown in the app.
    public static async Task<string> RunAsync(IServiceProvider services, string sourceRef, string workDir, CancellationToken ct)
    {
        var parts = sourceRef.Split('|', 3);
        if (parts.Length != 3 || !int.TryParse(parts[0], out var episodeId)) throw new InvalidOperationException("Richiesta sottotitoli non valida.");
        var db = services.GetRequiredService<AppDb>();
        var options = services.GetRequiredService<IOptions<AnimeRollOptions>>().Value;
        var provider = services.GetRequiredService<ProviderRegistry>().Get(parts[1])
                       ?? throw new InvalidOperationException($"Fonte sconosciuta: {parts[1]}");
        var ep = await db.Episodes.FindAsync([episodeId], ct) ?? throw new InvalidOperationException("Episodio non trovato.");
        var mp4 = Path.Combine(options.MediaPath, ep.FilePath);
        if (!File.Exists(mp4)) throw new InvalidOperationException("Il file dell'episodio non esiste più sul server.");

        var fetched = await provider.FetchSubtitlesAsync(parts[2], workDir, ct);
        var root = Path.GetFullPath(workDir) + Path.DirectorySeparatorChar;
        var tracks = new List<(SubtitleTrack Track, string TempPath)>();
        foreach (var f in fetched)
        {
            var path = Path.GetFullPath(Path.Combine(workDir, f.Path));
            if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path)) continue;   // plugins stay inside their folder
            if (!f.Format.Equals("ass", StringComparison.OrdinalIgnoreCase)) continue;
            var i = tracks.Count;
            var vtt = Path.Combine(workDir, $"s{i}.vtt");
            var text = await File.ReadAllTextAsync(path, ct);
            await File.WriteAllTextAsync(vtt, AssSubtitles.ToWebVtt(text), ct);
            File.Copy(path, Path.ChangeExtension(vtt, ".ass"), overwrite: true);
            tracks.Add((new SubtitleTrack(i, Path.GetFileName(vtt), f.Language, f.Title, f.IsDefault, f.Forced), vtt));
        }
        if (tracks.Count == 0) throw new InvalidOperationException("La fonte non ha restituito sottotitoli ASS per questo episodio.");

        SubtitleFiles.MoveNextTo(mp4, tracks);
        return $"{tracks.Count} sottotitoli aggiornati";
    }
}
