using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace TAKT.App.UI;

/// <summary>Raises a live-region event when a status label's displayed automation name changes.</summary>
public static class StatusLiveRegion
{
    /// <summary>Identifies whether a label announces changes to its automation name.</summary>
    public static readonly DependencyProperty AnnounceOnNameChangeProperty = DependencyProperty.RegisterAttached(
        "AnnounceOnNameChange",
        typeof(bool),
        typeof(StatusLiveRegion),
        new PropertyMetadata(false, OnAnnounceOnNameChangeChanged));

    private static readonly DependencyProperty LastAnnouncedNameProperty = DependencyProperty.RegisterAttached(
        "LastAnnouncedName",
        typeof(string),
        typeof(StatusLiveRegion));

    /// <summary>Sets whether a label announces changes to its automation name.</summary>
    public static void SetAnnounceOnNameChange(DependencyObject element, bool value)
    {
        element.SetValue(AnnounceOnNameChangeProperty, value);
    }

    /// <summary>Gets whether a label announces changes to its automation name.</summary>
    public static bool GetAnnounceOnNameChange(DependencyObject element)
    {
        return (bool)element.GetValue(AnnounceOnNameChangeProperty);
    }

    private static void OnAnnounceOnNameChangeChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is not Label label)
        {
            return;
        }

        var descriptor = DependencyPropertyDescriptor.FromProperty(
            AutomationProperties.NameProperty,
            typeof(Label));
        if ((bool)e.NewValue)
        {
            label.SetValue(LastAnnouncedNameProperty, AutomationProperties.GetName(label));
            descriptor.AddValueChanged(label, OnAutomationNameChanged);
        }
        else
        {
            descriptor.RemoveValueChanged(label, OnAutomationNameChanged);
            label.ClearValue(LastAnnouncedNameProperty);
        }
    }

    private static void OnAutomationNameChanged(object? sender, EventArgs e)
    {
        if (sender is not Label label)
        {
            return;
        }

        string currentName = AutomationProperties.GetName(label);
        string previousName = (string?)label.GetValue(LastAnnouncedNameProperty) ?? string.Empty;
        if (string.Equals(previousName, currentName, System.StringComparison.Ordinal))
        {
            return;
        }

        label.SetValue(LastAnnouncedNameProperty, currentName);
        UIElementAutomationPeer.CreatePeerForElement(label)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
