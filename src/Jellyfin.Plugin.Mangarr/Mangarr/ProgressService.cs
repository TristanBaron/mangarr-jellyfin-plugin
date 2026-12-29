using System.Collections.Concurrent;
using System.Globalization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

/// <param name="State">« downloading », « waiting », « paused » ou « failed » quand il ne reste que des échecs.</param>
/// <param name="Done">Chapitres déjà dans la bibliothèque.</param>
/// <param name="Percent">Avancement de toute la série, chapitre en cours compris.</param>
/// <param name="Chapter">Chapitre en cours, s'il y en a un.</param>
public sealed record DownloadProgress(string State, int Done, int Total, int Percent, int Failed, string? Chapter, int Page, int Pages);

/// <summary>Progression des téléchargements, lue dans la file de Mangarr avec le compte de la personne.</summary>
public sealed class ProgressService
{
    private const int PageSize = 500;
    private const int MaxPages = 10;

    /// <summary>Les demandes sont relues toutes les quelques secondes : une série au repos n'est pas redemandée à chaque fois.</summary>
    private static readonly TimeSpan StatsLifetime = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(Guid User, long Series), (DateTime Read, bool Partial)> _known = new();
    private readonly AccountService _accounts;
    private readonly ILogger<ProgressService> _logger;

    public ProgressService(AccountService accounts, ILogger<ProgressService> logger)
    {
        _accounts = accounts;
        _logger = logger;
    }

    public static bool IsAllowed(IReadOnlyCollection<string> permissions) => permissions.Contains("activity.view");

    /// <summary>La demande a une série dans Mangarr, dont des chapitres peuvent être en téléchargement.</summary>
    public static bool IsTracked(MangarrRequest request) => request is { SeriesId: > 0, Status: "approved" or "available" };

    /// <summary>Progression des séries qui ont encore des chapitres dans la file. Une panne ne doit pas masquer les demandes.</summary>
    public async Task<IReadOnlyDictionary<long, DownloadProgress>> ForSeriesAsync(JellyfinUser user, IReadOnlySet<long> series, CancellationToken ct)
    {
        try
        {
            var (jobs, paused) = await QueueAsync(user, ct).ConfigureAwait(false);
            var results = await Task.WhenAll(jobs.Where(j => !j.IsUpgrade && series.Contains(j.SeriesId)).GroupBy(j => j.SeriesId).Select(async group =>
            {
                var stats = await StatsAsync(user, group.Key, ct).ConfigureAwait(false);
                return (group.Key, Progress: Summarize([.. group], stats, paused));
            })).ConfigureAwait(false);
            return results.ToDictionary(r => r.Key, r => r.Progress);
        }
        catch (MangarrException e)
        {
            _logger.LogWarning(e, "La progression des téléchargements est indisponible");
            return new Dictionary<long, DownloadProgress>();
        }
    }

    /// <summary>
    /// Séries auxquelles il manque des chapitres : Mangarr annonce une demande disponible dès le premier chapitre.
    /// </summary>
    /// <param name="progress">Séries en téléchargement, dont l'avancement vient d'être lu.</param>
    public async Task<IReadOnlySet<long>> PartialAsync(JellyfinUser user, IReadOnlySet<long> series, IReadOnlyDictionary<long, DownloadProgress> progress, CancellationToken ct)
    {
        var partial = new ConcurrentBag<long>();
        await Parallel.ForEachAsync(series, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (id, token) =>
        {
            if (await IsPartialAsync(user, id, progress.GetValueOrDefault(id), token).ConfigureAwait(false))
            {
                partial.Add(id);
            }
        }).ConfigureAwait(false);
        return partial.ToHashSet();
    }

    private async Task<bool> IsPartialAsync(JellyfinUser user, long series, DownloadProgress? progress, CancellationToken ct)
    {
        var key = (user.Id, series);
        if (progress is not null)
        {
            _known.TryRemove(key, out _); // à relire dès la fin du téléchargement
            return progress.Done < progress.Total;
        }

        if (_known.TryGetValue(key, out var known) && DateTime.UtcNow - known.Read < StatsLifetime)
        {
            return known.Partial;
        }

        try
        {
            var partial = (await StatsAsync(user, series, ct).ConfigureAwait(false)).MissingCount > 0;
            _known[key] = (DateTime.UtcNow, partial);
            return partial;
        }
        catch (MangarrException e)
        {
            _logger.LogWarning(e, "Les chapitres de la série {Series} sont indisponibles", series);
            return false;
        }
    }

    private async Task<SeriesStats> StatsAsync(JellyfinUser user, long series, CancellationToken ct) =>
        (await _accounts.CallAsync<SeriesDetails>(
            user,
            HttpMethod.Get,
            "api/v1/series/" + series.ToString(CultureInfo.InvariantCulture),
            null,
            ct).ConfigureAwait(false)).Stats ?? new SeriesStats(0, 0);

    private static DownloadProgress Summarize(List<QueueJob> jobs, SeriesStats stats, bool paused)
    {
        var active = jobs.FindAll(j => j.Status != "failed");
        var running = active.FindAll(j => j.Status is "downloading" or "processing" or "importing");
        var waiting = active.Select(j => j.ChapterId).ToHashSet();
        // Un échec reste dans la file même quand le chapitre a été relancé.
        var failed = jobs.Where(j => j.Status == "failed").Select(j => j.ChapterId).Where(c => !waiting.Contains(c)).Distinct().Count();

        // Un chapitre demandé à l'unité est dans la file sans compter parmi les manquants.
        var total = stats.FileCount + Math.Max(stats.MissingCount, waiting.Count + failed);
        var current = running.Find(j => j.Status == "downloading") ?? running.FirstOrDefault();
        var (page, pages) = current?.Status == "downloading" ? Pages(current) : (0, 0);
        var state = running.Count > 0 ? "downloading"
            : active.Count == 0 ? "failed"
            : paused || active.TrueForAll(j => j.Status == "paused") ? "paused"
            : "waiting";
        return new DownloadProgress(
            state,
            stats.FileCount,
            total,
            (int)((stats.FileCount + running.Sum(Fraction)) * 100 / total),
            failed,
            current?.Chapter,
            page,
            pages);
    }

    private static (int Page, int Pages) Pages(QueueJob job)
    {
        var (done, total) = job.Live is { Total: > 0 } live ? (live.Done, live.Total) : (job.PagesDone, job.PagesTotal);
        return (Math.Clamp(done, 0, Math.Max(total, 0)), Math.Max(total, 0));
    }

    /// <summary>Un chapitre n'est entier qu'une fois rangé dans la bibliothèque : il compte alors parmi les fichiers.</summary>
    private static double Fraction(QueueJob job)
    {
        if (job.Status != "downloading")
        {
            return 0.95;
        }

        var (page, pages) = Pages(job);
        return pages == 0 ? 0 : 0.95 * page / pages;
    }

    private async Task<(List<QueueJob> Jobs, bool Paused)> QueueAsync(JellyfinUser user, CancellationToken ct)
    {
        var jobs = new List<QueueJob>();
        var paused = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _accounts.CallAsync<QueueResponse>(
                user,
                HttpMethod.Get,
                string.Create(CultureInfo.InvariantCulture, $"api/v1/queue?kind=download&status=downloading,processing,importing,queued,paused,failed&page={page}&pageSize={PageSize}"),
                null,
                ct).ConfigureAwait(false);
            jobs.AddRange(response.Items ?? []);
            paused = response.State is { Paused: true } or { Quiet.PauseDownloads: true };
            if (page * PageSize >= response.Total)
            {
                break;
            }
        }

        return (jobs, paused);
    }
}
