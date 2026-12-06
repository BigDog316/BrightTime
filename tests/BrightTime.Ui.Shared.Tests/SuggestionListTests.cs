using BrightTime.Ui.Shared.Api;

namespace BrightTime.Ui.Shared.Tests;

/// <summary>
/// The app's address suggestions as a combobox's list (D194): the arrows open, move and wrap,
/// Escape closes and keeps the suggestions, and Enter has an option to take only while one is active.
/// </summary>
public sealed class SuggestionListTests
{
    private static readonly string[] Two = ["12 Main Street, Millbrook", "12 Main Street, Kettle Falls"];

    [Fact]
    public void New_suggestions_open_the_list_with_none_active()
    {
        SuggestionList list = new();
        list.Show(Two);

        (list.IsOpen, list.Active, list.ActiveItem).ShouldBe((true, -1, (string?)null));
    }

    [Fact]
    public void The_arrows_move_through_the_options_and_wrap_round()
    {
        SuggestionList list = new();
        list.Show(Two);

        list.OnKey("ArrowDown").ShouldBeTrue();
        list.ActiveItem.ShouldBe(Two[0]);
        list.OnKey("ArrowDown");
        list.ActiveItem.ShouldBe(Two[1]);
        list.OnKey("ArrowDown");
        list.ActiveItem.ShouldBe(Two[0], "down from the last wraps to the first");
        list.OnKey("ArrowUp");
        list.ActiveItem.ShouldBe(Two[1], "up from the first wraps to the last");

        SuggestionList fresh = new();
        fresh.Show(Two);
        fresh.OnKey("ArrowUp");
        fresh.ActiveItem.ShouldBe(Two[1], "up with none active starts at the last");
    }

    [Fact]
    public void Escape_closes_the_list_and_the_down_arrow_opens_it_again()
    {
        SuggestionList list = new();
        list.Show(Two);
        list.OnKey("ArrowDown");

        list.OnKey("Escape").ShouldBeTrue();
        (list.IsOpen, list.ActiveItem).ShouldBe((false, (string?)null));
        list.Items.Count.ShouldBe(2, "closing keeps the suggestions");
        list.OnKey("Escape").ShouldBeFalse("a closed list has nothing to close");

        list.OnKey("ArrowDown").ShouldBeTrue();
        (list.IsOpen, list.ActiveItem).ShouldBe((true, Two[0]));
    }

    [Fact]
    public void Without_suggestions_the_keys_do_nothing()
    {
        SuggestionList list = new();
        list.Show(Two);
        list.Clear();

        list.OnKey("ArrowDown").ShouldBeFalse();
        list.OnKey("ArrowUp").ShouldBeFalse();
        (list.IsOpen, list.ActiveItem).ShouldBe((false, (string?)null));
        list.OnKey("Enter").ShouldBeFalse("Enter is the field's, and there is nothing to take");
    }
}
