using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private void InitializeActiveRouteOrder()
    {
        ActiveGroup.SelectionChanged += (_, _) => RenderActiveRoutes();
        ActiveOrder.SelectionChanged += (_, _) => RenderActiveRoutes();
        ActiveDescending.IsCheckedChanged += (_, _) => RenderActiveRoutes();
    }

    private void TranslateActiveRouteOrder()
    {
        ActiveGroupTitle.Text = T("Group");
        ActiveSortTitle.Text = T("Sort");
        ActiveGroupNone.Content = T("None");
        ActiveOrderResponse.Content = T("ResponseOrder");
        ActiveOrderNetwork.Content = T("Network");
        ActiveOrderPrefix.Content = T("Prefix");
        ActiveGroupExit.Content = ActiveOrderExit.Content = T("OutboundInterface");
        ActiveDescending.Content = T("Descending");
    }

    private void SetActiveRouteRows(IReadOnlyList<ActiveRoute>? rows)
    {
        if (rows == null)
        {
            ActiveRoutes.ItemsSource = null;
            return;
        }

        var ordered = OrderRouteRows(rows, ActiveOrder.SelectedIndex, ActiveDescending.IsChecked == true,
            row => row.Network, row => row.DisplayExit);
        if (ActiveGroup.SelectedIndex != 1)
        {
            ActiveRoutes.ItemsSource = ordered as IReadOnlyList<ActiveRoute> ?? ordered.ToArray();
            return;
        }

        var groups = ordered.GroupBy(row => row.Exit, StringComparer.OrdinalIgnoreCase);
        var result = new List<object>(rows.Count);
        foreach (var group in groups.OrderBy(group => RouterText.ForDisplay(group.Key), StringComparer.OrdinalIgnoreCase))
        {
            var label = group.Key.Length == 0 ? T("UnspecifiedInterface") : RouterText.ForDisplay(group.Key);
            result.Add(new RouteGroupHeading($"{label} · {group.Count()}", [], ""));
            result.AddRange(group);
        }
        ActiveRoutes.ItemsSource = result;
    }

    private static IEnumerable<TRoute> OrderRouteRows<TRoute>(IReadOnlyList<TRoute> rows, int sortIndex,
        bool descending, Func<TRoute, string> network, Func<TRoute, string> exit)
    {
        if (sortIndex is 1 or 2)
        {
            var keyed = rows.Select(row =>
            {
                var cidr = network(row);
                var slash = cidr.IndexOf('/');
                var address = BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(cidr.AsSpan(0, slash)).GetAddressBytes());
                var prefix = uint.Parse(cidr.AsSpan(slash + 1), CultureInfo.InvariantCulture);
                var key = sortIndex == 1 ? (address, prefix) : (prefix, address);
                return (Row: row, Key: key);
            });
            return (descending ? keyed.OrderByDescending(item => item.Key) : keyed.OrderBy(item => item.Key))
                .Select(item => item.Row);
        }
        if (sortIndex == 3)
            return descending ? rows.OrderByDescending(exit, StringComparer.OrdinalIgnoreCase)
                : rows.OrderBy(exit, StringComparer.OrdinalIgnoreCase);
        return descending ? rows.Reverse() : rows;
    }
}
