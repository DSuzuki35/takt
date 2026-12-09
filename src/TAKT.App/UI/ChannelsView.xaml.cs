using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace TAKT.App.UI;

/// <summary>
/// Minimal flattened channel mapping view.
/// </summary>
public partial class ChannelsView : UserControl
{
    // The channel-row minimums (scope/gain column, name editor, and Test action) need
    // roughly 460 DIPs.  Below this content width the cards stack rather than letting
    // those controls overlap or fall below their accessibility minimums.
    private const double NarrowBreakpointDips = 990d;

    /// <summary>Creates the channel mapping view.</summary>
    public ChannelsView()
    {
        InitializeComponent();
        UpdateWorkspaceLayout(ActualWidth);
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateWorkspaceLayout(e.NewSize.Width);
    }

    private void UpdateWorkspaceLayout(double width)
    {
        bool narrow = width < NarrowBreakpointDips;
        WorkspaceGrid.ColumnDefinitions[1].Width = new GridLength(narrow ? 0d : 18d);
        WorkspaceGrid.RowDefinitions[1].Height = new GridLength(narrow ? 18d : 0d);
        WorkspaceGrid.RowDefinitions[2].Height = narrow ? GridLength.Auto : new GridLength(0d);

        Grid.SetRow(DynamicsCard, 0);
        Grid.SetColumn(DynamicsCard, 0);
        Grid.SetColumnSpan(DynamicsCard, narrow ? 3 : 1);
        Grid.SetRow(ChannelCard, narrow ? 2 : 0);
        Grid.SetColumn(ChannelCard, narrow ? 0 : 2);
        Grid.SetColumnSpan(ChannelCard, narrow ? 3 : 1);
    }

    /// <summary>
    /// Commits the gain field on Enter so typing a value takes effect without tabbing away.
    /// </summary>
    private void OnGainFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox textBox)
        {
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
    }
}
