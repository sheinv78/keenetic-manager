using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private bool CanChangeExclusivity => selectingRoutes && markedRoutes.Count > 0 && connected &&
        draft is { HasExclusivePlan: false } && session != null && !openingFile && !Observing &&
        !JournalBlocked && !recoveryPending && duplicatePreviews.Count == 0 &&
        applyCancellation == null && connectionCancellation == null;

    private void ChooseRouteExclusivity(object? sender, RoutedEventArgs args)
    {
        if (!CanChangeExclusivity || draft is not { } source || currentPage != "routes" ||
            RouteTabs.SelectedItem != ConfiguredTab) return;
        var selected = markedRoutes.OrderBy(r => r.Line).ToArray();
        int exclusive = selected.Count(route => route.Fields.Options == "auto reject");
        var flyout = new Flyout();
        var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap, Classes = { "warning" } };
        Button Option(bool enable, int count)
        {
            var button = new Button
            {
                Content = string.Format(culture, T(enable ? "EnableExclusive" : "DisableExclusive"), count),
                IsEnabled = count > 0, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            button.Click += (_, _) =>
            {
                if (!flyout.IsOpen || !CanChangeExclusivity || source != draft || currentPage != "routes" ||
                    RouteTabs.SelectedItem != ConfiguredTab || !markedRoutes.SetEquals(selected)) return;
                var result = source.StageRouteExclusivity(selected, enable);
                if (result.Conflict != null)
                {
                    error.Text = string.Format(culture, T("ExclusiveConflict"), result.Conflict);
                    error.IsVisible = true;
                    return;
                }
                flyout.Hide();
                if (result.Count > 0) OpenDraft();
            };
            return button;
        }
        flyout.Content = new StackPanel
        {
            Width = 328, Spacing = 10,
            Children =
            {
                new TextBlock { Text = T("ExclusiveTitle"), FontSize = 17, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = T("ExclusiveHint"), TextWrapping = TextWrapping.Wrap },
                Option(true, selected.Length - exclusive),
                Option(false, exclusive),
                error
            }
        };
        flyout.Closed += (_, _) => FlyoutBase.SetAttachedFlyout(RouteExclusivity, null);
        FlyoutBase.SetAttachedFlyout(RouteExclusivity, flyout);
        flyout.ShowAt(RouteExclusivity);
    }

    private void CancelRouteExclusivity(object? sender, RoutedEventArgs args)
    {
        if (applyCancellation != null || Observing || draft == null) return;
        foreach (var change in draft.Changes.Where(c => c.SetExclusive.HasValue).ToArray())
            draft.Undo(change.Route.Line);
        planMessage = null;
        UpdatePlanView();
        if (draft.PlanCount == 0) ShowPage("routes");
    }
}
