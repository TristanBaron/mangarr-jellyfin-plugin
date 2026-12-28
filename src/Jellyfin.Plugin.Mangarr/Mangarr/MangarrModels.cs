namespace Jellyfin.Plugin.Mangarr.Mangarr;

// Extraits des réponses de l'API v1 de Mangarr. Les listes peuvent être absentes ou nulles.
public sealed record MangarrGroup(long Id, string Name, string? Builtin, List<string>? Permissions, bool AutoApproveRequests)
{
    public bool IsAdmins => Builtin == "admins";

    public bool CanRequest => Permissions?.Contains("requests.create") == true;
}

public sealed record MangarrUser(long Id, string Username, string? DisplayName, long GroupId, bool Disabled);

public sealed record MetadataModule(long Id, string Name, string? Provider);

public sealed record MetadataRef(string? Provider, string? Id);

public sealed record OpenRequest(long Id, string Status, bool Mine);

public sealed record LookupCandidate
{
    public long ModuleId { get; init; }

    public string? ModuleName { get; init; }

    public string? Provider { get; init; }

    public string Id { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public List<string>? AltTitles { get; init; }

    public string? Description { get; init; }

    public string? Status { get; init; }

    public int Year { get; init; }

    public List<string>? Genres { get; init; }

    public string? CoverUrl { get; init; }

    public string? Format { get; init; }

    public string? Url { get; init; }

    public Dictionary<string, string>? ExternalIds { get; init; }

    public List<MetadataRef>? Also { get; init; }

    public long ExistingSeriesId { get; init; }

    public OpenRequest? Request { get; init; }
}

public sealed record LookupResponse
{
    public List<LookupCandidate>? Results { get; init; }

    public List<string>? Errors { get; init; }

    public List<MetadataModule>? Modules { get; init; }

    public List<string>? Skipped { get; init; }

    public long ModuleId { get; init; }
}

public sealed record DiscoverSourceItem(string Title, string? SourceName, string? ThumbnailUrl, long ExistingSeriesId);

public sealed record DiscoverLibraryItem(
    long SeriesId,
    string Title,
    string? Description,
    string? Status,
    List<string>? Genres,
    List<string>? MatchingGenres,
    string? LatestChapter,
    DateTimeOffset ChangedAt);

public sealed record DiscoverResponse(List<DiscoverSourceItem>? Popular, List<DiscoverLibraryItem>? Recommendations, List<DiscoverLibraryItem>? Updates);

public sealed record RequestMetadata(string? CoverUrl, int Year, string? Description, string? Format, string? Url);

public sealed record MangarrRequest
{
    public long Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public RequestMetadata? Metadata { get; init; }

    public string? Kind { get; init; }

    public string? Language { get; init; }

    public string Status { get; init; } = string.Empty;

    public string? Reason { get; init; }

    public DateTime CreatedAt { get; init; }

    public int Count { get; init; }

    public bool Mine { get; init; }
}

public sealed record CreatedRequest(MangarrRequest Request, bool Joined);
