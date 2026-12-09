using System.Windows;
using System.Windows.Controls;

namespace TAKT.Plugin.UI;

/// <summary>
/// Minimal SimHub settings surface for compatibility health and the adapter controls.
/// </summary>
public partial class PluginSettingsControl : UserControl
{
    /// <summary>
    /// Creates the settings surface.
    /// </summary>
    /// <param name="statusMessage">The current compatibility status.</param>
    /// <param name="adapterControl">The optional late-loaded adapter control.</param>
    public PluginSettingsControl(string statusMessage, object? adapterControl)
    {
        InitializeComponent();
        StatusTextBlock.Text = statusMessage;

        if (adapterControl is Control control)
        {
            AdapterControlHost.Content = control;
        }
        else
        {
            AdapterControlHost.Content = new TextBlock
            {
                Text = "TAKT adapter controls are unavailable until the compatible adapter is deployed.",
                TextWrapping = TextWrapping.Wrap
            };
        }
    }
}
