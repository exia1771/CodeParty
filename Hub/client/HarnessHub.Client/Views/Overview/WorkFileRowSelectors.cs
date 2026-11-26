using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.Views.Overview;

/// <summary>Changed-files list (R2 2026-11-10): group headers (worktree / friends) and file rows share one virtualized list.</summary>
public sealed class WorkFileRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? FileTemplate { get; set; }
    public DataTemplate? HeaderTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is WorkFileGroupHeader ? HeaderTemplate : FileTemplate;
}

/// <summary>Headers are not selectable, focusable or openable; files keep the existing row style.</summary>
public sealed class WorkFileRowStyleSelector : StyleSelector
{
    public Style? FileStyle { get; set; }
    public Style? HeaderStyle { get; set; }

    public override Style? SelectStyle(object item, DependencyObject container) =>
        item is WorkFileGroupHeader ? HeaderStyle : FileStyle;
}
