namespace BrightTime.Modules.Notifications.Contracts;

/// <summary>The kinds of notification in <c>ck_notification_kind</c>, by their stored names.</summary>
public static class NotificationKinds
{
    public const string DeadlineReminder = "deadline_reminder";
    public const string SessionReminder = "session_reminder";
    public const string SavedItemUpdate = "saved_item_update";
    public const string ConsentRequest = "consent_request";

    /// <summary>A message in a conversation (D53). The push says only that there is one, and from whom.</summary>
    public const string NewMessage = "new_message";
    public const string System = "system";

    /// <summary>A young person's project or playlist step approved or sent back by staff (D83).</summary>
    public const string WorkReviewed = "work_reviewed";

    /// <summary>A badge awarded to a young person, by staff or for finishing a playlist (D83).</summary>
    public const string BadgeAwarded = "badge_awarded";

    /// <summary>An organisation's staff asking to show a young person's work in the showcase (D124, D126).</summary>
    public const string ShowcaseRequest = "showcase_request";

    /// <summary>
    /// The kinds a person can switch on or off. The rest arrive with the features that send them
    /// (applications, waitlist offers).
    /// </summary>
    public static readonly IReadOnlyList<string> UserConfigurable = [DeadlineReminder, SessionReminder, SavedItemUpdate, NewMessage, WorkReviewed, BadgeAwarded, ShowcaseRequest];

    /// <summary>
    /// The kinds that may come by text (D188): the reminders a person asks for on a listing. Off
    /// until the person adds a phone, and then on until they switch them off.
    /// </summary>
    public static readonly IReadOnlyList<string> Textable = [DeadlineReminder, SessionReminder];
}

/// <summary>Delivery channels, as in <c>ck_preference_channel</c>.</summary>
public static class NotificationChannels
{
    public const string Push = "push";
    public const string Email = "email";
    public const string InApp = "in_app";

    /// <summary>
    /// Texts (D188): only for <see cref="NotificationKinds.Textable"/>, to a confirmed phone, where
    /// the tenant has switched them on. Under-13 accounts never receive them.
    /// </summary>
    public const string Sms = "sms";

    /// <summary>The channels a person can choose in M2.</summary>
    public static readonly IReadOnlyList<string> UserConfigurable = [Push, Email, InApp];
}
