namespace BrightTime.Ui.Shared.Api;

/// <summary>
/// The address field's suggestions as a combobox's list (D194): what was suggested, whether the
/// list is open, and which option the arrow keys are on. Focus stays in the field; the active
/// option is announced through <c>aria-activedescendant</c>.
/// </summary>
public sealed class SuggestionList
{
    /// <summary>What the server suggested for the field as it is, best first.</summary>
    public IReadOnlyList<string> Items { get; private set; } = [];

    /// <summary>Whether the list shows under the field.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>The option the arrow keys are on, or -1 for none.</summary>
    public int Active { get; private set; } = -1;

    /// <summary>The active option's words, or null when the list is closed or none is active.</summary>
    public string? ActiveItem => IsOpen && Active >= 0 ? Items[Active] : null;

    /// <summary>New suggestions: open when there are any, with none active.</summary>
    public void Show(IReadOnlyList<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Items = items;
        IsOpen = items.Count > 0;
        Active = -1;
    }

    /// <summary>Forgets the suggestions: the field changed, or one was taken.</summary>
    public void Clear() => Show([]);

    /// <summary>Hides the list but keeps the suggestions, so the down arrow brings them back.</summary>
    public void Close()
    {
        IsOpen = false;
        Active = -1;
    }

    /// <summary>
    /// What a key in the field does to the list, and whether the list took it. The arrows open a
    /// closed list on its first or last option, then move, wrapping round; Escape closes it.
    /// Enter is the caller's: it takes <see cref="ActiveItem"/>.
    /// </summary>
    public bool OnKey(string key)
    {
        switch (key)
        {
            case "ArrowDown":
                return Move(1);
            case "ArrowUp":
                return Move(-1);
            case "Escape" when IsOpen:
                Close();
                return true;
            default:
                return false;
        }
    }

    private bool Move(int step)
    {
        if (Items.Count == 0)
        {
            return false;
        }

        if (!IsOpen || Active < 0)
        {
            IsOpen = true;
            Active = step > 0 ? 0 : Items.Count - 1;
            return true;
        }

        Active = (Active + step + Items.Count) % Items.Count;
        return true;
    }
}
