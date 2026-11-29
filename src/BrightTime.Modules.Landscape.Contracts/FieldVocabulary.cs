namespace BrightTime.Modules.Landscape.Contracts;

/// <summary>A field campaign's states (<c>ck_field_campaign_status</c>), as D138 uses them.</summary>
public static class FieldCampaignStatuses
{
    /// <summary>Being set up: collectors are assigned, but nothing is synced.</summary>
    public const string Planning = "planning";

    /// <summary>Collectors record and sync.</summary>
    public const string Active = "active";

    /// <summary>Held for now: nothing is synced until it's active again.</summary>
    public const string Paused = "paused";

    /// <summary>Over: its observations are still reviewed.</summary>
    public const string Closed = "closed";
}

/// <summary>An assignment's states (<c>ck_field_assignment_state</c>).</summary>
public static class FieldAssignmentStates
{
    public const string Assigned = "assigned";

    /// <summary>The collector has sent an observation.</summary>
    public const string InProgress = "in_progress";

    /// <summary>The collector says it's done.</summary>
    public const string Submitted = "submitted";

    /// <summary>An organiser has accepted it: nothing more is synced.</summary>
    public const string Accepted = "accepted";

    /// <summary>Sent back with a note: the collector records more and submits again.</summary>
    public const string Returned = "returned";
}

/// <summary>What a collector records (<c>ck_field_obs_kind</c>): D138 takes these three.</summary>
public static class FieldObservationKinds
{
    /// <summary>A place the inventory doesn't have.</summary>
    public const string NewAsset = "new_asset";

    /// <summary>An asset seen as it is, with the features seen.</summary>
    public const string ConfirmAsset = "confirm_asset";

    /// <summary>An asset found closed.</summary>
    public const string AssetClosed = "asset_closed";

    public static readonly string[] All = [NewAsset, ConfirmAsset, AssetClosed];
}

/// <summary>An observation's review (<c>ck_field_obs_review</c>).</summary>
public static class FieldReviewStates
{
    public const string Pending = "pending";

    public const string Accepted = "accepted";

    public const string Rejected = "rejected";

    public const string NeedsFollowup = "needs_followup";
}

/// <summary>An organiser's decision on an observation (D138).</summary>
public static class FieldDecisions
{
    /// <summary>Applied to the inventory.</summary>
    public const string Accept = "accept";

    /// <summary>Not applied, with a note.</summary>
    public const string Reject = "reject";

    /// <summary>Not applied yet: someone goes back, with a note.</summary>
    public const string Followup = "followup";

    public static readonly string[] All = [Accept, Reject, Followup];
}

/// <summary>How a synced observation fared (D138).</summary>
public static class FieldSyncOutcomes
{
    public const string Created = "created";

    /// <summary>Sent before, from this device: the first one stands.</summary>
    public const string Duplicate = "duplicate";

    public const string Refused = "refused";
}
