using System.Globalization;
using AnimeRoll.Server.Api.Data;
using AnimeRoll.Server.Api.Downloads;
using AnimeRoll.Server.Api.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AnimeRoll.Server.Api.Library;

/// <param name="Mode">"whole" drops the decimals (1.1 → 1), "sequence" numbers them 1, 2, 3… in their current order, "offset" adds <paramref name="Offset"/>.</param>
/// <param name="Offset">For "offset": added to every number. For "sequence": the first number (default 1).</param>
/// <param name="Apply">false only previews the change.</param>
public sealed record RenumberRequest(string Mode, double? Offset = null, bool Apply = false);
public sealed record RenumberChange(int Id, double From, double To);

/// Renumbers all the (non-extra) episodes of one series in a single step, for releases that name them 1.1, 2.1… instead of 1, 2.
/// Files and subtitles are renamed with them. Nothing is touched when two episodes would end with the same number.
public static class RenumberEpisodes
{
    public static void MapRenumberEpisodes(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/library").WithTags("Library").RequireAuthorization();

        g.MapPost("/series/{id:int}/renumber", async (int id, RenumberRequest req, AppDb db, IOptions<AnimeRollOptions> o, CancellationToken ct) =>
        {
            var series = await db.Series.Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            var eps = series.Episodes.Where(e => !e.IsExtra).OrderBy(e => e.Number).ToList();
            if (eps.Count == 0) return Results.BadRequest(new { error = "La serie non ha episodi da rinumerare." });

            Dictionary<int, double> target;
            switch (req.Mode?.ToLowerInvariant())
            {
                case "whole": target = eps.ToDictionary(e => e.Id, e => Math.Floor(e.Number + 0.0005)); break;
                case "sequence":
                    var start = req.Offset ?? 1;
                    target = eps.Select((e, i) => (e.Id, N: start + i)).ToDictionary(x => x.Id, x => x.N); break;
                case "offset": target = eps.ToDictionary(e => e.Id, e => e.Number + (req.Offset ?? 0)); break;
                default: return Results.BadRequest(new { error = "Modalità sconosciuta." });
            }
            if (target.Values.Any(n => n < 0)) return Results.BadRequest(new { error = "Il numero risultante non può essere negativo." });
            var dup = target.Values.GroupBy(n => Math.Round(n, 3)).FirstOrDefault(x => x.Count() > 1);
            if (dup != null)
                return Results.Conflict(new { error = $"Due episodi finirebbero con il numero {dup.Key.ToString("0.##", CultureInfo.InvariantCulture)}." });
            var changes = eps.Where(e => Math.Abs(target[e.Id] - e.Number) > 0.001)
                .Select(e => new RenumberChange(e.Id, e.Number, target[e.Id])).ToList();
            if (!req.Apply || changes.Count == 0) return Results.Ok(new { applied = false, changes });

            // Two steps (to a temporary name, then to the final one) so numbers can swap or shift onto each other.
            var media = o.Value.MediaPath;
            var plan = new List<(Episode Ep, string Old, string Temp, string Final)>();
            foreach (var c in changes)
            {
                var ep = eps.First(e => e.Id == c.Id);
                var old = Path.Combine(media, ep.FilePath);
                var fin = Path.Combine(Path.GetDirectoryName(old)!, EditEpisode.FileName(series.Title, c.To, false));
                var tmp = Path.Combine(Path.GetDirectoryName(old)!, $"renumber-{ep.Id}.mp4");
                plan.Add((ep, old, tmp, fin));
            }
            var finals = plan.Select(p => p.Final).ToHashSet(StringComparer.Ordinal);
            var olds = eps.Where(e => changes.All(c => c.Id != e.Id)).Select(e => Path.Combine(media, e.FilePath)).ToHashSet(StringComparer.Ordinal);
            if (finals.Any(f => olds.Contains(f) || (File.Exists(f) && plan.All(p => p.Old != f))))
                return Results.Conflict(new { error = "Un file con il nuovo nome esiste già." });

            foreach (var p in plan.Where(p => File.Exists(p.Old))) { File.Move(p.Old, p.Temp); SubtitleFiles.MoveEpisode(p.Old, p.Temp); }
            foreach (var p in plan)
            {
                if (File.Exists(p.Temp)) { File.Move(p.Temp, p.Final); SubtitleFiles.MoveEpisode(p.Temp, p.Final); }
                p.Ep.Number = target[p.Ep.Id];
                p.Ep.FilePath = Path.GetRelativePath(media, p.Final);
            }
            series.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { applied = true, changes });
        });
    }
}
