using System.ComponentModel;
using KeeneticManager.Core;

namespace KeeneticManager.Desktop;

public sealed class SelectableRoute(StaticRoute route, bool initialMark, Action<StaticRoute, bool> markChanged)
    : INotifyPropertyChanged
{
    private bool isMarked = initialMark;

    public StaticRoute Route { get; } = route;
    public string? Label { get; init; }

    public bool IsMarked
    {
        get => isMarked;
        set
        {
            if (isMarked == value)
                return;
            isMarked = value;
            markChanged(Route, value);
            PropertyChanged?.Invoke(this, new(nameof(IsMarked)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
