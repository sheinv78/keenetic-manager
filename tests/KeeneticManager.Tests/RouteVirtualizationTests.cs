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
    [InlineData(2, "Повтор строки", 1100)]
    [InlineData(2, "Повтор строки", 720)]
    [InlineData(1, "Repeats line", 1100)]
    [InlineData(1, "Repeats line", 720)]
    public void Repeat_heading_fits_and_scrolls_with_the_route_rows(int language, string label, int width)
    {
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(settings);
        window.Width = width;
        window.Show();
        try
        {
            window.FindControl<ComboBox>("Language")!.SelectedIndex = language;
            window.FindControl<Button>("RoutesPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var table = window.FindControl<ItemsControl>("Routes")!;
            table.ItemsSource = new[] { new StaticRoute(2, "192.0.2.1/32", "ISP", 1) };
            window.UpdateLayout();
            var title = window.FindControl<TextBlock>("RepeatTitle")!;
            Assert.Equal(label, title.Text);
            var horizontal = title.FindAncestorOfType<ScrollViewer>()!;
            Assert.Equal(width == 720, horizontal.ScrollBarMaximum.X > 0);
            Assert.True(title.Bounds.Width >= 100);
            var repeat = table.GetVisualDescendants().OfType<TextBlock>().Single(cell => cell.Text == "1");
            Assert.Equal(title.Bounds.Width, repeat.Bounds.Width);
            Assert.Contains(horizontal, table.GetVisualAncestors());
        }
        finally
        {
            window.Close();
            File.Delete(settings + ".language");
        }
    }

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
            if (tabIndex == 2) window.OpenRouteDiagnostics();
            else window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = tabIndex;
            var table = window.FindControl<ItemsControl>(tableName)!;
            table.ItemsSource = Enumerable.Range(0, rowCount).Select<int, object>(i =>
            {
                string network = $"10.0.{i / 256}.{i % 256}/32";
                return tabIndex == 0 ? new StaticRoute(i + 1, network, "ISP", null)
                    : tabIndex == 1 ? new ActiveRouteRow(new ActiveRoute(network, "ISP", "", null), "Work", "Label", "Work")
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
