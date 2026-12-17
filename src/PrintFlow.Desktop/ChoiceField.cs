using CommunityToolkit.Mvvm.ComponentModel;
namespace PrintFlow.Desktop;

public record Choice(string Label, object? Value);
public sealed class ChoiceField : ObservableObject
{
    public string Label
    {
        get;
    }
    public Choice[] Choices
    {
        get;
    }
    private Choice? selection;
    private readonly Action<object?> change;
    public Choice? Selection
    {
        get => selection;
        set
        {
            if (value != null && SetProperty(ref selection, value))
                change(value.Value);
        }
    }
    public ChoiceField(string label, IEnumerable<Choice> options, object? current, Action<object?> change)
    {
        Label = label;
        this.change = change;
        var values = options.Prepend(new Choice("Use inherited setting", null)).DistinctBy(x => x.Value).ToList();
        selection = values.Find(x => Equals(x.Value, current));
        if (selection == null)
        {
            selection = new($"Unavailable · {current}", current);
            values.Add(selection);
        }
        Choices = values.ToArray();
    }
}
