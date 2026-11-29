namespace BrightTime.Modules.Landscape.Contracts;

/// <summary>The kinds of community asset (<c>ck_asset_kind</c>).</summary>
public static class AssetKinds
{
    public const string Other = "other";

    public static readonly string[] All =
    [
        "school", "park", "playground", "library", "rec_center", "community_center", "faith_site",
        "museum", "pool", "sports_field", "makerspace", "clinic", "youth_center", "transit_stop",
        "wifi_hotspot", "food_site", Other,
    ];
}

/// <summary>Where an asset stands (<c>ck_asset_status</c>), as D137 uses them.</summary>
public static class AssetStatuses
{
    /// <summary>Entered or imported, waiting for an organiser: only organisers see it.</summary>
    public const string Proposed = "proposed";

    /// <summary>An organiser has checked it: anyone sees it.</summary>
    public const string Verified = "verified";

    /// <summary>Not a real asset, or not one the county lists. Kept, with the organiser's note.</summary>
    public const string Rejected = "rejected";

    /// <summary>Merged into another (<c>asset_merge</c>); its features and photos went with it.</summary>
    public const string Duplicate = "duplicate";

    /// <summary>No longer open.</summary>
    public const string Closed = "closed";
}

/// <summary>Where an asset came from (<c>ck_asset_source</c>).</summary>
public static class AssetSources
{
    public const string OrganiserEntry = "organiser_entry";

    public const string OpenData = "open_data";

    public const string FieldCollection = "field_collection";
}

/// <summary>How sure the county is of an asset (<c>ck_asset_confidence</c>).</summary>
public static class AssetConfidence
{
    public const string Unverified = "unverified";

    /// <summary>An organiser checked it (D137).</summary>
    public const string Authoritative = "authoritative";
}

/// <summary>An asset photo's review (<c>ck_asset_photo_review</c>): a rejected one is removed, with its bytes.</summary>
public static class AssetPhotoStates
{
    public const string Pending = "pending";

    public const string Approved = "approved";
}
