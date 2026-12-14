using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeRoll.Server.Api.AniList;
using AnimeRoll.Server.Api.Data;
using AnimeRoll.Server.Api.Providers;
using Microsoft.EntityFrameworkCore;

namespace AnimeRoll.Server.Api.Library;

/// <param name="Source">"anilist", "mal" or "crunchyroll".</param>
/// <param name="Ref">Crunchyroll only: the series picked in the plugin's search results.</param>
/// <param name="Season">Crunchyroll only: which season, when the series has more than one.</param>
public sealed record EpisodeTitlesRequest(string Source, string? Ref = null, string? Season = null);

/// <param name="Seasons">Set (and nothing changed) when the request must be repeated with one of these seasons.</param>
public sealed record EpisodeTitlesResult(int Updated, List<double> Missing, List<string>? Seasons = null);

/// Names the episodes of a series after AniList, MyAnimeList or Crunchyroll. Names typed by hand are never replaced,
/// and extras have no counterpart online.
public static partial class EpisodeTitles
{
    public static void MapEpisodeTitles(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/library").WithTags("Library").RequireAuthorization();

        g.MapPost("/series/{id:int}/episode-titles", async (int id, EpisodeTitlesRequest req, AppDb db, AniListClient aniList,
            JikanClient jikan, ProviderRegistry providers, ILoggerFactory lf, CancellationToken ct) =>
        {
            var series = await db.Series.Include(s => s.Episodes).FirstOrDefaultAsync(s => s.Id == id, ct);
            if (series is null) return Results.NotFound();
            IResult Fail(string error) => Results.BadRequest(new { error });

            var source = req.Source?.ToLowerInvariant();
            List<(double Number, string Title)> found;
            try
            {
                switch (source)
                {
                    case "anilist":
                        if (series.AniListId is not { } alId) return Fail("La serie non è collegata ad AniList.");
                        found = (await aniList.StreamingEpisodeTitlesAsync(alId, ct)).Select(Parse).OfType<(double, string)>().ToList();
                        break;
                    case "mal":
                        if (series.AniListId is not { } linked) return Fail("La serie non è collegata ad AniList.");
                        if ((await aniList.MediaAsync(linked, ct))?.MalId is not { } malId) return Fail("Questo titolo non è su MyAnimeList.");
                        found = await jikan.EpisodesAsync(malId, ct);
                        break;
                    case "crunchyroll":
                        if (providers.Get("crunchyroll") is not { Enabled: true, CanListEpisodes: true } plugin)
                            return Fail("Il plugin Crunchyroll non è disponibile.");
                        if (string.IsNullOrWhiteSpace(req.Ref)) return Fail("Scegli la serie su Crunchyroll.");
                        var all = await plugin.EpisodesAsync(req.Ref, ct);
                        var seasons = all.Select(Season).OfType<string>().Distinct().ToList();
                        if (seasons.Count > 1 && !seasons.Contains(req.Season ?? ""))
                            return Results.Ok(new EpisodeTitlesResult(0, [], seasons));
                        found = all.Where(e => e.Number != null && (seasons.Count < 2 || Season(e) == req.Season))
                            .Select(e => (e.Number!.Value, e.Title)).ToList();
                        break;
                    default:
                        return Fail("Fonte dei nomi sconosciuta.");
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or TimeoutException or JsonException or InvalidOperationException
                                      && !ct.IsCancellationRequested)
            {
                lf.CreateLogger("EpisodeTitles").LogWarning(e, "Nomi degli episodi non disponibili da {Source}", source);
                return Results.Json(new { error = "La fonte dei nomi non risponde. Riprova più tardi." }, statusCode: StatusCodes.Status502BadGateway);
            }

            var titles = found.Where(f => !IsGeneric(f.Title))
                .GroupBy(f => f.Number).ToDictionary(x => x.Key, x => x.First().Title.Trim());
            if (titles.Count == 0) return Fail("Questa fonte non ha i nomi degli episodi per questo titolo.");

            var episodes = series.Episodes.Where(e => !e.IsExtra).OrderBy(e => e.Number).ToList();
            titles = Align(titles, episodes.Select(e => e.Number).ToList(), series.TotalEpisodes);
            var updated = 0;
            var missing = new List<double>();
            foreach (var ep in episodes.Where(e => e.TitleSource != "custom"))
            {
                if (!titles.TryGetValue(ep.Number, out var title)) { missing.Add(ep.Number); continue; }
                ep.Title = title;
                ep.TitleSource = source;
                updated++;
            }
            if (updated > 0) series.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new EpisodeTitlesResult(updated, missing));
        });
    }

    private static string? Season(SourceEpisode e) => e.Extra?.GetValueOrDefault("season");

    /// AniList's streaming links read "Episode 3 - Name"; anything else can't be tied to a number.
    private static (double, string)? Parse(string text) =>
        StreamingTitle().Match(text) is { Success: true } m
            ? (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value.Trim()) : null;

    /// "Episode 5" is not a name: the apps already show that from the number.
    private static bool IsGeneric(string title) => string.IsNullOrWhiteSpace(title) || GenericTitle().IsMatch(title);

    /// Some sources keep counting across seasons (season 2 starting at 13) while the library starts at 1.
    private static Dictionary<double, string> Align(Dictionary<double, string> titles, List<double> numbers, int? total)
    {
        var first = titles.Keys.Min();
        if (first <= 1 || numbers.Count == 0) return titles;
        var continuing = !numbers.Any(titles.ContainsKey) || (total > 0 && titles.Keys.Max() > total && numbers.Max() <= total);
        return continuing ? titles.ToDictionary(t => t.Key - Math.Floor(first) + 1, t => t.Value) : titles;
    }

    [GeneratedRegex(@"^\s*(?:Episode|Ep\.?)\s*(\d+(?:\.\d+)?)\s*(?:[-–—:|]\s*(.*))?$", RegexOptions.IgnoreCase)]
    private static partial Regex StreamingTitle();

    [GeneratedRegex(@"^\s*(?:Episode|Episodio|Ep\.?)\s*\d*(?:\.\d+)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericTitle();
}
