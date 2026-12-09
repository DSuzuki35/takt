using System;
using System.Windows;
using TAKT.App.Settings;

namespace TAKT.App.Updates;

public partial class UpdateWindow : Window
{
    public UpdateWindow(bool recovery)
    {
        InitializeComponent();
        Reason.Text = recovery ? "Recovery required" : BuildExpiration.IsExpired ? BuildExpiration.ExpiredMessage : "Update-only mode";
        SettingsStore store = new();
        Updates.Initialize(store, store.Load(), Close, recovery);
        ContentRendered += async (_, _) =>
        {
            if (App.IsRenderSelfTest) { Console.WriteLine(App.RenderSelfTestMarker + ":Updates"); Console.Out.Flush(); }
            else
            {
                await Updates.StartupAsync();
            }
        };
        Closed += (_, _) => Updates.Stop();
    }
}
