using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Nexus.Hub.ViewModels;

namespace Nexus.Hub;

/// <summary>The Deliverables page of the hub (see DeliverablesViewModel).</summary>
public partial class DeliverablesPage : UserControl
{
    public DeliverablesPage() => InitializeComponent();

    private DeliverablesViewModel? Vm => DataContext as DeliverablesViewModel;

    /// <summary>Space ticks or unticks the selected rows.</summary>
    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        var rows = Grid.SelectedItems.OfType<DeliverableItem>().Where(r => r.CanTick).ToList();
        if (rows.Count == 0) return;
        bool tick = !rows.All(r => r.Tick);
        foreach (var r in rows) r.Tick = tick;
        e.Handled = true;
    }

    /// <summary>⚙: the things needed now and then.</summary>
    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "List columns…", Command = vm.ColumnsCommand,
            ToolTip = "Choose the worksheet, header row and columns the list is read from" });
        menu.Items.Add(new MenuItem { Header = "Change workbook…", Command = vm.ChangeWorkbookCommand });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Export models → Model Export tab", Command = vm.ExportCommand,
            ToolTip = "Fill the workbook's Model Export tab with the models' sheets. Nothing else in the workbook is written." });
        menu.IsOpen = true;
    }
}
