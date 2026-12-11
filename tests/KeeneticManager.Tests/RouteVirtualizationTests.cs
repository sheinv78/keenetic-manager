using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RouteVirtualizationTests
{
    [AvaloniaTheory]
    [InlineData(0, "Routes")]
    [InlineData(1, "ActiveRoutes")]
    [InlineData(2, "AnalysisRows")]
    public void Large_table_realizes_only_visible_rows_at_both_ends(int tabIndex, string tableName)
    {
        const int rowCount = 20_000;
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(settings);
        window.Show();
        try
        {
            window.FindControl<Button>("RoutesPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (tabIndex == 2) window.FindControl<TabItem>("AnalysisTab")!.IsEnabled = true;
            window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = tabIndex;
            var table = window.FindControl<ItemsControl>(tableName)!;
            table.ItemsSource = Enumerable.Range(0, rowCount).Select<int, object>(i =>
            {
                string network = $"10.0.{i / 256}.{i % 256}/32";
                return tabIndex == 0 ? new StaticRoute(i + 1, network, "ISP", null)
                    : tabIndex == 1 ? new ActiveRoute(network, "ISP", "", null)
                    : new RouteAnalysisRow(i + 1, "ip route " + network + " ISP", network, "Global", "ISP", "—", "—", "—");
            }).ToArray();

            window.UpdateLayout();
            Assert.NotNull(table.ContainerFromIndex(0));
            Assert.Null(table.ContainerFromIndex(rowCount - 1));
            Assert.InRange(table.GetRealizedContainers().Count(), 1, 100);

            var scroll = table.FindAncestorOfType<ScrollViewer>()!;
            scroll.ScrollToEnd();
            window.UpdateLayout();
            Assert.NotNull(table.ContainerFromIndex(rowCount - 1));
            Assert.Null(table.ContainerFromIndex(0));
            Assert.InRange(table.GetRealizedContainers().Count(), 1, 100);
        }
        finally
        {
            window.Close();
        }
    }
}
