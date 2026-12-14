using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private const int ActiveGroupByPurpose = 2;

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
        SetRouteOptions(ActiveGroup, [T("None"), T("OutboundInterface"), T("ServiceGroup")], ActiveGroupByPurpose);
        SetRouteOptions(ActiveOrder, [T("ResponseOrder"), T("Network"), T("Prefix"), T("OutboundInterface"), T("ActivePurpose")]);
        ActiveDescending.Content = T("Descending");
    }

    private void SetActiveRouteRows(IReadOnlyList<ActiveRouteRow>? rows)
    {
        bool byService = ActiveGroup.SelectedIndex == ActiveGroupByPurpose;
        ActiveRoutes.Classes.Set("byService", byService);
        ActivePurposeTitle.IsVisible = !byService;
        if (rows == null)
        {
            ActiveRoutes.ItemsSource = null;
            return;
        }

        bool descending = ActiveDescending.IsChecked == true;
        var ordered = ActiveOrder.SelectedIndex switch
        {
            4 when descending => rows.OrderByDescending(row => row.Purpose, StringComparer.OrdinalIgnoreCase),
            4 => rows.OrderBy(row => row.Purpose, StringComparer.OrdinalIgnoreCase),
            _ => OrderRouteRows(rows, ActiveOrder.SelectedIndex, descending, row => row.Route.Network, row => row.Route.DisplayExit)
        };
        if (ActiveGroup.SelectedIndex <= 0)
        {
            ActiveRoutes.ItemsSource = ordered as IReadOnlyList<ActiveRouteRow> ?? ordered.ToArray();
            return;
        }

        // A shared prefix belongs to a single group, regardless of the combination of matching services.
        var groups = ordered.GroupBy(row => !byService ? row.Route.Exit : row.Shared ? null : row.Purpose,
            StringComparer.OrdinalIgnoreCase);
        var result = new List<object>(rows.Count);
        foreach (var group in groups.OrderBy(group => group.Key == null)
                     .ThenBy(group => RouterText.ForDisplay(group.Key ?? ""), StringComparer.OrdinalIgnoreCase))
        {
            var label = group.Key switch
            {
                null => T("ActiveSharedNetworks"),
                "" => T("UnspecifiedInterface"),
                _ => RouterText.ForDisplay(group.Key)
            };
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
